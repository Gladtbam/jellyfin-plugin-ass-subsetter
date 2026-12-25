using System.Numerics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <content>Checks BASE.</content>
internal sealed partial class OpenTypeLayoutValidator
{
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
}
