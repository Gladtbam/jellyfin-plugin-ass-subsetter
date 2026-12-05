using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>Receives the font bytes and selections a conversion consumed, to check them against its cache identity.</summary>
internal interface IFontDependencyObserver
{
    /// <summary>Records the bytes read from one leased font file.</summary>
    /// <param name="path">The leased path.</param>
    /// <param name="bytes">The bytes read.</param>
    void ObserveFile(string path, byte[] bytes);

    /// <summary>Records the selection one request was drawn from, after the files of all its Faces were observed.</summary>
    /// <param name="request">The request.</param>
    /// <param name="selection">The selection, or <see langword="null"/> when no Face matched.</param>
    void ObserveRequest(FontRequest request, FontSelection? selection);

    /// <summary>Records the fallback Faces a SUP draws with, after the files of all of them were observed.</summary>
    /// <param name="plan">The plan, empty when no fallback is needed.</param>
    void ObserveFallback(FontFallbackPlan plan);
}
