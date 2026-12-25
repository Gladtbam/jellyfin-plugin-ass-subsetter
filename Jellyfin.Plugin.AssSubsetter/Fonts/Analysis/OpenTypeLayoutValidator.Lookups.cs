using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks the script, feature and lookup lists that GSUB and GPOS share.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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

        if (version == 0x00010001
            && (!TryReadOffset32(10, out var variations) || (variations != 0 && !ValidateFeatureVariations(variations, featureCount))))
        {
            return false;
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
}
