using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Helpers;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Native;
using Jellyfin.Plugin.AssSubsetter.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Core;

/// <summary>
///     Processor for handling ASS subtitle subsetting via local HarfBuzzSharp.
/// </summary>
public class AssProcessor
{
    private readonly AssDocumentParser _assParser;
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly Func<IReadOnlyList<FontRequest>, bool, CancellationToken, Task<FontAcquisition>> _acquireFonts;
    private readonly Func<string> _generateFontPrefix;
    private readonly ILogger<AssProcessor> _logger;
    private readonly IFontDependencyObserver? _dependencyObserver;

    /// <summary>
    ///     Initializes a new instance of the <see cref="AssProcessor" /> class.
    /// </summary>
    /// <param name="configFactory">The configuration factory.</param>
    /// <param name="fontLibrary">Selects and leases the fonts each subtitle needs.</param>
    /// <param name="assParser">The ASS document parser.</param>
    /// <param name="logger">The logger.</param>
    public AssProcessor(Func<PluginConfiguration> configFactory, RuntimeFontLibrary fontLibrary, AssDocumentParser assParser, ILogger<AssProcessor> logger)
        : this(
            configFactory,
            (Func<IReadOnlyList<FontRequest>, bool, CancellationToken, Task<FontAcquisition>>)(fontLibrary ?? throw new ArgumentNullException(nameof(fontLibrary))).AcquireFontsAsync,
            FontNameRewriter.GenerateRandomPrefix,
            assParser,
            logger,
            fontLibrary)
    {
    }

    internal AssProcessor(
        Func<PluginConfiguration> configFactory,
        Func<FontDescriptor, IReadOnlyCollection<uint>, CancellationToken, Task<FontFileLease?>> acquireFont,
        Func<string> generateFontPrefix,
        AssDocumentParser assParser,
        ILogger<AssProcessor> logger,
        IFontDependencyObserver? dependencyObserver = null)
        : this(configFactory, FontAcquisition.FromSingleLeases(acquireFont), generateFontPrefix, assParser, logger, dependencyObserver)
    {
    }

    internal AssProcessor(
        Func<PluginConfiguration> configFactory,
        Func<IReadOnlyList<FontRequest>, CancellationToken, Task<FontAcquisition>> acquireFonts,
        Func<string> generateFontPrefix,
        AssDocumentParser assParser,
        ILogger<AssProcessor> logger,
        IFontDependencyObserver? dependencyObserver = null)
        : this(configFactory, (requests, _, cancellationToken) => acquireFonts(requests, cancellationToken), generateFontPrefix, assParser, logger, dependencyObserver)
    {
    }

    internal AssProcessor(
        Func<PluginConfiguration> configFactory,
        Func<IReadOnlyList<FontRequest>, bool, CancellationToken, Task<FontAcquisition>> acquireFonts,
        Func<string> generateFontPrefix,
        AssDocumentParser assParser,
        ILogger<AssProcessor> logger,
        IFontDependencyObserver? dependencyObserver = null)
    {
        _logger = logger;
        _configFactory = configFactory;
        _acquireFonts = acquireFonts;
        _generateFontPrefix = generateFontPrefix;
        _assParser = assParser;
        _dependencyObserver = dependencyObserver;
    }

    private PluginConfiguration Config => _configFactory();

