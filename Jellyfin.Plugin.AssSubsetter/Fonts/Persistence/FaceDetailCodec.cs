using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Encodes the details of a Face for storage once per distinct content, and decodes them.</summary>
/// <remarks>
/// Floats in axes and instance coordinates round-trip exactly through JSON, so a record read back fingerprints as it
/// was inspected. Name records and coverage use the encodings the version 10 tables stored, byte for byte, so the
/// upgrade computes the same digests that later writes of the same Faces do.
/// </remarks>
internal static class FaceDetailCodec
{
    /// <summary>Encodes the details of a Face and their digest.</summary>
    /// <param name="face">The inventory Face.</param>
    /// <returns>The column values and the digest that identifies them.</returns>
    internal static EncodedFaceDetail Encode(FontFaceRecord face) => Encode(
        SerializeNames(face.Names),
        SerializeAxes(face.VariationAxes),
        SerializeInstances(face.NamedInstances),
        SerializeNameRecords(face.NameRecords),
        UnicodeCoverageCodec.Encode(face.UnicodeCoverage));

    /// <summary>Computes the digest of column values that were already encoded.</summary>
    /// <param name="namesJson">The lookup names.</param>
    /// <param name="axesJson">The variation axes.</param>
    /// <param name="instancesJson">The named instances.</param>
    /// <param name="nameRecordsJson">The name records.</param>
    /// <param name="coverage">The encoded coverage; empty when the Face maps no ordinary character.</param>
    /// <returns>The column values and their digest.</returns>
    internal static EncodedFaceDetail Encode(string namesJson, string axesJson, string instancesJson, string nameRecordsJson, byte[] coverage)
    {
        // Each value is prefixed with its length, so no two different sets of values hash the same bytes.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, Encoding.UTF8.GetBytes(namesJson));
        Append(hash, Encoding.UTF8.GetBytes(axesJson));
        Append(hash, Encoding.UTF8.GetBytes(instancesJson));
        Append(hash, Encoding.UTF8.GetBytes(nameRecordsJson));
        Append(hash, coverage);
        return new EncodedFaceDetail(hash.GetHashAndReset(), namesJson, axesJson, instancesJson, nameRecordsJson, coverage);
    }

    internal static string SerializeNames(IReadOnlyList<string> names) => JsonSerializer.Serialize(names);

    internal static string SerializeAxes(IReadOnlyList<FontVariationAxis> axes) => JsonSerializer.Serialize(axes);

    internal static string SerializeInstances(IReadOnlyList<FontNamedInstance> instances) => JsonSerializer.Serialize(instances);

    internal static string SerializeNameRecords(IReadOnlyList<OpenTypeNameRecord> records) => JsonSerializer.Serialize(records);

    /// <summary>Decodes stored details.</summary>
    /// <param name="namesJson">The lookup names.</param>
    /// <param name="axesJson">The variation axes.</param>
    /// <param name="instancesJson">The named instances.</param>
    /// <param name="nameRecordsJson">The name records.</param>
    /// <param name="coverage">The encoded coverage, or null when it was not read.</param>
    /// <param name="pages">The pages the coverage shares with that of the other Faces decoded with them.</param>
    /// <returns>The decoded details.</returns>
    internal static FaceDetail Decode(string namesJson, string axesJson, string instancesJson, string nameRecordsJson, byte[]? coverage, CoveragePages pages) => new(
        Deserialize<string>(namesJson),
        Deserialize<FontVariationAxis>(axesJson),
        Deserialize<FontNamedInstance>(instancesJson),
        Deserialize<OpenTypeNameRecord>(nameRecordsJson),
        coverage is null || coverage.Length == 0 ? [] : UnicodeCoverageCodec.Decode(coverage, pages));

    private static T[] Deserialize<T>(string json) => JsonSerializer.Deserialize<T[]>(json) ?? [];

    private static void Append(IncrementalHash hash, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, value.Length);
        hash.AppendData(length);
        hash.AppendData(value);
    }
}
