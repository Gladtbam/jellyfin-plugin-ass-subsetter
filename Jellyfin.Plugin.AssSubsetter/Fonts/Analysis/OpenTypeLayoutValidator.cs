using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>
/// Structurally validates the OpenType layout tables HarfBuzz reads while libass shapes text: every GSUB lookup type
/// (1-8, extension included), every GPOS lookup type (1-9), GDEF, and the OpenType and Apple 'kern' formats 0 and 2.
/// BASE and JSTF, which shaping does not read but which many shipping fonts carry, are validated too.
/// </summary>
/// <remarks>
/// HarfBuzz's own sanitizer is not usable as the validator: it silently zeroes a damaged subtable offset and keeps the
/// rest of the table, and no public API reports that it did. A font with a broken lookup would therefore still look
/// healthy through HarfBuzz. This parser follows the checks of OpenType Sanitizer (bounds, sorted coverage, glyph IDs
/// inside the font, lookup indices inside the lookup list) so that a damaged subtable fails instead of disappearing.
/// Values HarfBuzz ignores at run time without reading out of bounds (an unknown device format, a class value with no
/// rule) are accepted.
/// <para>
/// Every structure is validated once per offset, however many records point to it, and the whole table may cost only
/// a fixed amount of work per byte, so a small crafted table whose offsets fan out to the same data cannot take long;
/// past that budget the table is left unknown.
/// </para>
/// </remarks>
internal sealed partial class OpenTypeLayoutValidator
{
    private const int ValidatedSubtable = 1;
    private const int ValidatedClassDef = 2;
    private const int ValidatedDevice = 3;
    private const int ValidatedAnchor = 4;
    private const int ValidatedRuleSet = 5;
    private const int ValidatedMarkArray = 6;
    private const int ValidatedAnchorMatrix = 7;
    private const int ValidatedPairSet = 8;
    private const int ValidatedSequence = 9;
    private const int ValidatedFeature = 10;
    private const int ValidatedScript = 11;
    private const int ValidatedLanguage = 12;
    private const int ValidatedLookup = 13;
    private const int ValidatedRule = 14;
    private const int ValidatedLigature = 15;
    private const int ValidatedConditionSet = 16;
    private const int ValidatedFeatureSubstitution = 17;
    private const int ValidatedLigatureGlyph = 18;
    private const int ValidatedBaseScript = 19;
    private const int ValidatedMinMax = 20;
    private const int ValidatedJustificationScript = 21;
    private const int ValidatedJustificationLanguage = 22;
    private const int ValidatedModificationList = 23;
    private const int ValidatedJustificationMaximum = 24;
    private const int ValidatedJustificationPriority = 25;

    // Each array element validated costs one unit, and a valid table, with each structure read once, costs about one
    // unit for every two bytes. The budget leaves ample room above that and stops a table whose offsets make the same
    // data be read again and again.
    private const int WorkPerTableByte = 8;
    private const int MinimumWork = 4096;
    private const int CancellationCheckInterval = 4096;

    // The count of a coverage whose ranges overlap too much to tell which index HarfBuzz finds for a glyph.
    private const int IndeterminateCoverage = int.MaxValue;

    private readonly ReadOnlyMemory<byte> _table;
    private readonly int _glyphCount;
    private readonly Dictionary<int, int> _coverage = [];
    private readonly HashSet<(int Kind, int Offset, int Parameter)> _validated = [];
    private readonly Dictionary<int, int> _variationDataItems = [];
    private readonly CancellationToken _cancellationToken;
    private int _markGlyphSetCount;
    private IReadOnlyList<int>? _variationItemCounts;
    private int _lookupCount;
    private bool _unknown;
    private long _remainingWork;
    private bool _exhausted;

    private OpenTypeLayoutValidator(ReadOnlyMemory<byte> table, int glyphCount, CancellationToken cancellationToken)
    {
        _table = table;
        _glyphCount = glyphCount;
        _cancellationToken = cancellationToken;
        _remainingWork = MinimumWork + ((long)WorkPerTableByte * table.Length);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private ReadOnlySpan<byte> Data => _table.Span;

    // A table that ran out of work was not shown to be damaged, so it stays unknown even where its walk stopped early.
    private FontVerificationStatus Finish(bool valid)
    {
        if (_exhausted || (valid && _unknown))
        {
            return FontVerificationStatus.Unknown;
        }

        return valid ? FontVerificationStatus.Passed : FontVerificationStatus.Failed;
    }

    /// <summary>Validates GDEF and returns what GSUB and GPOS may reference from it.</summary>
    /// <param name="table">The GDEF table bytes.</param>
    /// <param name="glyphCount">The face's glyph count from maxp.</param>
    /// <param name="summary">The mark glyph set count and variation store shape.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus ValidateGlyphDefinitions(
        ReadOnlyMemory<byte> table, int glyphCount, out OpenTypeGlyphDefinitionSummary summary, CancellationToken cancellationToken = default)
    {
        summary = OpenTypeGlyphDefinitionSummary.Absent;
        var validator = new OpenTypeLayoutValidator(table, glyphCount, cancellationToken);
        var status = validator.Finish(glyphCount > 0 && validator.ValidateGlyphDefinitionTable(out summary));
        if (validator._exhausted)
        {
            // What GSUB and GPOS may reference is not known, so nothing they reference is refused on its account.
            summary = OpenTypeGlyphDefinitionSummary.Unverified;
        }
        else if (status == FontVerificationStatus.Failed)
        {
            summary = OpenTypeGlyphDefinitionSummary.Absent;
        }

        return status;
    }

