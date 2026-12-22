using System.Buffers.Binary;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

/// <summary>Builds glyf variable fonts with named instances, small enough for HarfBuzz to instance in a test.</summary>
internal static class VariableFontFixture
{
    internal static byte[] Create(Axis[] axes, Instance[] instances, params (ushort PlatformId, ushort EncodingId, ushort LanguageId, ushort NameId, string Value)[] names)
        => GeneratedAnalysisFont.Create(modify: tables =>
        {
            tables["fvar"] = Fvar(axes, instances);
            tables["gvar"] = EmptyGvar(axes.Length, GeneratedAnalysisFont.GlyphCount);
            tables["name"] = OpenTypeFontReader.Read(TestFontBuilder.Sfnt().WithNameRecords(names).Build()).Faces[0].Tables[OpenTypeTag.FromString("name")].Data.ToArray();
        });

    /// <summary>A US-English Windows name record, the kind every tool reads first.</summary>
    internal static (ushort PlatformId, ushort EncodingId, ushort LanguageId, ushort NameId, string Value) English(ushort nameId, string value)
        => (3, 1, 0x0409, nameId, value);

    /// <summary>The published Face lookup would build from inspecting the font.</summary>
    internal static RuntimeFontFace Publish(InspectedFontFace face, long id, string path) => new(
        id, path, face.FaceIndex, face.FamilyName, face.StyleName, face.Names, face.Weight, face.Width, face.Slant, face.IsItalic, face.IsFixedPitch, face.Technology, 0, false)
    {
        NameRecords = face.NameRecords,
        UnicodeCoverage = [.. face.UnicodeCoverage],
        VariationAxes = face.VariationAxes,
        NamedInstances = face.NamedInstances
    };

    internal static byte[] Fvar(Axis[] axes, Instance[] instances)
    {
        // Instance records carry a PostScript name ID only when one of them names one, as in fonts.
        var postScriptNames = instances.Any(instance => instance.PostScriptNameId is not null);
        var instanceSize = 4 + (axes.Length * 4) + (postScriptNames ? 2 : 0);
        var instancesOffset = 16 + (axes.Length * 20);
        var table = new byte[instancesOffset + (instances.Length * instanceSize)];
        Write16(table, 0, 1, 0, 16, 2, (ushort)axes.Length, 20, (ushort)instances.Length, (ushort)instanceSize);
        for (var axis = 0; axis < axes.Length; axis++)
        {
            var record = table.AsSpan(16 + (axis * 20));
            BinaryPrimitives.WriteUInt32BigEndian(record, OpenTypeTag.FromString(axes[axis].Tag));
            WriteFixed(record[4..], axes[axis].Minimum);
            WriteFixed(record[8..], axes[axis].Default);
            WriteFixed(record[12..], axes[axis].Maximum);
            Write16(record, 16, 0, (ushort)(256 + axis));
        }

        for (var index = 0; index < instances.Length; index++)
        {
            var record = table.AsSpan(instancesOffset + (index * instanceSize), instanceSize);
            Write16(record, 0, instances[index].SubfamilyNameId, 0);
            for (var axis = 0; axis < axes.Length; axis++)
            {
                WriteFixed(record[(4 + (axis * 4))..], instances[index].Coordinates[axis]);
            }

            if (postScriptNames)
            {
                Write16(record, instanceSize - 2, instances[index].PostScriptNameId ?? 0xFFFF);
            }
        }

        return table;
    }

    internal static byte[] EmptyGvar(int axisCount, int glyphCount)
    {
        var length = 20 + ((glyphCount + 1) * 2);
        var table = new byte[length];
        Write16(table, 0, 1, 0, (ushort)axisCount, 0);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8), (uint)length);
        Write16(table, 12, (ushort)glyphCount, 0);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), (uint)length);
        return table;
    }

    private static void WriteFixed(Span<byte> target, float value)
        => BinaryPrimitives.WriteInt32BigEndian(target, (int)Math.Round(value * 65536));

    private static void Write16(Span<byte> target, int offset, params ushort[] values)
    {
        for (var index = 0; index < values.Length; index++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(target[(offset + (index * 2))..], values[index]);
        }
    }

    internal sealed record Axis(string Tag, float Minimum, float Default, float Maximum);

    internal sealed record Instance(ushort SubfamilyNameId, float[] Coordinates, ushort? PostScriptNameId = null);
}
