using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using DomainPolicy = Jellyfin.Plugin.AssSubsetter.Fonts.Domain.FontDirectoryPolicy;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>
/// Resolves scan roots and immutable safety flags for system and configured font directories.
/// </summary>
public sealed class FontDirectoryPolicyResolver
{
    /// <summary>Initializes a new instance of the <see cref="FontDirectoryPolicyResolver"/> class.</summary>
    /// <param name="customDirectories">Configured scan directories.</param>
    /// <param name="protectedDirectories">Additional directories that maintenance must never modify.</param>
    /// <param name="preferredDirectories">Directories preferred during runtime and retention selection.</param>
    /// <param name="includePlatformDefaults">Whether protected platform font roots should be included.</param>
    public FontDirectoryPolicyResolver(
        string? customDirectories,
        string? protectedDirectories,
        string? preferredDirectories,
        bool includePlatformDefaults = true)
    {
        var policies = new Dictionary<string, DomainPolicy>(FontPathComparison.Comparer);
        if (includePlatformDefaults)
        {
            foreach (var path in GetPlatformDefaults())
            {
                AddPolicy(policies, path, DomainPolicy.Protected);
            }
        }

        foreach (var path in Split(customDirectories))
        {
            AddPolicy(policies, path, DomainPolicy.Custom);
        }

        foreach (var path in Split(protectedDirectories))
        {
            AddPolicy(policies, path, DomainPolicy.Protected);
        }

        foreach (var path in Split(preferredDirectories))
        {
            AddPolicy(policies, path, DomainPolicy.Preferred);
        }

        ConfiguredRoots = [.. policies.Select(pair => new FontDirectoryRoot(pair.Key, pair.Value)).OrderBy(root => root.Path, FontPathComparison.Comparer)];
    }

    /// <summary>Gets all normalized configured roots, including temporarily unavailable roots.</summary>
    public IReadOnlyList<FontDirectoryRoot> ConfiguredRoots { get; }

    /// <summary>Gets normalized existing roots eligible for inventory scanning.</summary>
    /// <returns>The roots with their directly configured policy flags.</returns>
    public IReadOnlyList<FontDirectoryRoot> GetScanRoots() => [.. ConfiguredRoots.Where(root => Directory.Exists(root.Path))];

    /// <summary>Combines every ancestor policy that applies to a font path.</summary>
    /// <param name="path">The observed font path.</param>
    /// <returns>The combined protected, preferred, and custom flags.</returns>
    public DomainPolicy GetPolicy(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var policy = DomainPolicy.None;
        foreach (var root in ConfiguredRoots)
        {
            if (FontPathComparison.IsWithin(fullPath, root.Path))
            {
                policy |= root.Policy;
            }
        }

        return policy;
    }

    /// <summary>Finds the most specific existing custom physical root, excluding protected paths.</summary>
    /// <param name="path">The existing or generated path.</param>
    /// <returns>The owning root, or null when maintenance is not authorized.</returns>
    public string? GetOwningCustomRoot(string path)
    {
        if ((GetPolicy(path) & DomainPolicy.Protected) != 0)
        {
            return null;
        }

        return ConfiguredRoots.Where(root => (root.Policy & DomainPolicy.Custom) != 0 && Directory.Exists(root.Path) && FontPathComparison.IsWithin(path, root.Path))
            .OrderByDescending(root => root.Path.Length)
            .Select(root => root.Path)
            .FirstOrDefault();
    }

    /// <summary>Reports whether a file extension is part of the supported font inventory.</summary>
    /// <param name="path">The candidate file path.</param>
    /// <returns>
    /// <see langword="true"/> for ttf, otf, ttc, or otc files, and for ttm and dfont files, which are Mac font suitcases.
    /// </returns>
    public static bool IsSupportedFont(string path) => Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc" or ".otc" or ".ttm" or ".dfont";

    private static void AddPolicy(Dictionary<string, DomainPolicy> policies, string path, DomainPolicy policy)
    {
        var fullPath = Path.GetFullPath(path.Trim());
        if (Directory.Exists(fullPath))
        {
            var target = new DirectoryInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                fullPath = Path.GetFullPath(target.FullName);
            }
        }

        policies[fullPath] = policies.TryGetValue(fullPath, out var existing) ? existing | policy : policy;
    }

    private static IEnumerable<string> Split(string? paths)
    {
        if (string.IsNullOrWhiteSpace(paths))
        {
            yield break;
        }

        const StringSplitOptions Options = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        foreach (var entry in paths.Split(';', Options))
        {
            // ';' is the documented separator. Older releases also split on ',', so a comma still
            // separates paths unless the entry as a whole names an existing directory.
            if (!entry.Contains(',', StringComparison.Ordinal) || Directory.Exists(entry))
            {
                yield return entry;
                continue;
            }

            foreach (var legacyEntry in entry.Split(',', Options))
            {
                yield return legacyEntry;
            }
        }
    }

    private static IEnumerable<string> GetPlatformDefaults()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
            yield return Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "Windows",
                "Fonts");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts";
            yield return "/Library/Fonts";
            yield return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts");
        }
        else
        {
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "fonts");
        }
    }
}
