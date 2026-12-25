using System;
using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks the contextual lookups that GSUB and GPOS share.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
