using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Inventory;

public sealed class FontFingerprintBuilderTests
{
    // The Mapping fingerprint is stored in the deep-evidence cache and compared with freshly built ones,
    // and DeepEvidenceKey does not carry this format: changing these bytes needs a new key.
    [Theory]
    [InlineData(1, false)]
    [InlineData(20000, true)]
    public void BuildFace_ShouldPreserveCanonicalMappingByteFormat(int count, bool variations)
    {
        var bytes = TestFontBuilder.Sfnt().WithName("Mapping")
            .WithCmapFormat12And14(0, (uint)(count - 1), 0xfe0f).Build();
        var face = OpenTypeFontReader.Read(bytes).Faces[0];
        if (variations)
        {
            var cmap = new byte[86];
            face.Tables[OpenTypeTag.FromString("cmap")].Data.Span.CopyTo(cmap);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(50), 38);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(61), 21);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(65), 29);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(69), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(77), 1);
            cmap[83] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(84), 2);
            bytes = TestFontBuilder.Sfnt().WithName("Mapping").WithTable("cmap", cmap).Build();
            face = OpenTypeFontReader.Read(bytes).Faces[0];
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(count);
        for (uint index = 0; index < count; index++)
        {
            writer.Write(index);
            writer.Write((ushort)(index + 1));
        }

        writer.Write(variations ? 2 : 0);
        if (variations)
        {
            for (uint index = 0; index < 2; index++)
            {
                writer.Write(0xfe0fU);
                writer.Write(index);
                writer.Write((ushort)(index + 1));
            }
        }

        writer.Write(1); // One variation selector.
        writer.Write(0xfe0fU);
        var canonical = stream.ToArray();
        var hashInput = new byte[8 + canonical.Length];
        "cmap"u8.CopyTo(hashInput);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(hashInput.AsSpan(4), canonical.Length);
        canonical.CopyTo(hashInput, 8);

        var result = FontFingerprintBuilder.BuildFace(face);

        Assert.True(result.IsSemanticEvidenceComplete);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(hashInput), result.SemanticFingerprints[FontSemanticGroup.Mapping].ToArray());
    }

    [Fact]
    public void BuildFace_ShouldNotAllocateInProportionToUnmodifiedTableSize()
    {
        var bytes = TestFontBuilder.Sfnt().WithTable("GPOS", new byte[1024 * 1024]).Build();
        var face = OpenTypeFontReader.Read(bytes).Faces[0];
        var expected = FontFingerprintBuilder.BuildFace(face);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var actual = FontFingerprintBuilder.BuildFace(face);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(expected.StrictFingerprint.ToArray(), actual.StrictFingerprint.ToArray());
        Assert.Equal(expected.SemanticFingerprints[FontSemanticGroup.Layout].ToArray(), actual.SemanticFingerprints[FontSemanticGroup.Layout].ToArray());
        Assert.True(allocated < 64 * 1024, $"Fingerprinting allocated {allocated} bytes for an unchanged table.");
    }

    [Fact]
    public void BuildFace_ShouldPreserveInputWhenNormalizingMetadata()
    {
        var bytes = TestFontBuilder.Sfnt().WithHead(123)
            .WithStyleMetadata(400, 5, false, false).WithName("Example").Build();
        byte[] original = [.. bytes];
        var face = OpenTypeFontReader.Read(bytes).Faces[0];

        var first = FontFingerprintBuilder.BuildFace(face);
        var second = FontFingerprintBuilder.BuildFace(face);

        Assert.Equal(original, bytes);
        Assert.Equal(first.StrictFingerprint.ToArray(), second.StrictFingerprint.ToArray());
        foreach (var group in first.SemanticFingerprints)
        {
            Assert.Equal(group.Value.ToArray(), second.SemanticFingerprints[group.Key].ToArray());
        }
    }

    [Fact]
    public void BuildFace_ShouldIgnoreContainerOffsetsAndHeadChecksumAdjustment()
    {
        var first = TestFontBuilder.Sfnt().WithHead(1).WithName("Example").Build();
        var second = TestFontBuilder.Sfnt().WithHead(9).WithName("Example").PadTablesBy(32).Build();

        var firstFingerprint = FontFingerprintBuilder.BuildFace(OpenTypeFontReader.Read(first).Faces[0]);
        var secondFingerprint = FontFingerprintBuilder.BuildFace(OpenTypeFontReader.Read(second).Faces[0]);

        Assert.Equal(firstFingerprint.StrictFingerprint.ToArray(), secondFingerprint.StrictFingerprint.ToArray());
    }

    [Fact]
    public void BuildFace_ShouldSeparateMetadataFromEqualLayoutEvidence()
    {
        var first = TestFontBuilder.Sfnt().WithName("First").WithTable("GPOS", [1, 2, 3]).Build();
        var second = TestFontBuilder.Sfnt().WithName("Second").WithTable("GPOS", [1, 2, 3]).Build();

        var firstFingerprint = FontFingerprintBuilder.BuildFace(OpenTypeFontReader.Read(first).Faces[0]);
        var secondFingerprint = FontFingerprintBuilder.BuildFace(OpenTypeFontReader.Read(second).Faces[0]);

        Assert.NotEqual(firstFingerprint.StrictFingerprint.ToArray(), secondFingerprint.StrictFingerprint.ToArray());
        Assert.NotEqual(
            firstFingerprint.SemanticFingerprints[FontSemanticGroup.Metadata].ToArray(),
            secondFingerprint.SemanticFingerprints[FontSemanticGroup.Metadata].ToArray());
        Assert.Equal(
            firstFingerprint.SemanticFingerprints[FontSemanticGroup.Layout].ToArray(),
            secondFingerprint.SemanticFingerprints[FontSemanticGroup.Layout].ToArray());
    }

    [Fact]
    public void BuildFace_ShouldMatchCorrespondingFacesAcrossCollectionContainers()
    {
        var face = TestFontBuilder.Sfnt().WithHead(123).WithName("Collection Face").Build();
        var standalone = OpenTypeFontReader.Read(face).Faces[0];
        var collected = OpenTypeFontReader.Read(TestFontBuilder.Collection(face)).Faces[0];

        var standaloneFingerprint = FontFingerprintBuilder.BuildFace(standalone);
        var collectedFingerprint = FontFingerprintBuilder.BuildFace(collected);

        Assert.Equal(
            standaloneFingerprint.StrictFingerprint.ToArray(),
            collectedFingerprint.StrictFingerprint.ToArray());
        Assert.Equal(
            standaloneFingerprint.StrictFingerprint.ToArray(),
            FontFingerprintBuilder.BuildStrictFingerprint(standalone).ToArray());
        Assert.Equal(
            collectedFingerprint.StrictFingerprint.ToArray(),
            FontFingerprintBuilder.BuildStrictFingerprint(collected).ToArray());
    }

    [Theory]
    [InlineData("head", 4, false)] // fontRevision
    [InlineData("head", 28, false)] // modified
    [InlineData("head", 36, false)] // xMin
    [InlineData("hhea", 10, false)] // advanceWidthMax
    [InlineData("hhea", 16, false)] // xMaxExtent
    [InlineData("hhea", 34, false)] // numberOfHMetrics
    [InlineData("OS/2", 2, false)] // xAvgCharWidth
    [InlineData("OS/2", 58, false)] // achVendID
    [InlineData("post", 0, false)] // version
    [InlineData("head", 18, true)] // unitsPerEm
    [InlineData("hhea", 4, true)] // ascender
    [InlineData("hhea", 20, true)] // caretSlopeRun
    [InlineData("OS/2", 68, true)] // sTypoAscender
    [InlineData("post", 8, true)] // underlinePosition
    [InlineData("maxp", 4, true)] // numGlyphs
    [InlineData("vhea", 4, true)] // vertTypoAscender
    public void BuildFontMetrics_ShouldIgnoreWhatARedrawnGlyphMovesAndKeepLineMetrics(string tag, int offset, bool changes)
    {
        var original = FontMetrics(tables => { });
        var edited = FontMetrics(tables => tables[tag][offset] ^= 0x5a);

        Assert.Equal(changes, !original.SequenceEqual(edited));
    }

    [Fact]
    public void BuildFontMetrics_ShouldTellAnAbsentTableFromAPresentOne()
    {
        Assert.NotEqual(FontMetrics(tables => { }), FontMetrics(tables => tables.Remove("vhea")));
    }

    private static byte[] FontMetrics(Action<Dictionary<string, byte[]>> edit)
    {
        var tables = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = Filled(54, 1),
            ["hhea"] = Filled(36, 2),
            ["maxp"] = Filled(6, 3),
            ["OS/2"] = Filled(96, 4),
            ["post"] = Filled(32, 5),
            ["vhea"] = Filled(36, 6)
        };
        edit(tables);
        var builder = TestFontBuilder.Sfnt().WithName("Metrics");
        foreach (var (tag, data) in tables)
        {
            builder.WithTable(tag, data);
        }

        return FontFingerprintBuilder.BuildFontMetrics(OpenTypeFontReader.Read(builder.Build()).Faces[0]).ToArray();
    }

    private static byte[] Filled(int length, byte seed)
        => [.. Enumerable.Range(0, length).Select(index => (byte)(seed + index))];
}
