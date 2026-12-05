using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Configuration;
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
public partial class AssProcessor
{
    private readonly AssDocumentParser _assParser;
    private readonly Func<PluginConfiguration> _configFactory;
    private readonly Func<FontDescriptor, IReadOnlyCollection<uint>, CancellationToken, Task<FontFileLease?>> _acquireFont;
    private readonly Func<string> _generateFontPrefix;
    private readonly ILogger<AssProcessor> _logger;
    private readonly Action<FontDescriptor, IReadOnlyCollection<uint>, FontFileLease?, byte[]?>? _validateFontDependency;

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
            (fontLibrary ?? throw new ArgumentNullException(nameof(fontLibrary))).AcquireFontAsync,
            FontNameRewriter.GenerateRandomPrefix,
            assParser,
            logger,
            fontLibrary.ValidateFontDependency)
    {
    }

    internal AssProcessor(
        Func<PluginConfiguration> configFactory,
        Func<FontDescriptor, IReadOnlyCollection<uint>, CancellationToken, Task<FontFileLease?>> acquireFont,
        Func<string> generateFontPrefix,
        AssDocumentParser assParser,
        ILogger<AssProcessor> logger,
        Action<FontDescriptor, IReadOnlyCollection<uint>, FontFileLease?, byte[]?>? validateFontDependency = null)
    {
        _logger = logger;
        _configFactory = configFactory;
        _acquireFont = acquireFont;
        _generateFontPrefix = generateFontPrefix;
        _assParser = assParser;
        _validateFontDependency = validateFontDependency;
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
                    await File.WriteAllTextAsync(partialPath, artifact.AssContent, new UTF8Encoding(false), token).ConfigureAwait(false);
                    await AppendEncodedFontsAsync(partialPath, artifact.Fonts, token).ConfigureAwait(false);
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
    public virtual async Task<SubsetArtifact?> GenerateSubsetArtifactAsync(string inputAssPath, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("[AssSubsetter] Starting font subsetting for {File}...", inputAssPath);
            }

            var originalContent = await File.ReadAllTextAsync(inputAssPath, cancellationToken).ConfigureAwait(false);
            using var reader = new StringReader(originalContent);
            var usedChars = _assParser.ExtractUsedCharacters(reader, cancellationToken);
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
            var attachments = new List<SubsetFontAttachment>();
            var hasMissingFonts = false;
            LoadedFontFile? loaded = null;

            // Variants of one family usually resolve to the same file, so taking them together lets one read serve them all.
            foreach (var kvp in usedChars.GroupBy(pair => pair.Key.FontName, StringComparer.OrdinalIgnoreCase).SelectMany(group => group))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var desc = kvp.Key;
                var fontName = desc.FontName;
                if (!fontPrefixMap.TryGetValue(fontName, out var newPrefix))
                {
                    newPrefix = _generateFontPrefix();
                    fontPrefixMap[fontName] = newPrefix;
                }

                var lease = await _acquireFont(desc, kvp.Value, cancellationToken).ConfigureAwait(false);
                if (lease is null)
                {
                    _validateFontDependency?.Invoke(desc, kvp.Value, null, null);
                    hasMissingFonts = true;
                    _logger.LogWarning("[AssSubsetter] Could not find physical font file for '{FontName}' (Variant requested: {Desc}). Skipping.", fontName, desc);
                    continue;
                }

                await using var leaseScope = lease.ConfigureAwait(false);
                var physicalPath = lease.Path;
                var faceIndex = lease.FaceIndex;
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("[AssSubsetter] Subsetting font '{FontName}' from {Path} (Face {FaceIndex}) ({Count} characters)...", fontName, physicalPath, faceIndex, kvp.Value.Count);
                }

                loaded = await LoadFontFileAsync(physicalPath, loaded, cancellationToken).ConfigureAwait(false);
                var fontData = loaded.Data;
                _validateFontDependency?.Invoke(desc, kvp.Value, lease, fontData);
                var subsetData = HarfBuzzSubsetNative.SubsetFont(fontData, (uint)faceIndex, kvp.Value, _logger);
                if (subsetData == null || subsetData.Length == 0)
                {
                    hasMissingFonts = true;
                    continue;
                }

                var rewrittenData = FontNameRewriter.RenameFontFamily(subsetData, newPrefix);
                hasMissingFonts |= rewrittenData is null;
                var renamedData = rewrittenData ?? subsetData;
                var extension = Path.GetExtension(physicalPath).Equals(".otf", StringComparison.OrdinalIgnoreCase) ? ".otf" : ".ttf";
                var mimeType = extension == ".otf" ? "font/otf" : "font/ttf";
                attachments.Add(new SubsetFontAttachment($"{newPrefix}_{attachments.Count}{extension}", mimeType, renamedData));
                fontNameMap[fontName] = newPrefix;
            }

            var rewrittenContent = RewriteAssFontNames(originalContent, fontNameMap);
            return new SubsetArtifact(rewrittenContent, attachments) { HasMissingFonts = hasMissingFonts };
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

    private static async Task AppendEncodedFontsAsync(string outputCachePath, IReadOnlyList<SubsetFontAttachment> fonts, CancellationToken cancellationToken)
    {
        if (fonts.Count == 0)
        {
            return;
        }

        using var writer = new StreamWriter(outputCachePath, true, new UTF8Encoding(false));
        await writer.WriteLineAsync().ConfigureAwait(false);
        await writer.WriteLineAsync("[Fonts]").ConfigureAwait(false);

        foreach (var font in fonts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await writer.WriteLineAsync($"fontname: {font.FileName}").ConfigureAwait(false);
            foreach (var line in EncodeFontToAssLines(font.Data))
            {
                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }

            await writer.WriteLineAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Rewrites font name references in ASS content, replacing original font names with
    ///     their mapped random prefix names in both [V4+ Styles] Fontname fields and \fn override tags.
    /// </summary>
    /// <param name="content">The original ASS file content.</param>
    /// <param name="fontNameMap">Mapping from original font names to new prefix names (case-insensitive keys).</param>
    /// <returns>The rewritten ASS content with updated font name references.</returns>
    internal static string RewriteAssFontNames(string content, Dictionary<string, string> fontNameMap)
    {
        if (fontNameMap.Count == 0)
        {
            return content;
        }

        var lines = content.Split('\n');
        var result = new StringBuilder(content.Length);

        var inStyles = false;
        var inEvents = false;

        var styleFontIndex = -1;

        for (var li = 0; li < lines.Length; li++)
        {
            // Preserve original line endings
            var line = lines[li].TrimEnd('\r');

            var trimmed = line.Trim();

            if (trimmed.StartsWith('['))
            {
                inStyles = trimmed.Equals("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.Equals("[V4 Styles]", StringComparison.OrdinalIgnoreCase);
                inEvents = trimmed.Equals("[Events]", StringComparison.OrdinalIgnoreCase);

                result.Append(line);
                if (li < lines.Length - 1)
                {
                    result.Append("\r\n");
                }

                continue;
            }

            string outputLine;

            if (inStyles)
            {
                if (trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    var formatStr = trimmed[7..].Trim();
                    var columns = formatStr.Split(',').Select(s => s.Trim().ToLowerInvariant()).ToList();
                    styleFontIndex = columns.IndexOf("fontname");
                    outputLine = line;
                }
                else if (trimmed.StartsWith("Style:", StringComparison.OrdinalIgnoreCase) && styleFontIndex >= 0)
                {
                    outputLine = RewriteStyleLine(line, styleFontIndex, fontNameMap);
                }
                else
                {
                    outputLine = line;
                }
            }
            else if (inEvents)
            {
                outputLine = trimmed.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("Comment:", StringComparison.OrdinalIgnoreCase)
                        ? RewriteFnTags(line, fontNameMap)
                        : line;
            }
            else
            {
                outputLine = line;
            }

            result.Append(outputLine);
            if (li < lines.Length - 1)
            {
                result.Append("\r\n");
            }
        }

        return result.ToString();
    }

    /// <summary>
    ///     Rewrites the Fontname field in a Style: line, replacing the font name with its mapped prefix.
    ///     Preserves the @ vertical font prefix if present.
    /// </summary>
    private static string RewriteStyleLine(string line, int fontIndex, Dictionary<string, string> fontNameMap)
    {
        // Style: name,fontname,size,...
        var colonPos = line.IndexOf(':', StringComparison.Ordinal);
        if (colonPos < 0)
        {
            return line;
        }

        var prefix = line[..(colonPos + 1)];
        var rest = line[(colonPos + 1)..];

        // Split carefully — Style fields are comma-separated
        var parts = rest.Split(',');
        if (fontIndex >= parts.Length)
        {
            return line;
        }

        var originalFontField = parts[fontIndex];
        var trimmedFont = originalFontField.Trim();

        var hasVerticalPrefix = trimmedFont.StartsWith('@');
        var lookupName = hasVerticalPrefix ? trimmedFont[1..] : trimmedFont;

        if (fontNameMap.TryGetValue(lookupName, out var newName))
        {
            // Preserve leading whitespace from original field
            var firstNonSpace = 0;
            while (firstNonSpace < originalFontField.Length && originalFontField[firstNonSpace] == ' ')
            {
                firstNonSpace++;
            }

            var leadingSpace = firstNonSpace > 0
                ? originalFontField[..firstNonSpace]
                : string.Empty;

            parts[fontIndex] = hasVerticalPrefix
                ? $"{leadingSpace}@{newName}"
                : $"{leadingSpace}{newName}";
        }

        return prefix + string.Join(",", parts);
    }

    /// <summary>
    ///     Rewrites \fn override tags in a Dialogue/Comment line, replacing font names with mapped prefix names.
    /// </summary>
    private static string RewriteFnTags(string line, Dictionary<string, string> fontNameMap)
    {
        return FontNameOverrideRegex().Replace(line, match =>
        {
            var verticalPrefix = match.Groups[1].Value;
            var fontName = match.Groups[2].Value.Trim();

            if (fontNameMap.TryGetValue(fontName, out var newName))
            {
                return $"\\fn{verticalPrefix}{newName}";
            }

            return match.Value;
        });
    }

    // Capture the optional @ prefix and the font name up to the next override tag or closing brace.
    [GeneratedRegex(@"\\fn(@?)([^\\}]+)")]
    private static partial Regex FontNameOverrideRegex();

    /// <summary>
    ///     Encodes font binary data into ASS UUEncode format lines (3 bytes to 4 characters with a +33 offset).
    /// </summary>
    /// <param name="fileData">The binary data of the font file.</param>
    /// <returns>A list of encoded strings representing the font data.</returns>
    private static List<string> EncodeFontToAssLines(byte[] fileData)
    {
        var lines = new List<string>();
        var sb = new StringBuilder(80);

        for (var i = 0; i < fileData.Length; i += 3)
        {
            int b1 = fileData[i];
            var b2 = i + 1 < fileData.Length ? fileData[i + 1] : 0;
            var b3 = i + 2 < fileData.Length ? fileData[i + 2] : 0;

            var val = (b1 << 16) | (b2 << 8) | b3;

            sb.Append((char)(((val >> 18) & 0x3F) + 33));
            sb.Append((char)(((val >> 12) & 0x3F) + 33));

            if (i + 1 < fileData.Length)
            {
                sb.Append((char)(((val >> 6) & 0x3F) + 33));
            }

            if (i + 2 < fileData.Length)
            {
                sb.Append((char)((val & 0x3F) + 33));
            }

            if (sb.Length >= 80)
            {
                lines.Add(sb.ToString());
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            lines.Add(sb.ToString());
        }

        return lines;
    }

    /// <summary>Reads a leased font file, reusing the previous variant's bytes when it resolved to the same unchanged file.</summary>
    /// <param name="path">The leased font path.</param>
    /// <param name="previous">The file the previous variant read, if any.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The file's bytes with the size and modification time seen before reading them.</returns>
    private static async Task<LoadedFontFile> LoadFontFileAsync(string path, LoadedFontFile? previous, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        var size = info.Length;
        var modifiedUtc = info.LastWriteTimeUtc;
        if (previous is not null && string.Equals(previous.Path, path, StringComparison.Ordinal) && previous.Size == size && previous.ModifiedUtc == modifiedUtc)
        {
            return previous;
        }

        return new LoadedFontFile(path, size, modifiedUtc, await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
    }

    private sealed record LoadedFontFile(string Path, long Size, DateTime ModifiedUtc, byte[] Data);
}
