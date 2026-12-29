using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Core;
using Jellyfin.Plugin.AssSubsetter.Models;

namespace Jellyfin.Plugin.AssSubsetter.Services;

/// <summary>
///     Everything that differs between the subtitle cache outputs: how a cached file is named, when it counts as ready,
///     and how it is generated. The cache service itself treats every format alike.
/// </summary>
internal abstract class SubtitleCacheFormat
{
    private const long UnknownSourceBytes = 2 * 1024 * 1024;

    private SubtitleCacheFormat(SubtitleProcessingMode mode, string extension, string contentType)
    {
        Mode = mode;
        Extension = extension;
        ContentType = contentType;
    }

    /// <summary>Gets the processing mode this format serves.</summary>
    public SubtitleProcessingMode Mode { get; }

    /// <summary>Gets the cached file extension, including the dot.</summary>
    public string Extension { get; }

    /// <summary>Gets the content type the cached file is served with.</summary>
    public string ContentType { get; }

    /// <summary>Gets the name of a generator this format needs but was not given, or <see langword="null" /> when it can generate.</summary>
    public abstract string? MissingGenerator { get; }

    /// <summary>
    ///     Gets a value indicating whether a request cancelled while waiting to generate receives the configured fallback
    ///     instead of a cancellation.
    /// </summary>
    public virtual bool FallsBackWhenCancelled => false;

    /// <summary>
    ///     Gets a value indicating whether the output draws characters no requested font covers with fallback fonts
    ///     from the library, which then belong in its cache identity.
    /// </summary>
    public virtual bool DrawsFallbackFonts => false;

    /// <summary>Creates the font-subsetted ASS format.</summary>
    /// <param name="processor">Subsets the fonts embedded in the ASS file.</param>
    /// <returns>The format.</returns>
    public static SubtitleCacheFormat Subsetting(AssProcessor? processor) => new SubsettingFormat(processor);

    /// <summary>Creates the rendered PGS (SUP) format.</summary>
    /// <param name="converter">Renders the subtitle into PGS bitmaps.</param>
    /// <returns>The format.</returns>
    public static SubtitleCacheFormat Sup(AssToSupConverter? converter) => new SupFormat(converter);

    /// <summary>Creates the Matroska subtitle (MKS) format with fonts attached.</summary>
    /// <param name="processor">Produces the subsetted subtitle and its fonts.</param>
    /// <param name="muxer">Packs the subtitle and its fonts into one file.</param>
    /// <returns>The format.</returns>
    public static SubtitleCacheFormat Mks(AssProcessor? processor, MksMuxer? muxer) => new MksFormat(processor, muxer);

    /// <summary>Gets the frame rate that changes this format's output, or zero when the output does not depend on one.</summary>
    /// <param name="config">The current plugin configuration.</param>
    /// <returns>The frame rate that belongs in the cache identity.</returns>
    public virtual int GetFrameRate(PluginConfiguration config) => 0;

    /// <summary>Determines whether a file at <paramref name="path" /> is a usable output of this format.</summary>
    /// <param name="path">The cached or freshly generated file.</param>
    /// <returns><see langword="true" /> when the file can be served.</returns>
    /// <remarks>
    ///     No format produces an empty output, and an empty file is what a crash or power loss can leave behind, so only a
    ///     non-empty file counts.
    /// </remarks>
    public bool IsReady(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length > 0;
    }

    /// <summary>Generates this format's output for one source subtitle.</summary>
    /// <param name="sourcePath">The source ASS file.</param>
    /// <param name="video">The video's stored size and pixel shape.</param>
    /// <param name="outputPath">The temporary file to write.</param>
    /// <param name="ensureCapacity">Makes room in the cache for the estimated output size, and returns whether there is any.</param>
    /// <param name="cancellationToken">Cancels the generation.</param>
    /// <returns><see langword="true" /> when the output was written.</returns>
    public abstract Task<bool> GenerateAsync(string sourcePath, VideoGeometry video, string outputPath, Func<Func<long>, bool> ensureCapacity, CancellationToken cancellationToken);

    private static long SourceBytes(string sourcePath)
    {
        var source = new FileInfo(sourcePath);
        return source.Exists ? source.Length : UnknownSourceBytes;
    }

    private sealed class SubsettingFormat(AssProcessor? processor) : SubtitleCacheFormat(SubtitleProcessingMode.Subsetting, ".ass", "text/x-ssa")
    {
        public override string? MissingGenerator => processor is null ? nameof(AssProcessor) : null;

        public override async Task<bool> GenerateAsync(string sourcePath, VideoGeometry video, string outputPath, Func<Func<long>, bool> ensureCapacity, CancellationToken cancellationToken)
        {
            return ensureCapacity(() => SourceBytes(sourcePath))
                && await processor!.GenerateSubsetFontAsync(sourcePath, outputPath, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class SupFormat(AssToSupConverter? converter) : SubtitleCacheFormat(SubtitleProcessingMode.ConvertToSup, ".sup", "application/octet-stream")
    {
        // Rendered bitmaps are typically several times larger than the source text.
        private const int SourceSizeMultiplier = 5;

        public override string? MissingGenerator => converter is null ? nameof(AssToSupConverter) : null;

        public override bool DrawsFallbackFonts => true;

        public override int GetFrameRate(PluginConfiguration config) => AssToSupConverter.FrameRate(config);

        public override async Task<bool> GenerateAsync(string sourcePath, VideoGeometry video, string outputPath, Func<Func<long>, bool> ensureCapacity, CancellationToken cancellationToken)
        {
            return ensureCapacity(() => SourceBytes(sourcePath) * SourceSizeMultiplier)
                && await converter!.ConvertAsync(sourcePath, outputPath, video, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class MksFormat(AssProcessor? processor, MksMuxer? muxer) : SubtitleCacheFormat(SubtitleProcessingMode.GenerateMks, ".mks", "video/x-matroska")
    {
        public override string? MissingGenerator => muxer is null ? nameof(MksMuxer) : processor is null ? nameof(AssProcessor) : null;

        public override bool FallsBackWhenCancelled => true;

        public override async Task<bool> GenerateAsync(string sourcePath, VideoGeometry video, string outputPath, Func<Func<long>, bool> ensureCapacity, CancellationToken cancellationToken)
        {
            var artifact = await processor!.GenerateSubsetArtifactAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (artifact is null)
            {
                return false;
            }

            return ensureCapacity(() => Math.Max(artifact.AssContent.Length + artifact.Fonts.Sum(font => (long)font.Data.Length), 1))
                && await muxer!.MuxAsync(artifact, outputPath, cancellationToken).ConfigureAwait(false);
        }
    }
}
