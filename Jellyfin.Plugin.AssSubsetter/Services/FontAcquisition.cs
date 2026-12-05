using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
/// The selections for every font request of one subtitle, with one read lease per distinct file they use. Leases
/// are taken in path order, the order exclusive maintenance uses, so holding several cannot deadlock against it.
/// </summary>
internal sealed class FontAcquisition : IAsyncDisposable
{
    private readonly Dictionary<string, FontFileLease> _leases;

    internal FontAcquisition(IReadOnlyList<FontSelection?> selections, IEnumerable<FontFileLease> leases, FontFallbackPlan? fallback = null)
    {
        Selections = selections;
        Fallback = fallback ?? FontFallbackPlan.None;
        _leases = new(FontPathComparison.Comparer);
        foreach (var lease in leases)
        {
            _leases.Add(PathKey(lease.Path), lease);
        }
    }

    /// <summary>Gets the selection of each request, in request order; <see langword="null"/> when no Face matched.</summary>
    public IReadOnlyList<FontSelection?> Selections { get; }

    /// <summary>Gets the Faces that draw what no selection covers, chosen from the same snapshot; empty unless requested.</summary>
    public FontFallbackPlan Fallback { get; }

    /// <summary>Normalizes a font path the way leases are keyed.</summary>
    /// <param name="path">A font path.</param>
    /// <returns>The key of its lease.</returns>
    public static string PathKey(string path) => Path.GetFullPath(path);

    /// <summary>
    /// Adapts a lookup that leases one Face per request, as tests and benchmarks supply, by giving each request a
    /// single-Face selection without coverage.
    /// </summary>
    /// <param name="acquireFont">Leases the Face of one request.</param>
    /// <returns>An acquisition delegate.</returns>
    public static Func<IReadOnlyList<FontRequest>, CancellationToken, Task<FontAcquisition>> FromSingleLeases(
        Func<FontDescriptor, IReadOnlyCollection<uint>, CancellationToken, Task<FontFileLease?>> acquireFont)
    {
        ArgumentNullException.ThrowIfNull(acquireFont);
        return async (requests, cancellationToken) =>
        {
            var selections = new FontSelection?[requests.Count];
            var leases = new Dictionary<string, FontFileLease>(FontPathComparison.Comparer);
            try
            {
                for (var index = 0; index < requests.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var request = requests[index];
                    var lease = await acquireFont(request.Descriptor, request.Characters, cancellationToken).ConfigureAwait(false);
                    if (lease is null)
                    {
                        continue;
                    }

                    if (!leases.TryAdd(PathKey(lease.Path), lease))
                    {
                        await lease.DisposeAsync().ConfigureAwait(false);
                    }

                    var face = new RuntimeFontFace(0, lease.Path, lease.FaceIndex, request.Descriptor.FontName, string.Empty, [], 400, 5, 0, false, false, string.Empty, 0, false);
                    selections[index] = new FontSelection([new FontSelectionPart(face, [.. request.Characters.Distinct().Order()])]);
                }

                return new FontAcquisition(selections, leases.Values);
            }
            catch
            {
                foreach (var lease in leases.Values)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }
        };
    }

    /// <summary>Releases the lease of one file once its bytes have been read.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>A task representing release.</returns>
    public ValueTask ReleaseAsync(string path)
        => _leases.Remove(PathKey(path), out var lease) ? lease.DisposeAsync() : ValueTask.CompletedTask;

    /// <summary>Releases every remaining lease.</summary>
    /// <returns>A task representing release.</returns>
    public async ValueTask DisposeAsync()
    {
        foreach (var lease in _leases.Values.ToArray())
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }

        _leases.Clear();
    }
}
