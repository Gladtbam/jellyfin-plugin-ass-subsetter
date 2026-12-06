using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Builds deterministic fingerprints without generated identifiers or analysis scores.</summary>
public static class FontInventoryInputComparer
{
    /// <summary>Captures canonical inventory, policy and evidence inputs.</summary>
    /// <param name="files">Completely observed physical files.</param>
    /// <param name="policy">The configuration captured for this scan.</param>
    /// <param name="evidenceKey">The current analysis compatibility key.</param>
    /// <returns>Canonical fingerprints.</returns>
    public static FontAnalysisInputSnapshot Capture(IReadOnlyList<FontFileRecord> files, FontDirectoryPolicyResolver policy, string evidenceKey)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(policy);

        (var policyFingerprint, var evidenceFingerprint) = CaptureSettings(policy, evidenceKey);
        return new(HashInventory(files), policyFingerprint, evidenceFingerprint) { InspectionVersion = FontFaceInspector.InspectionVersion };
    }

    /// <summary>Explains the changed inputs.</summary>
    /// <param name="previous">The published input, if present.</param>
    /// <param name="current">The current observation.</param>
    /// <returns>Stable reason codes.</returns>
    public static IReadOnlyList<string> GetChangeReasons(FontAnalysisInputSnapshot? previous, FontAnalysisInputSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (previous is null)
        {
            return ["initial-scan"];
        }

        var reasons = new List<string>();
        if (previous.InventoryFingerprint != current.InventoryFingerprint)
        {
            reasons.Add("files-changed");
        }

        if (previous.PolicyFingerprint != current.PolicyFingerprint)
        {
            reasons.Add("directory-policy-changed");
        }

        if (previous.EvidenceFingerprint != current.EvidenceFingerprint)
        {
            reasons.Add("evidence-version-changed");
        }

        // Re-inspected records can match the old ones exactly; the generation must still be rewritten to record the
        // new version, or every scan would inspect the whole library again.
        if (previous.InspectionVersion != current.InspectionVersion)
        {
            reasons.Add("inspection-version-changed");
        }

        return reasons;
    }

    internal static (string PolicyFingerprint, string EvidenceFingerprint) CaptureSettings(FontDirectoryPolicyResolver policy, string evidenceKey) =>
        (Hash(JsonSerializer.Serialize(policy.ConfiguredRoots)), Hash(evidenceKey));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Streams a canonical binary form of the inventory into the digest, so the cost stays linear and the memory
    // constant however large the library is. Every value a scan observes is written, in a fixed order, with lengths
    // before variable data; database identifiers, errors and analysis scores are left out.
    private static string HashInventory(IReadOnlyList<FontFileRecord> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var writer = new BinaryWriter(new BufferedStream(new HashingStream(hash), 64 * 1024), Encoding.UTF8))
        {
            writer.Write("font-inventory-v2");
            writer.Write(files.Count);
            foreach (var file in files.OrderBy(file => file.NormalizedPath, StringComparer.Ordinal))
            {
                WriteFile(writer, file);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void WriteFile(BinaryWriter writer, FontFileRecord file)
    {
        writer.Write(file.Path);
        writer.Write(file.NormalizedPath);
        writer.Write(file.PhysicalIdentity);
        writer.Write(file.PathAliases.Count);
        foreach (var alias in file.PathAliases.OrderBy(path => path, FontPathComparison.Comparer))
        {
            writer.Write(alias);
        }

        writer.Write(file.Size);
        writer.Write(file.ModifiedUtc.UtcTicks);
        writer.Write(file.ModifiedUtc.Offset.Ticks);
        WriteBytes(writer, file.Sha256.Span);
        writer.Write((int)file.DirectoryPolicy);
        writer.Write((int)file.LinkKind);
        writer.Write((int)file.Health);
        writer.Write(file.Faces.Count);
        foreach (var face in file.Faces.OrderBy(face => face.FaceIndex))
        {
            WriteFace(writer, face);
        }
    }

    private static void WriteFace(BinaryWriter writer, FontFaceRecord face)
    {
        writer.Write(face.FaceIndex);
        WriteBytes(writer, face.StrictFingerprint.Span);
        writer.Write(face.FamilyName);
        writer.Write(face.StyleName);
        writer.Write(face.Names.Count);
        foreach (var name in face.Names)
        {
            writer.Write(name);
        }

        writer.Write(face.NameRecords.Count);
        foreach (var record in face.NameRecords)
        {
            writer.Write(record.PlatformId);
            writer.Write(record.EncodingId);
            writer.Write(record.LanguageId);
            writer.Write(record.NameId);
            writer.Write(record.Value);
        }

        WriteCoverage(writer, face.UnicodeCoverage);
        writer.Write(face.VariationAxes.Count);
        foreach (var axis in face.VariationAxes)
        {
            writer.Write(axis.Tag);
            writer.Write(axis.MinimumValue);
            writer.Write(axis.DefaultValue);
            writer.Write(axis.MaximumValue);
            writer.Write(axis.Flags);
            writer.Write(axis.NameId);
        }

        writer.Write(face.NamedInstances.Count);
        foreach (var instance in face.NamedInstances)
        {
            writer.Write(instance.Index);
            writer.Write(instance.SubfamilyName);
            writer.Write(instance.FullName);
            WriteOptional(writer, instance.PostScriptName);
            writer.Write(instance.Coordinates.Count);
            foreach (var coordinate in instance.Coordinates)
            {
                writer.Write(coordinate.Tag);
                writer.Write(coordinate.Value);
            }

            writer.Write(instance.Weight);
            writer.Write(instance.Width);
            writer.Write(instance.IsItalic);
        }

        writer.Write(face.Weight);
        writer.Write(face.Width);
        writer.Write(face.Slant);
        writer.Write(face.IsItalic);
        writer.Write(face.IsFixedPitch);
        writer.Write(face.Technology);
        writer.Write(face.UnitsPerEm);
        WriteOptional(writer, face.Version);
    }

    // The bytes UnicodeCoverageCodec stores the coverage as, eight per range, written without building the array.
    private static void WriteCoverage(BinaryWriter writer, IReadOnlyList<UnicodeRange> coverage)
    {
        writer.Write(checked(coverage.Count * 8));
        Span<byte> range = stackalloc byte[8];
        for (var index = 0; index < coverage.Count; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(range, coverage[index].Start);
            BinaryPrimitives.WriteUInt32BigEndian(range[4..], coverage[index].End);
            writer.Write(range);
        }
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static void WriteOptional(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null)
        {
            writer.Write(value);
        }
    }

    /// <summary>A write-only stream that appends everything written to it to a digest.</summary>
    private sealed class HashingStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);

        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    }
}
