using System;
using System.Collections.Concurrent;
using System.Runtime.Intrinsics;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Keeps each distinct page once for the <see cref="UnicodeRangeCollection"/>s created with it, on any thread.</summary>
/// <remarks>It is needed only while sets are created; they keep the pages they use.</remarks>
internal sealed class CoveragePages
{
    private readonly ConcurrentDictionary<Vector256<ulong>, ulong[]> _pages = new();

    /// <summary>Finds or keeps a page.</summary>
    /// <param name="page">The bits of its 256 characters, which are copied.</param>
    /// <returns>The one array with these bits, which is not to be changed.</returns>
    internal ulong[] Share(ReadOnlySpan<ulong> page)
    {
        var key = Vector256.Create(page);
        return _pages.TryGetValue(key, out var shared) ? shared : _pages.GetOrAdd(key, page.ToArray());
    }
}