    /// <summary>
    ///     Generates a subsetted ASS subtitle file with font renaming for correct player matching.
    /// </summary>
    /// <param name="inputAssPath">The physical path of the original ASS file.</param>
    /// <param name="outputCachePath">The path where the subsetted ASS file should be saved.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>True if generation is successful; otherwise, false.</returns>
    public async Task<bool> GenerateSubsetFontAsync(string inputAssPath, string outputCachePath, CancellationToken cancellationToken = default)
    {
        var artifact = await GenerateSubsetArtifactAsync(inputAssPath, cancellationToken).ConfigureAwait(false);
        if (artifact is null)
        {
            return false;
        }

        try
        {
            var success = await AtomicCacheFile.WriteAsync(
                outputCachePath,
                async (partialPath, token) =>
                {
                    // One writer for the document and its fonts; the bytes match writing the text and then appending the fonts.
                    var writer = new StreamWriter(partialPath, new UTF8Encoding(false), new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Options = FileOptions.Asynchronous,
                        BufferSize = 64 * 1024
                    });
                    await using (writer.ConfigureAwait(false))
                    {
                        await writer.WriteAsync(artifact.AssContent.AsMemory(), token).ConfigureAwait(false);
                        await AppendEncodedFontsAsync(writer, artifact.Fonts, token).ConfigureAwait(false);
                    }

                    return true;
                },
                _logger,
                cancellationToken).ConfigureAwait(false);

            if (success && _logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Completed subsetting. Successfully embedded {Count} fonts with name rewriting.", artifact.Fonts.Count);
            }

            return success;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] IO Exception occurred while generating subset font.");
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unauthorized access exception occurred while generating subset font.");
            return false;
        }

        // codeql[cs/catch-of-all-exceptions] Justification: Interacting with native HarfBuzz/Skia APIs can throw unpredictable managed exceptions.
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unexpected exception occurred while generating subset font.");
            return false;
        }
    }

    /// <summary>
    ///     Generates a format-neutral ASS document and separate subset font attachments.
    /// </summary>
    /// <param name="inputAssPath">The physical path of the original ASS file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The generated artifact, or <see langword="null" /> on failure.</returns>
    public virtual Task<SubsetArtifact?> GenerateSubsetArtifactAsync(string inputAssPath, CancellationToken cancellationToken = default)
        => GenerateArtifactAsync(inputAssPath, withFallback: false, cancellationToken);

    /// <summary>
    ///     Generates the artifact a SUP is rendered from: the subset attachments plus fallback attachments, under
    ///     <see cref="SubsetArtifact.FallbackFamily" />, for the characters no requested font covers.
    /// </summary>
    /// <remarks>
    ///     A client rendering the ASS itself draws those characters with its own fonts. A SUP is rendered here, where
    ///     only embedded fonts exist, so the library supplies them instead. ASS and MKS outputs keep the client's choice.
    /// </remarks>
    /// <param name="inputAssPath">The physical path of the original ASS file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The generated artifact, or <see langword="null" /> on failure.</returns>
    public virtual Task<SubsetArtifact?> GenerateSupArtifactAsync(string inputAssPath, CancellationToken cancellationToken = default)
        => GenerateArtifactAsync(inputAssPath, withFallback: true, cancellationToken);

    private async Task<SubsetArtifact?> GenerateArtifactAsync(string inputAssPath, bool withFallback, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Starting font subsetting for {File}...", inputAssPath);
            }

            // Decoded as Jellyfin decodes it, so the result is served as UTF-8 with the characters the file meant.
            var source = await SubtitleTextDecoder.ReadAllTextAsync(inputAssPath, cancellationToken).ConfigureAwait(false);
            var originalContent = source.Text;

            // Computing the cache identity parsed this version of the file already; reuse that parse when it is retained.
            var usedChars = SubtitleFontRequestCache.TryGetParsed(inputAssPath, source.Length, source.LastWriteTicks)
                ?? _assParser.ExtractUsedCharacters(originalContent, cancellationToken);
            if (usedChars.Count == 0)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("[AssSubsetter] No font usage found in {File}. Returning plain ASS.", inputAssPath);
                }

                return new SubsetArtifact(originalContent, []);
            }

            var fontNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var fontPrefixMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var hasMissingFonts = false;

            // Variants of one family are taken together, so prefixes and attachments follow the family order.
            FontRequest[] requests = [.. usedChars.GroupBy(pair => pair.Key.FontName, StringComparer.OrdinalIgnoreCase).SelectMany(group => group).Select(pair => new FontRequest(pair.Key, pair.Value))];
            var acquisition = await _acquireFonts(requests, withFallback, cancellationToken).ConfigureAwait(false);
            await using var acquisitionScope = acquisition.ConfigureAwait(false);
            // FreeType runs the hinting programs of the "tricky" fonts, which assemble their glyphs, even when libass
            // asks for no hinting, and it knows most of them by a name in their family name. The new family name keeps
            // that name after the random prefix, so the subset is still recognised.
            var trickNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < requests.Length; index++)
            {
                foreach (var part in acquisition.Selections[index]?.Parts ?? [])
                {
                    if (FreeTypeTrickyFonts.Match(part.Face) is { } trick && FreeTypeTrickyFonts.CanFollowFamilyName(trick))
                    {
                        trickNames.TryAdd(requests[index].Descriptor.FontName, trick);
                    }
                }
            }

            var units = new List<SubsetUnit>();
            for (var index = 0; index < requests.Length; index++)
            {
                var descriptor = requests[index].Descriptor;
                var fontName = descriptor.FontName;
                if (!fontPrefixMap.TryGetValue(fontName, out var newPrefix))
                {
                    newPrefix = trickNames.TryGetValue(fontName, out var trickName) ? _generateFontPrefix() + "-" + trickName : _generateFontPrefix();
                    fontPrefixMap[fontName] = newPrefix;
                }

                if (acquisition.Selections[index] is not { } selection)
                {
                    hasMissingFonts = true;
                    _logger.LogWarning("[AssSubsetter] Could not find physical font file for '{FontName}' (Variant requested: {Desc}). Skipping.", fontName, descriptor);
                    continue;
                }

                // Supplementary Faces join the primary under its new family name, where libass looks for the glyphs the
                // primary lacks.
                var weight = descriptor.Weight;
                foreach (var part in selection.Parts)
                {
                    units.Add(new SubsetUnit(units.Count, fontName, newPrefix, FontAcquisition.PathKey(part.Face.Path), part.Face.FaceIndex, weight, part.Face.Instance, part.Characters, FreeTypeTrickyFonts.Match(part.Face) is not null));
                }
            }

            // A request is checked against the cache identity as soon as every file it uses has been read, before
            // the work of subsetting them.
            var pendingChecks = Enumerable.Range(0, requests.Length).ToList();
            var readPaths = new HashSet<string>(FontPathComparison.Comparer);
            void CheckReadRequests()
            {
                if (_dependencyObserver is null)
                {
                    return;
                }

                foreach (var index in pendingChecks.ToArray())
                {
                    var selection = acquisition.Selections[index];
                    if (selection is null || selection.Parts.All(part => readPaths.Contains(FontAcquisition.PathKey(part.Face.Path))))
                    {
                        _dependencyObserver.ObserveRequest(requests[index], selection);
                        pendingChecks.Remove(index);
                    }
                }
            }

            CheckReadRequests();

            // Fallback files are read first and kept: their subsets wait for the characters a failed subset leaves
            // undrawn. A file that a request uses as well is not read again below, because its lease is gone.
            var fallbackFiles = await ReadFallbackFilesAsync(acquisition, readPaths, cancellationToken).ConfigureAwait(false);
            CheckReadRequests();
            if (withFallback)
            {
                _dependencyObserver?.ObserveFallback(acquisition.Fallback);
            }

            var unembedded = new SortedSet<uint>();

            // Each file is read once, however many requests and Faces use it, and released as soon as it is read.
            var keepKerning = AssScriptReader.ReadKerning(originalContent);
            var subsets = new List<(int Order, string FontName, string Prefix, byte[] Data)>();
            foreach (var file in units.GroupBy(unit => unit.Path, FontPathComparison.Comparer).OrderBy(file => file.Key, FontPathComparison.Comparer))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fontData = fallbackFiles.TryGetValue(file.Key, out var fallbackData) ? fallbackData : await LoadFontFileAsync(file.Key, cancellationToken).ConfigureAwait(false);
                await acquisition.ReleaseAsync(file.Key).ConfigureAwait(false);
                _dependencyObserver?.ObserveFile(file.Key, fontData);
                readPaths.Add(file.Key);
                CheckReadRequests();

                // The file's own bytes are what the dependencies record; a Mac font suitcase is subset from its sfnt resources.
                fontData = MacFontSuitcase.Standardize(fontData);

                // Every request of a static Face, and the requests that pin a variable Face to the same instance, share
                // one subset of the union of their characters.
                var instances = new Dictionary<(int FaceIndex, int Weight), IReadOnlyList<KeyValuePair<uint, float>>>();
                IReadOnlyList<KeyValuePair<uint, float>> InstanceOf(SubsetUnit unit)
                {
                    // Lookup chose this instance by name or style, so every axis goes where the instance puts it.
                    if (unit.Instance is { } instance)
                    {
                        return [.. instance.Coordinates.Select(location => new KeyValuePair<uint, float>(location.Tag, location.Value))];
                    }

                    // A Face published before its instances were recorded is pinned by the requested weight alone.
                    if (!instances.TryGetValue((unit.FaceIndex, unit.Weight), out var locations))
                    {
                        locations = HarfBuzzSubsetNative.ResolveAxisLocations(fontData, (uint)unit.FaceIndex, unit.Weight);
                        instances.Add((unit.FaceIndex, unit.Weight), locations);
                    }

                    return locations;
                }

                // Instances that share coordinates draw the same outlines but can still declare different styles.
                static string StyleOf(SubsetUnit unit)
                    => unit.Instance is { } instance ? string.Create(CultureInfo.InvariantCulture, $"{instance.Weight}/{instance.Width}/{instance.IsItalic}") : string.Empty;

                foreach (var group in file.GroupBy(unit => (unit.Prefix, unit.FaceIndex, Instance: string.Join(',', InstanceOf(unit).Select(location => string.Create(CultureInfo.InvariantCulture, $"{location.Key}={location.Value}"))), Style: StyleOf(unit))))
                {
                    var first = group.First();
                    uint[] characters = [.. group.SelectMany(unit => unit.Characters).Distinct().Order()];
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("[AssSubsetter] Subsetting font '{FontName}' from {Path} (Face {FaceIndex}) ({Count} characters)...", first.FontName, file.Key, first.FaceIndex, characters.Length);
                    }

                    var options = new HarfBuzzSubsetOptions(InstanceOf(first), keepKerning)
                    {
                        InstanceStyle = first.Instance is { } instance ? new HarfBuzzInstanceStyle(instance.Weight, instance.Width, instance.IsItalic) : null,

                        // Where FreeType is installed it also knows the tricky fonts by their hinting tables' checksums.
                        KeepHinting = group.Any(unit => unit.Tricky) || FreeTypeFontVerifier.IsTricky(fontData, first.FaceIndex)
                    };
                    var subsetData = HarfBuzzSubsetNative.SubsetFont(fontData, (uint)first.FaceIndex, characters, options, _logger);
                    if (subsetData == null || subsetData.Length == 0)
                    {
                        hasMissingFonts = true;
                        unembedded.UnionWith(characters);
                        continue;
                    }

                    var rewrittenData = FontNameRewriter.RenameFontFamily(subsetData, first.Prefix, TypographicFamily(fontData, first.FaceIndex, first.Prefix));
                    if (rewrittenData is null)
                    {
                        hasMissingFonts = true;
                        unembedded.UnionWith(characters);
                    }

                    subsets.Add((group.Min(unit => unit.Order), first.FontName, first.Prefix, rewrittenData ?? subsetData));
                }
            }

            var attachments = new List<SubsetFontAttachment>(subsets.Count);
            foreach (var subset in subsets.OrderBy(subset => subset.Order))
            {
                // The outline format, not the source file's extension, decides the type: a .ttc holds CFF Faces too.
                (var extension, var mimeType) = FontNameRewriter.GetFileType(subset.Data);
                attachments.Add(new SubsetFontAttachment($"{subset.Prefix}_{attachments.Count}{extension}", mimeType, subset.Data));
                fontNameMap[subset.FontName] = subset.Prefix;
            }

            // Fallback attachments come last and stay out of the name map: the script never names them, libass reaches
            // them as its default family.
            var (fallbackFamily, uncovered) = withFallback
                ? AddFallbackFonts(acquisition.Fallback, fallbackFiles, unembedded, keepKerning, attachments)
                : (null, 0);
            var rewrittenContent = RewriteAssFontNames(originalContent, fontNameMap);
            return new SubsetArtifact(rewrittenContent, attachments)
            {
                HasMissingFonts = hasMissingFonts,
                FallbackFamily = fallbackFamily,
                UncoveredCharacterCount = uncovered
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] IO Exception occurred while generating subset artifact.");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unauthorized access exception occurred while generating subset artifact.");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AssSubsetter] Unexpected exception occurred while generating subset artifact.");
            return null;
        }
    }

    private static async Task AppendEncodedFontsAsync(TextWriter writer, IReadOnlyList<SubsetFontAttachment> fonts, CancellationToken cancellationToken)
    {
        if (fonts.Count == 0)
        {
            return;
        }

        await writer.WriteLineAsync().ConfigureAwait(false);
        await writer.WriteLineAsync("[Fonts]").ConfigureAwait(false);

        foreach (var font in fonts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync($"fontname: {font.FileName}").ConfigureAwait(false);
            await WriteEncodedFontAsync(writer, font.Data, cancellationToken).ConfigureAwait(false);
            await writer.WriteLineAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Rewrites font name references in ASS content, replacing original font names with
    ///     their mapped random prefix names in both [V4+ Styles] Fontname fields and \fn override tags.
    /// </summary>
    /// <param name="content">The original ASS file content.</param>
    /// <param name="fontNameMap">Mapping from original font names to new prefix names (case-insensitive keys).</param>
    /// <returns>The rewritten ASS content with updated font name references and the original line endings.</returns>
    internal static string RewriteAssFontNames(string content, Dictionary<string, string> fontNameMap)
        => AssFontReferenceRewriter.Rewrite(content, fontNameMap);

    /// <summary>
    ///     Writes font binary data in the ASS [Fonts] encoding: every 3 bytes become 4 characters of 6 bits plus 33, a
    ///     final 1 or 2 bytes become 2 or 3 characters, and each line holds 80 characters, the encoding of 60 bytes.
    /// </summary>
    /// <remarks>
    ///     Encodes straight into a reused buffer of whole lines instead of building a string per line, so a multi-megabyte
    ///     font costs a few writes and no per-line allocations.
    /// </remarks>
    /// <param name="writer">Receives the encoded lines, each ended with its <see cref="TextWriter.NewLine" />.</param>
    /// <param name="fileData">The font file.</param>
    /// <param name="cancellationToken">Cancels the writes.</param>
    /// <returns>A task that completes when every line is written.</returns>
    internal static async Task WriteEncodedFontAsync(TextWriter writer, ReadOnlyMemory<byte> fileData, CancellationToken cancellationToken)
    {
        // A line holds 80 characters, the encoding of 60 bytes, as Aegisub writes them.
        const int EncodedFontLineBytes = 60;

        // Each write covers whole lines, so EncodeFontLines never has to continue a line across writes.
        const int LinesPerWrite = 512;
        const int BytesPerWrite = LinesPerWrite * EncodedFontLineBytes;
        const int LineChars = EncodedFontLineBytes / 3 * 4;
        var newLine = writer.NewLine;
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(LinesPerWrite * (LineChars + newLine.Length));
        try
        {
            for (var offset = 0; offset < fileData.Length; offset += BytesPerWrite)
            {
                var block = fileData.Slice(offset, Math.Min(BytesPerWrite, fileData.Length - offset));
                var length = EncodeFontLines(block.Span, buffer, newLine);
                await writer.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer);
        }
    }

    // Only the font's last line can end with a short group, because every other line is a whole number of groups.
    private static int EncodeFontLines(ReadOnlySpan<byte> source, Span<char> destination, string newLine)
    {
        const int EncodedFontLineBytes = 60;
        var written = 0;
        while (!source.IsEmpty)
        {
            var line = source[..Math.Min(EncodedFontLineBytes, source.Length)];
            source = source[line.Length..];
            for (var index = 0; index < line.Length; index += 3)
            {
                var remaining = line.Length - index;
                var value = (line[index] << 16) | (remaining > 1 ? line[index + 1] << 8 : 0) | (remaining > 2 ? line[index + 2] : 0);
                destination[written++] = (char)(((value >> 18) & 0x3F) + 33);
                destination[written++] = (char)(((value >> 12) & 0x3F) + 33);
                if (remaining > 1)
                {
                    destination[written++] = (char)(((value >> 6) & 0x3F) + 33);
                }

                if (remaining > 2)
                {
                    destination[written++] = (char)((value & 0x3F) + 33);
                }
            }

            newLine.CopyTo(destination[written..]);
            written += newLine.Length;
        }

        return written;
    }

    private async Task<Dictionary<string, byte[]>> ReadFallbackFilesAsync(FontAcquisition acquisition, HashSet<string> readPaths, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, byte[]>(FontPathComparison.Comparer);
        foreach (var path in acquisition.Fallback.Parts
                     .Select(part => FontAcquisition.PathKey(part.Face.Path))
                     .Distinct(FontPathComparison.Comparer)
                     .Order(FontPathComparison.Comparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = await LoadFontFileAsync(path, cancellationToken).ConfigureAwait(false);
            await acquisition.ReleaseAsync(path).ConfigureAwait(false);
            _dependencyObserver?.ObserveFile(path, data);
            readPaths.Add(path);
            files.Add(path, data);
        }

        return files;
    }

    /// <summary>
    ///     Subsets the planned fallback Faces under one new family name and appends them to the attachments.
    /// </summary>
    /// <returns>The family name, or <see langword="null" /> when nothing was embedded, and how many characters stay blank.</returns>
    private (string? Family, int Uncovered) AddFallbackFonts(
        FontFallbackPlan plan,
        Dictionary<string, byte[]> files,
        SortedSet<uint> unembedded,
        bool keepKerning,
        List<SubsetFontAttachment> attachments)
    {
        // A failed subset's characters go to the planned Faces that have them. Choosing other Faces here would make
        // the output depend on more of the library than its cache identity describes.
        SortedSet<uint>[] assigned = [.. plan.Parts.Select(part => new SortedSet<uint>(part.Characters))];
        var uncovered = new HashSet<uint>(plan.Uncovered);
        foreach (var character in unembedded.Where(character => !assigned.Any(characters => characters.Contains(character))))
        {
            var index = Array.FindIndex([.. plan.Parts], part => FontFallbackIndex.Covers(part.Face.UnicodeCoverage, character));
            if (index < 0)
            {
                uncovered.Add(character);
            }
            else
            {
                assigned[index].Add(character);
            }
        }

        if (plan.IsEmpty)
        {
            return (null, uncovered.Count);
        }

        var family = _generateFontPrefix();
        var embedded = 0;
        for (var index = 0; index < plan.Parts.Count; index++)
        {
            var part = plan.Parts[index];
            var fontData = MacFontSuitcase.Standardize(files[FontAcquisition.PathKey(part.Face.Path)]);
            var faceIndex = (uint)part.Face.FaceIndex;

            // A variable fallback Face is drawn at its regular instance, the weight libass asks for by default.
            var options = new HarfBuzzSubsetOptions(HarfBuzzSubsetNative.ResolveAxisLocations(fontData, faceIndex, FontDescriptor.RegularWeight), keepKerning);
            var subsetData = HarfBuzzSubsetNative.SubsetFont(fontData, faceIndex, assigned[index], options, _logger);
            var rewrittenData = subsetData is { Length: > 0 } ? FontNameRewriter.RenameFontFamily(subsetData, family, TypographicFamily(fontData, part.Face.FaceIndex, family)) : null;
            if (rewrittenData is null)
            {
                uncovered.UnionWith(assigned[index]);
                continue;
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[AssSubsetter] Drawing {Count} characters no requested font covers with fallback '{Family}' from {Path} (Face {FaceIndex}).", assigned[index].Count, part.Face.FamilyName, part.Face.Path, faceIndex);
            }

            (var extension, var mimeType) = FontNameRewriter.GetFileType(rewrittenData);
            attachments.Add(new SubsetFontAttachment($"{family}_{attachments.Count}{extension}", mimeType, rewrittenData));
            embedded++;
        }

        return (embedded == 0 ? null : family, uncovered.Count);
    }

    /// <summary>
    ///     The typographic family a subset gets besides its new family, or <see langword="null"/>. GDI runs every font's
    ///     hinting programs, but FreeType, when libass asks for no hinting, runs only those of the tricky fonts it knows
    ///     by the family it reads, which is the typographic family before the family. Fonts that map characters only
    ///     through a legacy cmap were made for GDI, some assemble their strokes in those programs without being on
    ///     FreeType's list, and their subsets keep the programs; the typographic family borrows a name from the list.
    /// </summary>
    /// <param name="fontData">The font file the subset comes from.</param>
    /// <param name="faceIndex">The Face's index in the file.</param>
    /// <param name="family">The subset's new family.</param>
    /// <returns>The typographic family, or <see langword="null"/> to give it the new family.</returns>
    private static string? TypographicFamily(byte[] fontData, int faceIndex, string family)
        => FreeTypeTrickyFonts.Match(family) is null && LegacyCmap.MapsThroughLegacyCmap(fontData, faceIndex) ? family + "-" + FreeTypeTrickyFonts.BorrowedName : null;

    /// <summary>Reads a leased font file once for every request and Face of the subtitle that uses it.</summary>
    /// <param name="path">The leased font path.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The file's bytes.</returns>
    private static Task<byte[]> LoadFontFileAsync(string path, CancellationToken cancellationToken)
        => File.ReadAllBytesAsync(path, cancellationToken);

    /// <summary>One Face a request draws characters from, under the new family name of the request's font.</summary>
    private sealed record SubsetUnit(int Order, string FontName, string Prefix, string Path, int FaceIndex, int Weight, FontNamedInstance? Instance, IReadOnlyList<uint> Characters, bool Tricky);
}
