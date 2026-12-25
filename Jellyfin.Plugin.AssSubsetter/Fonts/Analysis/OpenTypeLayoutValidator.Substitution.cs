using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks GSUB subtables.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