    /// <summary>Validates one GSUB or GPOS table.</summary>
    /// <param name="table">The table bytes.</param>
    /// <param name="substitution">Whether the table is GSUB.</param>
    /// <param name="glyphCount">The face's glyph count from maxp.</param>
    /// <param name="glyphDefinitions">The GDEF summary; mark filtering sets and variation indices refer to it.</param>
    /// <param name="lookupCount">The raw lookup count, or -1 when the table failed.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus ValidateLookupTable(
        ReadOnlyMemory<byte> table,
        bool substitution,
        int glyphCount,
        OpenTypeGlyphDefinitionSummary glyphDefinitions,
        out int lookupCount,
        CancellationToken cancellationToken = default)
    {
        var validator = new OpenTypeLayoutValidator(table, glyphCount, cancellationToken)
        {
            _markGlyphSetCount = glyphDefinitions.MarkGlyphSetCount,
            _variationItemCounts = glyphDefinitions.VariationItemCounts
        };
        var status = validator.Finish(glyphCount > 0 && validator.ValidateLookupTableCore(substitution));
        lookupCount = status == FontVerificationStatus.Failed ? -1 : validator._lookupCount;
        return status;
    }

    /// <summary>Validates a BASE table.</summary>
    /// <param name="table">The table bytes.</param>
    /// <param name="glyphCount">The face's glyph count from maxp.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus ValidateBaseline(ReadOnlyMemory<byte> table, int glyphCount, CancellationToken cancellationToken = default)
    {
        var validator = new OpenTypeLayoutValidator(table, glyphCount, cancellationToken);
        return validator.Finish(glyphCount > 0 && validator.ValidateBaselineTable());
    }

    /// <summary>Validates a JSTF table, including the GPOS lookups of its JstfMax tables.</summary>
    /// <param name="table">The table bytes.</param>
    /// <param name="glyphCount">The face's glyph count from maxp.</param>
    /// <param name="substitutionLookups">The GSUB lookup count JstfModList entries may name.</param>
    /// <param name="positioningLookups">The GPOS lookup count JstfModList entries may name.</param>
    /// <param name="glyphDefinitions">The GDEF summary.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus ValidateJustification(
        ReadOnlyMemory<byte> table,
        int glyphCount,
        int substitutionLookups,
        int positioningLookups,
        OpenTypeGlyphDefinitionSummary glyphDefinitions,
        CancellationToken cancellationToken = default)
    {
        var validator = new OpenTypeLayoutValidator(table, glyphCount, cancellationToken)
        {
            _markGlyphSetCount = glyphDefinitions.MarkGlyphSetCount,
            _variationItemCounts = glyphDefinitions.VariationItemCounts
        };
        return validator.Finish(glyphCount > 0 && validator.ValidateJustificationTable(Math.Max(0, substitutionLookups), Math.Max(0, positioningLookups)));
    }

    /// <summary>Validates an OpenType or Apple 'kern' table; state-machine formats 1 and 3 stay unknown.</summary>
    /// <param name="table">The table bytes.</param>
    /// <param name="glyphCount">The face's glyph count from maxp.</param>
    /// <param name="cancellationToken">Cancels validation.</param>
    /// <returns>The validation status.</returns>
    internal static FontVerificationStatus ValidateKerning(ReadOnlyMemory<byte> table, int glyphCount, CancellationToken cancellationToken = default)
    {
        var validator = new OpenTypeLayoutValidator(table, glyphCount, cancellationToken);
        return validator.Finish(glyphCount > 0 && validator.ValidateKerningTable());
    }

    private int CoverageAt(int parent, int relative, int minimum)
        => relative < minimum ? -1 : Coverage(parent + relative);

    private int Coverage(int offset)
    {
        if (_coverage.TryGetValue(offset, out var cached))
        {
            return cached;
        }

        var count = ReadCoverage(offset);
        _coverage[offset] = count;
        return count;
    }

    private static bool CoverageCountIs(int coverage, int count) => coverage == count || coverage == IndeterminateCoverage;

    // Whether a single substitution's delta keeps every glyph of a validated coverage inside the font. HarfBuzz adds the
    // delta modulo 65536, so a range stays inside only if it does not wrap, and glyph 65535 is never inside.
    private bool DeltaStaysInFont(int coverage, int delta)
    {
        int format = Read16(coverage);
        int count = Read16(coverage + 2);
        for (var index = 0; index < count; index++)
        {
            var record = format == 1 ? coverage + 4 + (index * 2) : coverage + 4 + (index * 6);
            int first = Read16(record);
            var last = format == 1 ? first : Read16(record + 2);
            if (!Step() || ((first + delta) & 0xFFFF) + (last - first) >= _glyphCount)
            {
                return false;
            }
        }

        return true;
    }

    private int ReadCoverage(int offset)
    {
        if (!Fits(offset, 4))
        {
            return -1;
        }

        int format = Read16(offset);
        int count = Read16(offset + 2);
        if (format == 1)
        {
            if (!Fits(offset + 4, count * 2))
            {
                return -1;
            }

            var previous = -1;
            for (var index = 0; index < count; index++)
            {
                // Binary search needs ascending glyphs; a repeated glyph (seen in shipping fonts) is harmless.
                int glyph = Read16(offset + 4 + (index * 2));
                if (!Step() || glyph >= _glyphCount || glyph < previous)
                {
                    return -1;
                }

                previous = glyph;
            }

            return count;
        }

        if (format != 2 || !Fits(offset + 4, count * 6))
        {
            return -1;
        }

        var covered = 0;
        var lastStart = -1;
        var lastEnd = -1;
        var indeterminate = false;
        for (var index = 0; index < count; index++)
        {
            var record = offset + 4 + (index * 6);
            int start = Read16(record);
            int end = Read16(record + 2);
            int startIndex = Read16(record + 4);

            // Ranges out of order make HarfBuzz's binary search miss glyphs. A range that starts on the glyph the one
            // before it ends on, as some shipping fonts have, is found either way; its first index may count that glyph
            // once or twice. A deeper overlap leaves which range, and so which index, HarfBuzz finds unknown.
            if (!Step() || start > end || end >= _glyphCount || start < lastStart)
            {
                return -1;
            }

            if (start >= lastEnd)
            {
                if (startIndex != covered && !(start == lastEnd && startIndex == covered - 1))
                {
                    return -1;
                }
            }
            else
            {
                indeterminate = true;
            }

            covered = (start >= lastEnd ? startIndex : Math.Max(covered, startIndex)) + (end - start + 1);
            lastStart = start;
            lastEnd = Math.Max(lastEnd, end);
        }

        if (indeterminate)
        {
            _unknown = true;
            return IndeterminateCoverage;
        }

        return covered;
    }

    private bool NullableClassDef(int parent, int relative, int minimum)
    {
        if (relative == 0)
        {
            return true;
        }

        var offset = parent + relative;
        if (relative < minimum)
        {
            return false;
        }

        if (!_validated.Add((ValidatedClassDef, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 4))
        {
            return false;
        }

        int format = Read16(offset);
        if (format == 1)
        {
            return Fits(offset, 6) && Fits(offset + 6, Read16(offset + 4) * 2);
        }

        if (format != 2)
        {
            return false;
        }

        int count = Read16(offset + 2);
        if (!Fits(offset + 4, count * 6))
        {
            return false;
        }

        var lastStart = -1;
        var lastEnd = -1;
        for (var index = 0; index < count; index++)
        {
            var record = offset + 4 + (index * 6);
            int start = Read16(record);
            int end = Read16(record + 2);

            // HarfBuzz binary-searches class ranges, so ranges out of order lose glyphs. A range that starts on the
            // glyph the one before it ends on, as some shipping fonts have, is harmless; a deeper overlap leaves the
            // class HarfBuzz finds for the shared glyphs unknown.
            if (!Step() || start > end || start < lastStart)
            {
                return false;
            }

            if (start < lastEnd)
            {
                _unknown = true;
            }

            lastStart = start;
            lastEnd = Math.Max(lastEnd, end);
        }

        return true;
    }

    private bool GlyphArray(int offset, int count)
    {
        if (!Fits(offset, count * 2))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || Read16(offset + (index * 2)) >= _glyphCount)
            {
                return false;
            }
        }

        return true;
    }

    // Charges one unit of work, checking for cancellation now and then; false once the table's budget is spent.
    private bool Step()
    {
        if (--_remainingWork < 0)
        {
            _exhausted = true;
            return false;
        }

        if (_remainingWork % CancellationCheckInterval == 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
        }

        return true;
    }

    private static int ValueSize(int valueFormat) => BitOperations.PopCount((uint)(valueFormat & 0xFF)) * 2;

    private bool NullableAt(int offset, int minimum, int length) => offset == 0 || (offset >= minimum && Fits(offset, length));

    private bool Fits(int offset, int length) => offset >= 0 && length >= 0 && offset <= Data.Length - length;

    private bool TryReadOffset32(int offset, out int value)
    {
        value = 0;
        if (!Fits(offset, 4))
        {
            return false;
        }

        var raw = Read32(offset);
        value = raw <= int.MaxValue ? (int)raw : 0;
        return raw <= int.MaxValue;
    }

    private ushort Read16(int offset) => BinaryPrimitives.ReadUInt16BigEndian(Data.Slice(offset, 2));

    private uint Read32(int offset) => BinaryPrimitives.ReadUInt32BigEndian(Data.Slice(offset, 4));
}
