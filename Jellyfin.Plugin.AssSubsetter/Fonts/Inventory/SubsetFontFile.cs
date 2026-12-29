using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>A font file whose Faces are subset without reading what the subsets do not need, mostly unused glyphs.</summary>
internal sealed class SubsetFontFile : IDisposable
{
    private const int SfntHeaderLength = 12;
    private const int TableRecordLength = 16;

    // Enough for the table directories of nearly every font.
    private const int FirstReadLength = 64 * 1024;

    private static readonly uint _collectionTag = OpenTypeTag.FromString("ttcf");

    // Tables that can be large and that hb-subset always drops.
    private static readonly uint[] _droppedTables = [OpenTypeTag.FromString("EBDT"), OpenTypeTag.FromString("bdat"), OpenTypeTag.FromString("SVG ")];

    private readonly FontFileImage _image;
    private readonly Dictionary<int, SubsetFontFace> _faces = [];

    private SubsetFontFile(FontFileImage image) => _image = image;

    /// <summary>Opens a font file, if it still has the size and modification time it was inspected with.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="size">The size it was inspected with.</param>
    /// <param name="modified">The modification time it was inspected with.</param>
    /// <returns>The file, or <see langword="null"/> when it has another size or time.</returns>
    /// <exception cref="System.IO.IOException">The file cannot be read.</exception>
    internal static SubsetFontFile? Open(string path, long size, DateTimeOffset modified)
    {
        var image = FontFileImage.Open(path, size, modified);
        if (image is null)
        {
            return null;
        }

        try
        {
            image.Read([(0, FirstReadLength)]);
            if (!MacFontSuitcase.IsFont(image.Data.Span))
            {
                image.ReadAll();
                if (MacFontSuitcase.ReadFont(image.Data) is { } font)
                {
                    image.EnsureUnchanged();
                    image.Dispose();
                    image = FontFileImage.FromBytes(font);
                }
            }

            return new SubsetFontFile(image);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>Wraps a font file that is in memory already.</summary>
    /// <param name="data">The whole file.</param>
    /// <returns>The file.</returns>
    internal static SubsetFontFile FromBytes(byte[] data) => new(FontFileImage.FromBytes(MacFontSuitcase.Standardize(data)));

    /// <summary>Gets one Face of the file, reading everything subsets are made from except the glyph outlines.</summary>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <returns>The Face. When the file cannot be parsed or has no such Face, all of the file is read.</returns>
    /// <exception cref="System.IO.IOException">The file cannot be read.</exception>
    internal SubsetFontFace Face(int faceIndex)
    {
        if (!_faces.TryGetValue(faceIndex, out var face))
        {
            face = ReadFace(faceIndex);
            _faces.Add(faceIndex, face);
        }

        return face;
    }

    /// <summary>Checks that the file was not written to while it was read.</summary>
    /// <exception cref="System.IO.IOException">The file changed.</exception>
    internal void EnsureUnchanged() => _image.EnsureUnchanged();

    /// <inheritdoc />
    public void Dispose() => _image.Dispose();

    private SubsetFontFace ReadFace(int faceIndex)
    {
        ReadDirectories();
        if (OpenTypeFontReader.FindFace(_image.Data, faceIndex) is not { } face)
        {
            _image.ReadAll();
            return new SubsetFontFace(_image, faceIndex, null, false);
        }

        _image.Read(face.Tables.Values.Where(table => !GlyphOutlines.IsOutlineTable(table.Tag) && !_droppedTables.Contains(table.Tag)).Select(RangeOf));
        var outlines = GlyphOutlines.Find(_image, face);
        if (outlines is null)
        {
            _image.Read(face.Tables.Values.Where(table => GlyphOutlines.IsOutlineTable(table.Tag)).Select(RangeOf));
        }

        var replacements = SubsetSource.Replacements(face, out var mapsThroughLegacyCmap);
        if (replacements.Count > 0)
        {
            Replace(face, replacements);
        }

        return new SubsetFontFace(_image, faceIndex, outlines, mapsThroughLegacyCmap);
    }

    // Reads the directory of every Face, as OpenTypeFontReader checks them all.
    private void ReadDirectories()
    {
        var data = _image.Data.Span;
        if (data.Length < SfntHeaderLength)
        {
            return;
        }

        long[] directories = [0];
        if (BinaryPrimitives.ReadUInt32BigEndian(data) == _collectionTag)
        {
            var count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[8..]), (uint)(data.Length - SfntHeaderLength) / 4);
            count = Math.Min(count, OpenTypeFontReader.MaximumFaceCount);
            _image.Read([(SfntHeaderLength, SfntHeaderLength + (count * 4L))]);
            directories = new long[count];
            for (var index = 0; index < count; index++)
            {
                directories[index] = BinaryPrimitives.ReadUInt32BigEndian(data[(SfntHeaderLength + (index * 4))..]);
            }
        }

        directories = [.. directories.Where(offset => offset <= _image.Data.Length - SfntHeaderLength)];
        _image.Read(directories.Select(offset => (offset, offset + SfntHeaderLength)));
        _image.Read([.. directories.Select(offset => (offset, offset + SfntHeaderLength + (BinaryPrimitives.ReadUInt16BigEndian(_image.Data.Span[(int)(offset + 4)..]) * (long)TableRecordLength)))]);
    }

    /// <summary>
    /// Points a Face at other tables, which follow the file in memory, so that it needs no copy of its own. Its directory
    /// is sorted as well, as <see cref="StandaloneFace.Copy"/> writes one.
    /// </summary>
    private void Replace(OpenTypeFace face, IReadOnlyDictionary<uint, byte[]> replacements)
    {
        var directory = new byte[face.Tables.Count * TableRecordLength];
        var record = directory.AsSpan();
        foreach (var table in face.Tables.Values.OrderBy(table => table.Tag))
        {
            var (checksum, offset, length) = replacements.TryGetValue(table.Tag, out var replacement)
                ? (SfntChecksum.Compute(replacement), _image.Append(replacement), replacement.Length)
                : (table.Checksum, table.Offset, table.Length);
            BinaryPrimitives.WriteUInt32BigEndian(record, table.Tag);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], checksum);
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)length);
            record = record[TableRecordLength..];
        }

        _image.Overwrite(face.DirectoryOffset + SfntHeaderLength, directory);
    }

    private static (long Start, long End) RangeOf(OpenTypeTable table) => (table.Offset, (long)table.Offset + table.Length);
}
