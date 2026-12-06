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
internal sealed class OpenTypeLayoutValidator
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

    private bool ValidateLookupTableCore(bool substitution)
    {
        if (!Fits(0, 10))
        {
            return false;
        }

        var version = Read32(0);
        if (version is not 0x00010000 and not 0x00010001)
        {
            return false;
        }

        var headerSize = version == 0x00010001 ? 14 : 10;
        if (!Fits(0, headerSize))
        {
            return false;
        }

        int scriptList = Read16(4);
        int featureList = Read16(6);
        int lookupList = Read16(8);
        if (!NullableAt(lookupList, headerSize, 2))
        {
            return false;
        }

        _lookupCount = lookupList == 0 ? 0 : Read16(lookupList);
        if (lookupList != 0 && !Fits(lookupList + 2, _lookupCount * 2))
        {
            return false;
        }

        var featureCount = 0;
        if (featureList != 0)
        {
            if (!NullableAt(featureList, headerSize, 2))
            {
                return false;
            }

            featureCount = Read16(featureList);
            if (!ValidateFeatureList(featureList, featureCount))
            {
                return false;
            }
        }

        if (scriptList != 0 && (!NullableAt(scriptList, headerSize, 2) || !ValidateScriptList(scriptList, featureCount)))
        {
            return false;
        }

        if (version == 0x00010001)
        {
            if (!TryReadOffset32(10, out var variations) || (variations != 0 && !ValidateFeatureVariations(variations, featureCount)))
            {
                return false;
            }
        }

        for (var index = 0; index < _lookupCount; index++)
        {
            int relative = Read16(lookupList + 2 + (index * 2));
            if (!Step() || relative < 2 + (_lookupCount * 2) || !ValidateLookup(lookupList + relative, substitution))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateScriptList(int offset, int featureCount)
    {
        int count = Read16(offset);
        var recordsEnd = 2 + (count * 6);
        if (!Fits(offset, recordsEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 2 + (index * 6) + 4);
            if (!Step() || relative < recordsEnd || !ValidateScript(offset + relative, featureCount))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateScript(int script, int featureCount)
    {
        if (!_validated.Add((ValidatedScript, script, 0)))
        {
            return true;
        }

        if (!Fits(script, 4))
        {
            return false;
        }

        int defaultLanguage = Read16(script);
        int languageCount = Read16(script + 2);
        var languageEnd = 4 + (languageCount * 6);
        if (!Fits(script, languageEnd)
            || (defaultLanguage != 0 && (defaultLanguage < languageEnd || !ValidateLanguage(script + defaultLanguage, featureCount))))
        {
            return false;
        }

        for (var language = 0; language < languageCount; language++)
        {
            int languageOffset = Read16(script + 4 + (language * 6) + 4);
            if (!Step() || languageOffset < languageEnd || !ValidateLanguage(script + languageOffset, featureCount))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateLanguage(int offset, int featureCount)
    {
        if (!_validated.Add((ValidatedLanguage, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int requiredFeature = Read16(offset + 2);
        int count = Read16(offset + 4);
        if ((requiredFeature != 0xFFFF && requiredFeature >= featureCount) || !Fits(offset + 6, count * 2))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || Read16(offset + 6 + (index * 2)) >= featureCount)
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateFeatureList(int offset, int count)
    {
        var recordsEnd = 2 + (count * 6);
        if (!Fits(offset, recordsEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            var record = offset + 2 + (index * 6);
            int relative = Read16(record + 4);
            if (!Step() || relative < recordsEnd || !ValidateFeature(offset + relative, Read32(record), offset))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateFeature(int offset, uint tag, int featureListOffset)
    {
        if (!_validated.Add((ValidatedFeature, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 4))
        {
            return false;
        }

        int parameters = Read16(offset);
        int count = Read16(offset + 2);
        if (!Fits(offset + 4, count * 2))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || Read16(offset + 4 + (index * 2)) >= _lookupCount)
            {
                return false;
            }
        }

        return parameters == 0 || ValidateFeatureParameters(offset, parameters, tag, featureListOffset);
    }

    private bool ValidateFeatureParameters(int feature, int relative, uint tag, int featureListOffset)
    {
        var first = (char)(tag >> 24);
        var second = (char)((tag >> 16) & 0xFF);
        if (tag == 0x73697A65)
        {
            // 'size' parameters were historically written relative to the FeatureList; HarfBuzz accepts both.
            return Fits(feature + relative, 10) || Fits(featureListOffset + relative, 10);
        }

        if (first == 's' && second == 's')
        {
            return Fits(feature + relative, 4);
        }

        if (first == 'c' && second == 'v')
        {
            var parameters = feature + relative;
            return Fits(parameters, 14) && Fits(parameters + 14, Read16(parameters + 12) * 3);
        }

        return true;
    }

    private bool ValidateFeatureVariations(int offset, int featureCount)
    {
        if (!Fits(offset, 8) || Read16(offset) != 1)
        {
            return false;
        }

        var count = Read32(offset + 4);
        if (count > int.MaxValue / 8 || !Fits(offset + 8, (int)count * 8))
        {
            return false;
        }

        for (var index = 0; index < (int)count; index++)
        {
            var record = offset + 8 + (index * 8);
            if (!Step()
                || !TryReadOffset32(record, out var conditions)
                || !TryReadOffset32(record + 4, out var substitutions)
                || (conditions != 0 && !ValidateConditionSet(offset + conditions))
                || (substitutions != 0 && !ValidateFeatureSubstitutions(offset + substitutions, featureCount)))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateConditionSet(int offset)
    {
        if (!_validated.Add((ValidatedConditionSet, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        if (!Fits(offset + 2, count * 4))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || !TryReadOffset32(offset + 2 + (index * 4), out var relative) || relative == 0 || !Fits(offset + relative, 2))
            {
                return false;
            }

            var condition = offset + relative;
            if (Read16(condition) != 1)
            {
                // Condition formats 2-5 (OpenType 1.9.1) are not parsed here.
                _unknown = true;
                continue;
            }

            if (!Fits(condition, 8))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateFeatureSubstitutions(int offset, int featureCount)
    {
        if (!_validated.Add((ValidatedFeatureSubstitution, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6) || Read16(offset) != 1)
        {
            return false;
        }

        int count = Read16(offset + 4);
        if (!Fits(offset + 6, count * 6))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            var record = offset + 6 + (index * 6);
            if (!Step()
                || Read16(record) >= featureCount
                || !TryReadOffset32(record + 2, out var alternate)
                || alternate == 0
                || !ValidateFeature(offset + alternate, 0, offset))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateLookup(int offset, bool substitution)
    {
        // A context lookup inside it refers to the lookup list by index, so the list's length is part of the key.
        if (!_validated.Add((ValidatedLookup, offset, (_lookupCount << 1) | (substitution ? 1 : 0))))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int type = Read16(offset);
        int flags = Read16(offset + 2);
        int count = Read16(offset + 4);
        var extensionType = substitution ? 7 : 9;
        var maximumType = substitution ? 8 : 9;
        var useFilteringSet = (flags & 0x0010) != 0;
        var headerSize = 6 + (count * 2) + (useFilteringSet ? 2 : 0);
        if (type == 0 || type > maximumType || (flags & 0x00E0) != 0 || !Fits(offset, headerSize))
        {
            return false;
        }

        if (useFilteringSet && Read16(offset + 6 + (count * 2)) >= _markGlyphSetCount)
        {
            return false;
        }

        int? extendedType = null;
        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 6 + (index * 2));
            if (!Step() || relative < headerSize)
            {
                return false;
            }

            var subtable = offset + relative;
            var subtableType = type;
            if (type == extensionType)
            {
                if (!Fits(subtable, 8) || Read16(subtable) != 1 || !TryReadOffset32(subtable + 4, out var extension) || extension < 8)
                {
                    return false;
                }

                subtableType = Read16(subtable + 2);
                if (subtableType == 0 || subtableType == extensionType || subtableType > maximumType
                    || (extendedType is { } previous && previous != subtableType)
                    || (long)subtable + extension > int.MaxValue)
                {
                    return false;
                }

                extendedType = subtableType;
                subtable += extension;
            }

            if (!ValidateSubtable(subtable, subtableType, substitution))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateSubtable(int offset, int type, bool substitution)
    {
        var key = (ValidatedSubtable, offset, (_lookupCount << 5) | ((substitution ? 16 : 0) + type));
        if (_validated.Contains(key))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        var valid = (substitution, type) switch
        {
            (true, 1) => ValidateSingleSubstitution(offset),
            (true, 2) or (true, 3) => ValidateSequenceSubstitution(offset),
            (true, 4) => ValidateLigatureSubstitution(offset),
            (true, 5) or (false, 7) => ValidateContext(offset),
            (true, 6) or (false, 8) => ValidateChainedContext(offset),
            (true, 8) => ValidateReverseChainedSubstitution(offset),
            (false, 1) => ValidateSinglePositioning(offset),
            (false, 2) => ValidatePairPositioning(offset),
            (false, 3) => ValidateCursivePositioning(offset),
            (false, 4) or (false, 6) => ValidateMarkPositioning(offset, ligatures: false),
            (false, 5) => ValidateMarkPositioning(offset, ligatures: true),
            _ => false
        };
        if (valid)
        {
            _validated.Add(key);
        }

        return valid;
    }

    private bool ValidateSingleSubstitution(int offset)
    {
        if (!Fits(offset, 6))
        {
            return false;
        }

        int format = Read16(offset);
        int coverageOffset = Read16(offset + 2);
        if (format == 1)
        {
            return CoverageAt(offset, coverageOffset, 6) >= 0 && DeltaStaysInFont(offset + coverageOffset, unchecked((short)Read16(offset + 4)));
        }

        if (format != 2)
        {
            return false;
        }

        int count = Read16(offset + 4);
        return Fits(offset + 6, count * 2)
            && CoverageCountIs(CoverageAt(offset, coverageOffset, 6 + (count * 2)), count)
            && GlyphArray(offset + 6, count);
    }

    private bool ValidateSequenceSubstitution(int offset)
    {
        // Multiple (type 2) and alternate (type 3) substitutions share one shape: a coverage and glyph arrays.
        if (!Fits(offset, 6) || Read16(offset) != 1)
        {
            return false;
        }

        int count = Read16(offset + 4);
        var headerSize = 6 + (count * 2);
        if (!Fits(offset, headerSize) || CoverageAt(offset, Read16(offset + 2), headerSize) < 0)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 6 + (index * 2));
            var sequence = offset + relative;
            if (!Step() || relative < headerSize || !Fits(sequence, 2))
            {
                return false;
            }

            if (_validated.Add((ValidatedSequence, sequence, 0)) && !GlyphArray(sequence + 2, Read16(sequence)))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateLigatureSubstitution(int offset)
    {
        if (!Fits(offset, 6) || Read16(offset) != 1)
        {
            return false;
        }

        int count = Read16(offset + 4);
        var headerSize = 6 + (count * 2);
        if (!Fits(offset, headerSize) || CoverageAt(offset, Read16(offset + 2), headerSize) < 0)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 6 + (index * 2));
            var set = offset + relative;
            if (!Step() || relative < headerSize || !Fits(set, 2))
            {
                return false;
            }

            if (!_validated.Add((ValidatedSequence, set, 1)))
            {
                continue;
            }

            int ligatures = Read16(set);
            var setHeader = 2 + (ligatures * 2);
            if (!Fits(set, setHeader))
            {
                return false;
            }

            for (var ligatureIndex = 0; ligatureIndex < ligatures; ligatureIndex++)
            {
                int ligatureOffset = Read16(set + 2 + (ligatureIndex * 2));
                var ligature = set + ligatureOffset;
                if (!Step() || ligatureOffset < setHeader)
                {
                    return false;
                }

                if (!_validated.Add((ValidatedLigature, ligature, 0)))
                {
                    continue;
                }

                if (!Fits(ligature, 4) || Read16(ligature) >= _glyphCount)
                {
                    return false;
                }

                int components = Read16(ligature + 2);
                if (components > 0 && !GlyphArray(ligature + 4, components - 1))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool ValidateReverseChainedSubstitution(int offset)
    {
        if (!Fits(offset, 6) || Read16(offset) != 1)
        {
            return false;
        }

        var cursor = offset + 4;
        if (!CoverageArray(offset, ref cursor) || !CoverageArray(offset, ref cursor) || !Fits(cursor, 2))
        {
            return false;
        }

        int count = Read16(cursor);
        var headerSize = cursor + 2 + (count * 2) - offset;
        return GlyphArray(cursor + 2, count) && CoverageAt(offset, Read16(offset + 2), headerSize) >= 0;
    }

    private bool ValidateContext(int offset)
    {
        int format = Read16(offset);
        switch (format)
        {
            case 1:
            case 2:
            {
                var headerSize = format == 1 ? 6 : 8;
                if (!Fits(offset, headerSize))
                {
                    return false;
                }

                int count = Read16(offset + headerSize - 2);
                var arrayEnd = headerSize + (count * 2);
                if (!Fits(offset, arrayEnd) || CoverageAt(offset, Read16(offset + 2), arrayEnd) < 0
                    || (format == 2 && !NullableClassDef(offset, Read16(offset + 4), arrayEnd)))
                {
                    return false;
                }

                for (var index = 0; index < count; index++)
                {
                    int relative = Read16(offset + headerSize + (index * 2));
                    if (!Step() || (relative != 0 && (relative < arrayEnd || !ValidateRuleSet(offset + relative, chained: false, classes: format == 2))))
                    {
                        return false;
                    }
                }

                return true;
            }

            case 3:
            {
                if (!Fits(offset, 6))
                {
                    return false;
                }

                int glyphCount = Read16(offset + 2);
                int lookupCount = Read16(offset + 4);
                var arrayEnd = 6 + (glyphCount * 2);
                if (glyphCount == 0 || !Fits(offset, arrayEnd + (lookupCount * 4)))
                {
                    return false;
                }

                for (var index = 0; index < glyphCount; index++)
                {
                    if (!Step() || CoverageAt(offset, Read16(offset + 6 + (index * 2)), arrayEnd) < 0)
                    {
                        return false;
                    }
                }

                return LookupRecords(offset + arrayEnd, lookupCount, glyphCount);
            }

            default:
                return false;
        }
    }

    private bool ValidateChainedContext(int offset)
    {
        int format = Read16(offset);
        switch (format)
        {
            case 1:
            case 2:
            {
                var headerSize = format == 1 ? 6 : 12;
                if (!Fits(offset, headerSize))
                {
                    return false;
                }

                int count = Read16(offset + headerSize - 2);
                var arrayEnd = headerSize + (count * 2);
                if (!Fits(offset, arrayEnd) || CoverageAt(offset, Read16(offset + 2), arrayEnd) < 0)
                {
                    return false;
                }

                if (format == 2
                    && (!NullableClassDef(offset, Read16(offset + 4), arrayEnd)
                        || !NullableClassDef(offset, Read16(offset + 6), arrayEnd)
                        || !NullableClassDef(offset, Read16(offset + 8), arrayEnd)))
                {
                    return false;
                }

                for (var index = 0; index < count; index++)
                {
                    int relative = Read16(offset + headerSize + (index * 2));
                    if (!Step() || (relative != 0 && (relative < arrayEnd || !ValidateRuleSet(offset + relative, chained: true, classes: format == 2))))
                    {
                        return false;
                    }
                }

                return true;
            }

            case 3:
            {
                var cursor = offset + 2;
                if (!CoverageArray(offset, ref cursor) || !Fits(cursor, 2))
                {
                    return false;
                }

                int inputCount = Read16(cursor);
                if (inputCount == 0 || !CoverageArray(offset, ref cursor) || !CoverageArray(offset, ref cursor) || !Fits(cursor, 2))
                {
                    return false;
                }

                int lookupCount = Read16(cursor);
                return LookupRecords(cursor + 2, lookupCount, inputCount);
            }

            default:
                return false;
        }
    }

    private bool ValidateRuleSet(int offset, bool chained, bool classes)
    {
        if (!_validated.Add((ValidatedRuleSet, offset, RuleKey(chained, classes))))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        var arrayEnd = 2 + (count * 2);
        if (!Fits(offset, arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 2 + (index * 2));
            if (!Step() || relative < arrayEnd || !ValidateRule(offset + relative, chained, classes))
            {
                return false;
            }
        }

        return true;
    }

    // A rule's lookup records index the lookup list, so its length is part of the key.
    private int RuleKey(bool chained, bool classes) => (_lookupCount << 2) | (chained ? 2 : 0) | (classes ? 1 : 0);

    private bool ValidateRule(int offset, bool chained, bool classes)
    {
        if (!_validated.Add((ValidatedRule, offset, RuleKey(chained, classes))))
        {
            return true;
        }

        var cursor = offset;
        if (chained && !RuleSequence(ref cursor, classes, headless: false))
        {
            return false;
        }

        if (!Fits(cursor, 2))
        {
            return false;
        }

        int inputCount = Read16(cursor);
        if (inputCount == 0)
        {
            return false;
        }

        if (!chained)
        {
            if (!Fits(cursor, 4))
            {
                return false;
            }

            int contextLookups = Read16(cursor + 2);
            var inputStart = cursor + 4;
            return (classes || GlyphArray(inputStart, inputCount - 1))
                && Fits(inputStart, (inputCount - 1) * 2)
                && LookupRecords(inputStart + ((inputCount - 1) * 2), contextLookups, inputCount);
        }

        if (!RuleSequence(ref cursor, classes, headless: true) || !RuleSequence(ref cursor, classes, headless: false) || !Fits(cursor, 2))
        {
            return false;
        }

        return LookupRecords(cursor + 2, Read16(cursor), inputCount);
    }

    private bool RuleSequence(ref int cursor, bool classes, bool headless)
    {
        if (!Fits(cursor, 2))
        {
            return false;
        }

        int count = Read16(cursor);
        var length = headless ? Math.Max(0, count - 1) : count;
        if (!Fits(cursor + 2, length * 2) || (!classes && !GlyphArray(cursor + 2, length)))
        {
            return false;
        }

        cursor += 2 + (length * 2);
        return true;
    }

    private bool LookupRecords(int offset, int count, int inputCount)
    {
        if (!Fits(offset, count * 4))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || Read16(offset + (index * 4)) >= inputCount || Read16(offset + (index * 4) + 2) >= _lookupCount)
            {
                return false;
            }
        }

        return true;
    }

    private bool CoverageArray(int subtable, ref int cursor)
    {
        if (!Fits(cursor, 2))
        {
            return false;
        }

        int count = Read16(cursor);
        if (!Fits(cursor + 2, count * 2))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(cursor + 2 + (index * 2));
            if (!Step() || relative == 0 || Coverage(subtable + relative) < 0)
            {
                return false;
            }
        }

        cursor += 2 + (count * 2);
        return true;
    }

    private bool ValidateSinglePositioning(int offset)
    {
        if (!Fits(offset, 6))
        {
            return false;
        }

        int format = Read16(offset);
        int valueFormat = Read16(offset + 4);
        if ((valueFormat & 0xFF00) != 0)
        {
            return false;
        }

        var valueSize = ValueSize(valueFormat);
        if (format == 1)
        {
            return Fits(offset + 6, valueSize)
                && CoverageAt(offset, Read16(offset + 2), 6 + valueSize) >= 0
                && ValueRecord(offset, offset + 6, valueFormat);
        }

        if (format != 2 || !Fits(offset, 8))
        {
            return false;
        }

        int count = Read16(offset + 6);
        if (!Fits(offset + 8, count * valueSize) || !CoverageCountIs(CoverageAt(offset, Read16(offset + 2), 8 + (count * valueSize)), count))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || !ValueRecord(offset, offset + 8 + (index * valueSize), valueFormat))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidatePairPositioning(int offset)
    {
        if (!Fits(offset, 10))
        {
            return false;
        }

        int format = Read16(offset);
        int firstFormat = Read16(offset + 4);
        int secondFormat = Read16(offset + 6);
        if (((firstFormat | secondFormat) & 0xFF00) != 0)
        {
            return false;
        }

        var firstSize = ValueSize(firstFormat);
        var recordSize = firstSize + ValueSize(secondFormat);
        if (format == 1)
        {
            int count = Read16(offset + 8);
            var headerSize = 10 + (count * 2);
            if (!Fits(offset, headerSize) || CoverageAt(offset, Read16(offset + 2), headerSize) < 0)
            {
                return false;
            }

            for (var index = 0; index < count; index++)
            {
                int relative = Read16(offset + 10 + (index * 2));
                if (!Step() || relative < headerSize || !ValidatePairSet(offset + relative, firstFormat, secondFormat, firstSize, recordSize))
                {
                    return false;
                }
            }

            return true;
        }

        if (format != 2 || !Fits(offset, 16))
        {
            return false;
        }

        int firstClasses = Read16(offset + 12);
        int secondClasses = Read16(offset + 14);
        var matrixSize = (long)firstClasses * secondClasses * recordSize;
        if (matrixSize > int.MaxValue || !Fits(offset + 16, (int)matrixSize))
        {
            return false;
        }

        var headerEnd = 16 + (int)matrixSize;
        if (CoverageAt(offset, Read16(offset + 2), 16) < 0
            || !NullableClassDef(offset, Read16(offset + 8), 16)
            || !NullableClassDef(offset, Read16(offset + 10), 16))
        {
            return false;
        }

        if (((firstFormat | secondFormat) & 0xF0) == 0 || headerEnd == 16)
        {
            return true;
        }

        for (var record = offset + 16; record < offset + headerEnd; record += recordSize)
        {
            if (!Step() || !ValueRecord(offset, record, firstFormat) || !ValueRecord(offset, record + firstSize, secondFormat))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidatePairSet(int offset, int firstFormat, int secondFormat, int firstSize, int recordSize)
    {
        if (!_validated.Add((ValidatedPairSet, offset, (firstFormat << 8) | secondFormat)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        var stride = 2 + recordSize;
        if (!Fits(offset + 2, count * stride))
        {
            return false;
        }

        var previous = -1;
        var devices = ((firstFormat | secondFormat) & 0xF0) != 0;
        for (var index = 0; index < count; index++)
        {
            var record = offset + 2 + (index * stride);
            int glyph = Read16(record);

            // HarfBuzz binary-searches the second glyph, so an unsorted PairSet silently loses kerning pairs.
            if (!Step() || glyph < previous || glyph >= _glyphCount)
            {
                return false;
            }

            previous = glyph;

            // HarfBuzz resolves PairSet device offsets from the PairSet itself.
            if (devices && (!ValueRecord(offset, record + 2, firstFormat) || !ValueRecord(offset, record + 2 + firstSize, secondFormat)))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateCursivePositioning(int offset)
    {
        if (!Fits(offset, 6) || Read16(offset) != 1)
        {
            return false;
        }

        int count = Read16(offset + 4);
        var headerSize = 6 + (count * 4);
        if (!Fits(offset, headerSize) || CoverageAt(offset, Read16(offset + 2), headerSize) < 0)
        {
            return false;
        }

        for (var index = 0; index < count * 2; index++)
        {
            int relative = Read16(offset + 6 + (index * 2));
            if (!Step() || (relative != 0 && (relative < headerSize || !Anchor(offset + relative))))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateMarkPositioning(int offset, bool ligatures)
    {
        if (!Fits(offset, 12) || Read16(offset) != 1)
        {
            return false;
        }

        int classCount = Read16(offset + 6);
        int markArray = Read16(offset + 8);
        int targetArray = Read16(offset + 10);
        if (CoverageAt(offset, Read16(offset + 2), 12) < 0
            || CoverageAt(offset, Read16(offset + 4), 12) < 0
            || markArray < 12 || targetArray < 12
            || !ValidateMarkArray(offset + markArray, classCount))
        {
            return false;
        }

        if (!ligatures)
        {
            return ValidateAnchorMatrix(offset + targetArray, classCount);
        }

        var ligatureArray = offset + targetArray;
        if (!Fits(ligatureArray, 2))
        {
            return false;
        }

        int count = Read16(ligatureArray);
        var arrayEnd = 2 + (count * 2);
        if (!Fits(ligatureArray, arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(ligatureArray + 2 + (index * 2));
            if (!Step() || relative < arrayEnd || !ValidateAnchorMatrix(ligatureArray + relative, classCount))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateMarkArray(int offset, int classCount)
    {
        if (!_validated.Add((ValidatedMarkArray, offset, classCount)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        var arrayEnd = 2 + (count * 4);
        if (!Fits(offset, arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            var record = offset + 2 + (index * 4);
            int anchor = Read16(record + 2);
            if (!Step() || Read16(record) >= classCount || anchor < arrayEnd || !Anchor(offset + anchor))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateAnchorMatrix(int offset, int columns)
    {
        if (!_validated.Add((ValidatedAnchorMatrix, offset, columns)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        var cells = (long)Read16(offset) * columns;
        var arrayEnd = 2 + (cells * 2);
        if (arrayEnd > int.MaxValue || !Fits(offset, (int)arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < cells; index++)
        {
            int relative = Read16(offset + 2 + (index * 2));
            if (!Step() || (relative != 0 && (relative < arrayEnd || !Anchor(offset + relative))))
            {
                return false;
            }
        }

        return true;
    }

    private bool Anchor(int offset)
    {
        if (!_validated.Add((ValidatedAnchor, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        return Read16(offset) switch
        {
            1 => true,
            2 => Fits(offset, 8),
            3 => Fits(offset, 10) && NullableDevice(offset, Read16(offset + 6)) && NullableDevice(offset, Read16(offset + 8)),
            _ => false
        };
    }

    private bool ValueRecord(int parent, int record, int valueFormat)
    {
        if ((valueFormat & 0xF0) == 0)
        {
            return true;
        }

        var field = BitOperations.PopCount((uint)(valueFormat & 0x0F));
        for (var bit = 4; bit < 8; bit++)
        {
            if ((valueFormat & (1 << bit)) == 0)
            {
                continue;
            }

            if (!NullableDevice(parent, Read16(record + (field * 2))))
            {
                return false;
            }

            field++;
        }

        return true;
    }

    private bool NullableDevice(int parent, int relative)
    {
        if (relative == 0)
        {
            return true;
        }

        var offset = parent + relative;
        if (!_validated.Add((ValidatedDevice, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int first = Read16(offset);
        int second = Read16(offset + 2);
        int format = Read16(offset + 4);
        if (format is >= 1 and <= 3)
        {
            // Same size rule as HarfBuzz's HintingDevice: an inverted range has no delta words.
            return first > second || Fits(offset, 2 * (4 + ((second - first) >> (4 - format))));
        }

        if (format == 0x8000 && _variationItemCounts is { } items && !(first == 0xFFFF && second == 0xFFFF))
        {
            return first < items.Count && second < items[first];
        }

        // Unknown device formats are ignored by HarfBuzz and carry no adjustment.
        return true;
    }

    private bool ValidateGlyphDefinitionTable(out OpenTypeGlyphDefinitionSummary summary)
    {
        summary = OpenTypeGlyphDefinitionSummary.Absent;
        if (!Fits(0, 12) || Read16(0) != 1)
        {
            return false;
        }

        int minor = Read16(2);
        var headerSize = minor >= 3 ? 18 : minor == 2 ? 14 : 12;
        if (!Fits(0, headerSize))
        {
            return false;
        }

        // Read the variation store first: caret and device tables may point into it.
        IReadOnlyList<int>? itemCounts = null;
        if (minor >= 3)
        {
            if (!TryReadOffset32(14, out var store))
            {
                return false;
            }

            if (store != 0)
            {
                itemCounts = store < headerSize ? null : ValidateItemVariationStore(store);
                if (itemCounts is null)
                {
                    return false;
                }
            }
        }

        _variationItemCounts = itemCounts;
        int glyphClasses = Read16(4);
        int attachments = Read16(6);
        int carets = Read16(8);
        int markClasses = Read16(10);
        if (!NullableClassDef(0, glyphClasses, headerSize) || !NullableClassDef(0, markClasses, headerSize))
        {
            return false;
        }

        if (attachments != 0 && (attachments < headerSize || !ValidateAttachList(attachments)))
        {
            return false;
        }

        if (carets != 0 && (carets < headerSize || !ValidateCaretList(carets)))
        {
            return false;
        }

        var markSets = 0;
        if (minor >= 2 && Read16(12) != 0)
        {
            int sets = Read16(12);
            if (sets < headerSize || !Fits(sets, 4) || Read16(sets) != 1)
            {
                return false;
            }

            markSets = Read16(sets + 2);
            if (!Fits(sets + 4, markSets * 4))
            {
                return false;
            }

            for (var index = 0; index < markSets; index++)
            {
                if (!Step() || !TryReadOffset32(sets + 4 + (index * 4), out var coverage) || coverage == 0 || Coverage(sets + coverage) < 0)
                {
                    return false;
                }
            }
        }

        summary = new OpenTypeGlyphDefinitionSummary(true, glyphClasses != 0, markSets, itemCounts);
        return true;
    }

    private bool ValidateAttachList(int offset)
    {
        if (!Fits(offset, 4))
        {
            return false;
        }

        int count = Read16(offset + 2);
        var arrayEnd = 4 + (count * 2);
        if (!Fits(offset, arrayEnd) || CoverageAt(offset, Read16(offset), arrayEnd) < 0)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 4 + (index * 2));
            var points = offset + relative;
            if (!Step() || relative < arrayEnd || !Fits(points, 2) || !Fits(points + 2, Read16(points) * 2))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateCaretList(int offset)
    {
        if (!Fits(offset, 4))
        {
            return false;
        }

        int count = Read16(offset + 2);
        var arrayEnd = 4 + (count * 2);
        if (!Fits(offset, arrayEnd) || CoverageAt(offset, Read16(offset), arrayEnd) < 0)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 4 + (index * 2));
            var glyph = offset + relative;
            if (!Step() || relative < arrayEnd || !Fits(glyph, 2))
            {
                return false;
            }

            if (!_validated.Add((ValidatedLigatureGlyph, glyph, 0)))
            {
                continue;
            }

            int carets = Read16(glyph);
            var caretEnd = 2 + (carets * 2);
            if (!Fits(glyph, caretEnd))
            {
                return false;
            }

            for (var caretIndex = 0; caretIndex < carets; caretIndex++)
            {
                int caretOffset = Read16(glyph + 2 + (caretIndex * 2));
                var caret = glyph + caretOffset;
                if (!Step() || caretOffset < caretEnd || !Fits(caret, 4))
                {
                    return false;
                }

                var valid = Read16(caret) switch
                {
                    1 or 2 => true,
                    3 => Fits(caret, 6) && NullableDevice(caret, Read16(caret + 4)),
                    _ => false
                };
                if (!valid)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private List<int>? ValidateItemVariationStore(int offset)
    {
        if (!Fits(offset, 8) || Read16(offset) != 1 || !TryReadOffset32(offset + 2, out var regionList) || regionList == 0)
        {
            return null;
        }

        int dataCount = Read16(offset + 6);
        var regions = offset + regionList;
        if (!Fits(offset + 8, dataCount * 4) || !Fits(regions, 4))
        {
            return null;
        }

        var regionCount = Read16(regions + 2);
        if (!Fits(regions + 4, Read16(regions) * regionCount * 6))
        {
            return null;
        }

        var itemCounts = new List<int>(dataCount);
        for (var index = 0; index < dataCount; index++)
        {
            if (!Step() || !TryReadOffset32(offset + 8 + (index * 4), out var relative))
            {
                return null;
            }

            if (relative == 0)
            {
                itemCounts.Add(0);
                continue;
            }

            var data = offset + relative;
            if (_variationDataItems.TryGetValue(data, out var validated))
            {
                itemCounts.Add(validated);
                continue;
            }

            if (!Fits(data, 6))
            {
                return null;
            }

            int itemCount = Read16(data);
            int wordField = Read16(data + 2);
            int regionIndexCount = Read16(data + 4);
            var wordCount = wordField & 0x7FFF;
            var longWords = (wordField & 0x8000) != 0;
            if (wordCount > regionIndexCount || !Fits(data + 6, regionIndexCount * 2))
            {
                return null;
            }

            for (var region = 0; region < regionIndexCount; region++)
            {
                if (!Step() || Read16(data + 6 + (region * 2)) >= regionCount)
                {
                    return null;
                }
            }

            var rowSize = longWords
                ? (wordCount * 4) + ((regionIndexCount - wordCount) * 2)
                : (wordCount * 2) + (regionIndexCount - wordCount);
            var deltas = (long)itemCount * rowSize;
            if (deltas > int.MaxValue || !Fits(data + 6 + (regionIndexCount * 2), (int)deltas))
            {
                return null;
            }

            _variationDataItems[data] = itemCount;
            itemCounts.Add(itemCount);
        }

        return itemCounts;
    }

    private bool ValidateBaselineTable()
    {
        if (!Fits(0, 8) || Read16(0) != 1)
        {
            return false;
        }

        var headerSize = Read16(2) >= 1 ? 12 : 8;
        if (!Fits(0, headerSize))
        {
            return false;
        }

        if (headerSize == 12)
        {
            if (!TryReadOffset32(8, out var store))
            {
                return false;
            }

            if (store != 0)
            {
                _variationItemCounts = ValidateItemVariationStore(store);
                if (_variationItemCounts is null)
                {
                    return false;
                }
            }
        }

        for (var axisField = 4; axisField <= 6; axisField += 2)
        {
            int axis = Read16(axisField);
            if (axis != 0 && (axis < headerSize || !ValidateBaselineAxis(axis)))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateBaselineAxis(int offset)
    {
        if (!Fits(offset, 4))
        {
            return false;
        }

        int tags = Read16(offset);
        int scripts = Read16(offset + 2);
        if (tags != 0 && (tags < 4 || !Fits(offset + tags, 2) || !Fits(offset + tags + 2, Read16(offset + tags) * 4)))
        {
            return false;
        }

        if (scripts == 0)
        {
            return true;
        }

        var list = offset + scripts;
        if (scripts < 4 || !Fits(list, 2))
        {
            return false;
        }

        int count = Read16(list);
        var arrayEnd = 2 + (count * 6);
        if (!Fits(list, arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(list + 2 + (index * 6) + 4);
            if (!Step() || relative < arrayEnd || !ValidateBaselineScript(list + relative))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateBaselineScript(int offset)
    {
        if (!_validated.Add((ValidatedBaseScript, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int values = Read16(offset);
        int defaultMinMax = Read16(offset + 2);
        int count = Read16(offset + 4);
        var arrayEnd = 6 + (count * 6);
        if (!Fits(offset, arrayEnd)
            || (defaultMinMax != 0 && (defaultMinMax < arrayEnd || !ValidateMinMax(offset + defaultMinMax))))
        {
            return false;
        }

        if (values != 0)
        {
            var valuesOffset = offset + values;
            if (values < arrayEnd || !Fits(valuesOffset, 4))
            {
                return false;
            }

            int coordinates = Read16(valuesOffset + 2);
            var coordinatesEnd = 4 + (coordinates * 2);
            if (!Fits(valuesOffset, coordinatesEnd))
            {
                return false;
            }

            for (var index = 0; index < coordinates; index++)
            {
                int relative = Read16(valuesOffset + 4 + (index * 2));
                if (!Step() || relative < coordinatesEnd || !BaseCoordinate(valuesOffset + relative))
                {
                    return false;
                }
            }
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 6 + (index * 6) + 4);
            if (!Step() || relative < arrayEnd || !ValidateMinMax(offset + relative))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateMinMax(int offset)
    {
        if (!_validated.Add((ValidatedMinMax, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int count = Read16(offset + 4);
        var arrayEnd = 6 + (count * 8);
        if (!Fits(offset, arrayEnd) || !NullableBaseCoordinate(offset, Read16(offset), arrayEnd) || !NullableBaseCoordinate(offset, Read16(offset + 2), arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            var record = offset + 6 + (index * 8);
            if (!Step() || !NullableBaseCoordinate(offset, Read16(record + 4), arrayEnd) || !NullableBaseCoordinate(offset, Read16(record + 6), arrayEnd))
            {
                return false;
            }
        }

        return true;
    }

    private bool NullableBaseCoordinate(int parent, int relative, int minimum)
        => relative == 0 || (relative >= minimum && BaseCoordinate(parent + relative));

    private bool BaseCoordinate(int offset)
    {
        if (!Fits(offset, 4))
        {
            return false;
        }

        return Read16(offset) switch
        {
            1 => true,
            2 => Fits(offset, 8) && Read16(offset + 4) < _glyphCount,
            3 => Fits(offset, 6) && NullableDevice(offset, Read16(offset + 4)),
            _ => false
        };
    }

    private bool ValidateJustificationTable(int substitutionLookups, int positioningLookups)
    {
        if (!Fits(0, 6) || Read16(0) != 1)
        {
            return false;
        }

        int count = Read16(4);
        var recordsEnd = 6 + (count * 6);
        if (!Fits(0, recordsEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(6 + (index * 6) + 4);
            if (!Step() || relative < recordsEnd || !ValidateJustificationScript(relative, substitutionLookups, positioningLookups))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateJustificationScript(int offset, int substitutionLookups, int positioningLookups)
    {
        if (!_validated.Add((ValidatedJustificationScript, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 6))
        {
            return false;
        }

        int extenders = Read16(offset);
        int defaultLanguage = Read16(offset + 2);
        int count = Read16(offset + 4);
        var recordsEnd = 6 + (count * 6);
        if (!Fits(offset, recordsEnd))
        {
            return false;
        }

        if (extenders != 0 && (extenders < recordsEnd || !Fits(offset + extenders, 2) || !GlyphArray(offset + extenders + 2, Read16(offset + extenders))))
        {
            return false;
        }

        if (defaultLanguage != 0 && (defaultLanguage < recordsEnd || !ValidateJustificationLanguage(offset + defaultLanguage, substitutionLookups, positioningLookups)))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 6 + (index * 6) + 4);
            if (!Step() || relative < recordsEnd || !ValidateJustificationLanguage(offset + relative, substitutionLookups, positioningLookups))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateJustificationLanguage(int offset, int substitutionLookups, int positioningLookups)
    {
        if (!_validated.Add((ValidatedJustificationLanguage, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        var arrayEnd = 2 + (count * 2);
        if (!Fits(offset, arrayEnd))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 2 + (index * 2));
            var priority = offset + relative;
            if (!Step() || relative < arrayEnd || !Fits(priority, 20))
            {
                return false;
            }

            if (!_validated.Add((ValidatedJustificationPriority, priority, 0)))
            {
                continue;
            }

            // Ten offsets: GSUB, GPOS and JstfMax for shrinkage, then the same for extension.
            for (var field = 0; field < 10; field++)
            {
                int target = Read16(priority + (field * 2));
                if (target == 0)
                {
                    continue;
                }

                if (target < 20)
                {
                    return false;
                }

                var valid = field switch
                {
                    0 or 1 or 5 or 6 => ValidateModificationList(priority + target, substitutionLookups),
                    2 or 3 or 7 or 8 => ValidateModificationList(priority + target, positioningLookups),
                    _ => ValidateJustificationMaximum(priority + target)
                };
                if (!valid)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool ValidateModificationList(int offset, int lookupCount)
    {
        if (!_validated.Add((ValidatedModificationList, offset, lookupCount)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        if (!Fits(offset + 2, count * 2))
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!Step() || Read16(offset + 2 + (index * 2)) >= lookupCount)
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateJustificationMaximum(int offset)
    {
        if (!_validated.Add((ValidatedJustificationMaximum, offset, 0)))
        {
            return true;
        }

        if (!Fits(offset, 2))
        {
            return false;
        }

        int count = Read16(offset);
        var arrayEnd = 2 + (count * 2);
        if (!Fits(offset, arrayEnd))
        {
            return false;
        }

        // JstfMax lookups are GPOS lookups; any context lookups among them index this list.
        _lookupCount = count;
        for (var index = 0; index < count; index++)
        {
            int relative = Read16(offset + 2 + (index * 2));
            if (!Step() || relative < arrayEnd || !ValidateLookup(offset + relative, substitution: false))
            {
                return false;
            }
        }

        return true;
    }

    private bool ValidateKerningTable()
    {
        if (!Fits(0, 4))
        {
            return false;
        }

        if (Read16(0) == 0)
        {
            int count = Read16(2);
            var cursor = 4;
            for (var index = 0; index < count; index++)
            {
                if (!Step() || !Fits(cursor, 6))
                {
                    return false;
                }

                int length = Read16(cursor + 2);
                var format = Read16(cursor + 4) >> 8;

                // OpenType 'kern' subtable lengths are 16-bit; like HarfBuzz, trust the length of every subtable
                // except the last, whose real size can exceed 64 KiB.
                var last = index == count - 1;
                var end = last ? Data.Length : cursor + length;
                if ((!last && (length < 6 || !Fits(cursor, length))) || !ValidateKerningSubtable(cursor, 6, end, format))
                {
                    return false;
                }

                cursor = end;
            }

            return true;
        }

        if (Read32(0) != 0x00010000)
        {
            _unknown = true;
            return true;
        }

        if (!Fits(0, 8))
        {
            return false;
        }

        var tables = Read32(4);
        var position = 8;
        for (uint index = 0; index < tables; index++)
        {
            if (!Step() || !Fits(position, 8) || !TryReadOffset32(position, out var length) || length < 8 || !Fits(position, length))
            {
                return false;
            }

            if (!ValidateKerningSubtable(position, 8, position + length, Read16(position + 4) & 0xFF))
            {
                return false;
            }

            position += length;
        }

        return true;
    }

    private bool ValidateKerningSubtable(int subtable, int headerSize, int end, int format)
    {
        var body = subtable + headerSize;
        switch (format)
        {
            case 0:
            {
                if (body + 8 > end || !Fits(body, 8))
                {
                    return false;
                }

                int pairs = Read16(body);
                if ((long)body + 8 + (pairs * 6L) > end)
                {
                    return false;
                }

                var previous = -1L;
                for (var index = 0; index < pairs; index++)
                {
                    var record = body + 8 + (index * 6);
                    var key = ((long)Read16(record) << 16) | Read16(record + 2);

                    // HarfBuzz binary-searches the pairs, so unsorted pairs silently lose kerning; a repeated pair
                    // (seen in shipping fonts) does not.
                    if (!Step() || key < previous)
                    {
                        return false;
                    }

                    previous = key;
                }

                return true;
            }

            case 2:
            {
                if (body + 8 > end || !Fits(body, 8))
                {
                    return false;
                }

                int left = Read16(body + 2);
                int right = Read16(body + 4);
                int array = Read16(body + 6);
                var maximumLeft = KerningClassMaximum(subtable, left, end);
                var maximumRight = KerningClassMaximum(subtable, right, end);
                return maximumLeft >= 0 && maximumRight >= 0 && array >= headerSize + 8
                    && (maximumLeft + maximumRight == 0 || (long)subtable + maximumLeft + maximumRight + 2 <= end);
            }

            default:
                // Apple state-machine (1) and index-array (3) kerning are not parsed here.
                _unknown = true;
                return true;
        }
    }

    private int KerningClassMaximum(int subtable, int relative, int end)
    {
        var table = subtable + relative;
        if (relative == 0 || table + 4 > end || !Fits(table, 4))
        {
            return -1;
        }

        int count = Read16(table + 2);
        if ((long)table + 4 + (count * 2L) > end)
        {
            return -1;
        }

        var maximum = 0;
        for (var index = 0; index < count; index++)
        {
            if (!Step())
            {
                return -1;
            }

            maximum = Math.Max(maximum, Read16(table + 4 + (index * 2)));
        }

        return maximum;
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
