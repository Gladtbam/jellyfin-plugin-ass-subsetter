using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks GPOS subtables.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
