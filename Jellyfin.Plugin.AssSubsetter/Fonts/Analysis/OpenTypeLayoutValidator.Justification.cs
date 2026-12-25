using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks JSTF.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
