using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Plugin.AssSubsetter.Fonts.Persistence.FontDatabaseRows;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>Maps variation axes and named instances between the domain records and their rows.</summary>
internal static class FontVariationCodec
{
    /// <summary>Encodes instance coordinates; floats round-trip exactly, so a reused record fingerprints as inspected.</summary>
    /// <param name="coordinates">The coordinates in fvar axis order.</param>
    /// <returns>The JSON text.</returns>
    internal static string EncodeCoordinates(IReadOnlyList<FontAxisLocation> coordinates) => JsonSerializer.Serialize(coordinates);

    /// <summary>Loads the axes and named instances of the given Faces from one read snapshot.</summary>
    /// <param name="context">The context whose transaction holds the snapshot.</param>
    /// <param name="faceIds">The Faces to load.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The axes in fvar order and the instances in fvar order, both by Face.</returns>
    internal static async Task<(ILookup<long, FontVariationAxis> Axes, ILookup<long, FontNamedInstance> Instances)> LoadAsync(
        FontDbContext context, IQueryable<long> faceIds, CancellationToken cancellationToken)
    {
        var axes = await context.Set<FontAxisRow>().Where(row => faceIds.Contains(row.FaceId)).OrderBy(row => row.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var instances = await context.Set<FontNamedInstanceRow>().Where(row => faceIds.Contains(row.FaceId))
            .OrderBy(row => row.FaceId).ThenBy(row => row.InstanceIndex)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return (axes.ToLookup(row => row.FaceId, ToAxis), instances.ToLookup(row => row.FaceId, ToInstance));
    }

    private static FontVariationAxis ToAxis(FontAxisRow row)
        => new((uint)row.Tag, (float)row.MinimumValue, (float)row.DefaultValue, (float)row.MaximumValue, (ushort)row.Flags, (ushort)row.NameId);

    private static FontNamedInstance ToInstance(FontNamedInstanceRow row) => new()
    {
        Index = row.InstanceIndex,
        SubfamilyName = row.SubfamilyName,
        FullName = row.FullName,
        PostScriptName = row.PostScriptName,
        Coordinates = JsonSerializer.Deserialize<FontAxisLocation[]>(row.CoordinatesJson) ?? [],
        Weight = row.Weight,
        Width = row.Width,
        IsItalic = row.IsItalic
    };
}
