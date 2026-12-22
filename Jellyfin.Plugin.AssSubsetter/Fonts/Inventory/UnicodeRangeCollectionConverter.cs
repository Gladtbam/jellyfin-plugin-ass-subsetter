using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Reads and writes coverage as the array of ranges that rename manifests have always held.</summary>
internal sealed class UnicodeRangeCollectionConverter : JsonConverter<UnicodeRangeCollection>
{
    /// <inheritdoc/>
    public override UnicodeRangeCollection? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var ranges = JsonSerializer.Deserialize<UnicodeRange[]>(ref reader, options);
        try
        {
            return ranges is null ? null : UnicodeRangeCollection.Create(ranges);
        }
        catch (ArgumentException exception)
        {
            throw new JsonException("The coverage ranges are not sorted and disjoint.", exception);
        }
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, UnicodeRangeCollection value, JsonSerializerOptions options)
        => JsonSerializer.Serialize<IEnumerable<UnicodeRange>>(writer, value, options);
}
