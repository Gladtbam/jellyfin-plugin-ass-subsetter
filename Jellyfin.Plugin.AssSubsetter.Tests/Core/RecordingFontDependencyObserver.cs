using System;
using System.Collections.Generic;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Core;

/// <summary>Records what a conversion reports consuming, optionally failing like a mismatched cache identity.</summary>
internal sealed class RecordingFontDependencyObserver(Action<FontRequest, FontSelection?>? onRequest = null) : IFontDependencyObserver
{
    public List<(string Path, string ContentHash)> Files { get; } = [];

    public List<(FontRequest Request, FontSelection? Selection)> Requests { get; } = [];

    public List<FontFallbackPlan> Fallbacks { get; } = [];

    public void ObserveFile(string path, string contentHash) => Files.Add((path, contentHash));

    public void ObserveRequest(FontRequest request, FontSelection? selection)
    {
        Requests.Add((request, selection));
        onRequest?.Invoke(request, selection);
    }

    public void ObserveFallback(FontFallbackPlan plan) => Fallbacks.Add(plan);
}
