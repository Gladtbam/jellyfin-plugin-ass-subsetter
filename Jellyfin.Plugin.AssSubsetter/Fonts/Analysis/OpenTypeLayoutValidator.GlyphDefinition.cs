using System.Collections.Generic;
using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks GDEF.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
