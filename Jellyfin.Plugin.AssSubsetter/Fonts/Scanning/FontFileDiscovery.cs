using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;

/// <summary>Finds the font files under the configured roots, each physical file once.</summary>
/// <param name="identityProvider">Tells physical files apart.</param>
/// <param name="logger">Records the folders that were skipped.</param>
internal sealed class FontFileDiscovery(IPhysicalFileIdentityProvider identityProvider, ILogger logger)
{
    // What a name that is not valid UTF-8 is reported as.
    internal const string UndecodableName = "Its name is not valid UTF-8, so it cannot be opened. Rename it to have its fonts read.";

    // Directory links are followed, as administrators link font folders into a root, but no deeper than Linux resolves
    // nested links, in case a loop cannot be recognized by its physical identity.
    private const int MaximumDirectoryLinkDepth = 40;

    private enum LinkState
    {
        NotALink,
        Resolves,
        Dangling,
        Removed
    }

    // Runs before each folder is listed, after its parent was, so a test can change it in between.
    internal Action<string>? BeforeListingDirectory { get; set; }

    // A Linux file name is bytes, and .NET reads bytes that are not UTF-8 as U+FFFD, which names no file, so nothing can
    // open the file by its listed name. The same name appears when the file is truly gone; the next scan tells.
    internal static bool HasUndecodableName(string path) => path.Contains('\uFFFD', StringComparison.Ordinal);

    internal FontFileDiscoveryResult Discover<TFile>(
        FontDirectoryPolicyResolver policy, IReadOnlyList<TFile> published, Func<TFile, string> getPath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(0);
        foreach (var root in policy.ConfiguredRoots)
        {
            if (!Directory.Exists(root.Path) && ((root.Policy & FontDirectoryPolicy.Custom) != 0 || published.Any(file => FontPathComparison.IsWithin(getPath(file), root.Path))))
            {
                throw new DirectoryNotFoundException("Configured font directory is unavailable: " + root.Path);
            }
        }

        var listing = EnumerateFiles(policy, cancellationToken);
        progress?.Report(2);
        var files = GroupPhysicalFiles(listing.Files, policy);
        progress?.Report(5);
        return new FontFileDiscoveryResult(files, listing.Inaccessible, listing.VanishedLinks);
    }

    // Whether a folder still holds an entry by this name, even a link whose target is gone.
    private static bool IsStillListed(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists || info.LinkTarget is not null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Walks every root once. Each physical directory is listed once, by its identity, so nested roots, a link back up
    // the tree, or two links to one folder add nothing twice. Folders reached without a link are listed first, so a
    // file keeps its real path whenever it has one; links are followed afterwards, fewest first. A folder that cannot
    // be listed is sorted by why, the same way on every platform: one that exists but cannot be read is skipped and
    // reported, so it does not stop the scan; a link whose target no longer resolves is reported for the caller to
    // weigh against the fonts it held; and a folder removed since its parent was listed holds no fonts any more.
    // A configured folder can be reached by another path first, through a link or a second mount of the same file
    // system. It is recognized by its identity, so its fonts keep its policy under whichever path they are listed.
    private Listing EnumerateFiles(FontDirectoryPolicyResolver policy, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        };
        var files = new List<DiscoveredPath>();
        var inaccessible = new List<string>();
        var vanishedLinks = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var direct = new Stack<PendingDirectory>();
        var linked = new Queue<PendingDirectory>();
        var rootPolicies = new Dictionary<string, FontDirectoryPolicy>(StringComparer.Ordinal);
        foreach (var root in policy.GetScanRoots().Reverse())
        {
            direct.Push(new PendingDirectory(root.Path, false, 0, FontDirectoryPolicy.None));
            var key = DirectoryKey(root.Path);
            rootPolicies[key] = rootPolicies.GetValueOrDefault(key) | root.Policy;
        }

        while (direct.Count > 0 || linked.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only the folders queued as links are links themselves; a folder below one is reached through it.
            var isLink = direct.Count == 0;
            (var directory, var viaLink, var linkDepth, var inheritedPolicy) = isLink ? linked.Dequeue() : direct.Pop();
            BeforeListingDirectory?.Invoke(directory);
            var identity = DirectoryKey(directory);
            if (!visited.Add(identity))
            {
                continue;
            }

            var folderPolicy = inheritedPolicy | rootPolicies.GetValueOrDefault(identity);

            List<FileSystemInfo> entries;
            try
            {
                entries = [.. new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options)];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                var fullPath = Path.GetFullPath(directory);
                var link = isLink ? GetLinkState(directory) : LinkState.NotALink;
                if (link == LinkState.Dangling)
                {
                    logger.LogWarning("[AssSubsetter] Font folder link {Directory} no longer leads to a folder: {Reason}", directory, exception.Message);
                    vanishedLinks.Add(fullPath);
                }
                else if (exception is DirectoryNotFoundException or FileNotFoundException && HasUndecodableName(directory))
                {
                    logger.LogWarning("[AssSubsetter] Font folder {Directory} was skipped: {Reason}", directory, UndecodableName);
                    inaccessible.Add(fullPath);
                }
                else if (link == LinkState.Removed || (exception is DirectoryNotFoundException or FileNotFoundException && WasRemoved(directory)))
                {
                    logger.LogInformation("[AssSubsetter] Font folder {Directory} was removed during the scan.", directory);
                }
                else
                {
                    logger.LogWarning("[AssSubsetter] Font folder {Directory} could not be read and was skipped: {Reason}", directory, exception.Message);
                    inaccessible.Add(fullPath);
                }

                continue;
            }

            foreach (var entry in entries)
            {
                if (entry is DirectoryInfo subdirectory)
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        direct.Push(new PendingDirectory(subdirectory.FullName, viaLink, linkDepth, folderPolicy));
                    }
                    else if (linkDepth < MaximumDirectoryLinkDepth)
                    {
                        linked.Enqueue(new PendingDirectory(subdirectory.FullName, true, linkDepth + 1, folderPolicy));
                    }
                    else
                    {
                        logger.LogWarning("[AssSubsetter] Font folder link {Directory} is nested too deeply and was not followed.", subdirectory.FullName);
                    }
                }
                else if (FontDirectoryPolicyResolver.IsSupportedFont(entry.Name))
                {
                    files.Add(new DiscoveredPath(Path.GetFullPath(entry.FullName), viaLink, folderPolicy));
                }
                else if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 && GetLinkState(entry.FullName) == LinkState.Dangling)
                {
                    // Unix lists a link whose target is gone as a file, whatever it led to. Whether it was a folder of
                    // fonts is weighed against the published inventory.
                    vanishedLinks.Add(Path.GetFullPath(entry.FullName));
                }
            }
        }

        return new Listing(files, inaccessible, vanishedLinks);
    }

    // Whether a link still leads somewhere. A link removed itself is not dangling, and one whose target cannot be told
    // for want of permission counts as leading somewhere, so its folder is kept as unreadable rather than lost.
    private static LinkState GetLinkState(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (info.LinkTarget is null)
            {
                return info.Exists ? LinkState.NotALink : LinkState.Removed;
            }

            return info.ResolveLinkTarget(returnFinalTarget: true) is { } target && Path.Exists(target.FullName) ? LinkState.Resolves : LinkState.Dangling;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return LinkState.Removed;
        }
        catch (IOException)
        {
            // A link loop, or more links in a row than the system follows.
            return LinkState.Dangling;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException)
        {
            return LinkState.Resolves;
        }
    }

    // A folder is removed when it is gone while its parent is still there; when the parent is gone too, as on a share
    // that dropped off, the folder may come back and is treated as unreadable instead.
    private static bool WasRemoved(string directory)
    {
        try
        {
            return !Directory.Exists(directory) && Path.GetDirectoryName(Path.GetFullPath(directory)) is { } parent && Directory.Exists(parent);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    // A directory's physical identity, following links, or where none can be read, the full path of the folder a link
    // finally resolves to.
    private static string DirectoryKey(string directory)
    {
        try
        {
            if (NativeFontFileSystem.GetPhysicalIdentity(directory) is { } identity)
            {
                return identity;
            }

            var target = new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true);
            return "path:" + FontPathComparison.Key(Path.GetFullPath(target?.FullName ?? directory));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return "path:" + FontPathComparison.Key(Path.GetFullPath(directory));
        }
    }

    // Groups the paths of one physical file. A path reached through a directory link joins the file's other paths as a
    // hard-link alias only when the file has at least that many links; otherwise it is the same link seen twice, and
    // only the paths not reached through a link are kept. A path not reached through a link is preferred as the file's.
    private ObservedFontFile[] GroupPhysicalFiles(IReadOnlyList<DiscoveredPath> paths, FontDirectoryPolicyResolver policy)
    {
        return
        [
            .. paths
                .DistinctBy(discovered => discovered.Path, FontPathComparison.Comparer)
                .Select(discovered =>
                {
                    var path = discovered.Path;
                    var info = new FileInfo(path);
                    var linkKind = info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0
                        ? FontLinkKind.SymbolicOrReparsePoint
                        : FontLinkKind.None;
                    string physicalIdentity;
                    string? identityError = null;
                    try
                    {
                        physicalIdentity = identityProvider.GetIdentity(path);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                        && (exception is not (FileNotFoundException or DirectoryNotFoundException) || IsStillListed(path)))
                    {
                        // A file that is gone means the folder changed, and stops the scan. One still listed whose
                        // identity reads as missing is a link whose target is gone, as Windows reports it; Unix reports
                        // it when the file is opened instead. Either way it is kept as a file that cannot be read.
                        physicalIdentity = Path.GetFullPath(path);
                        identityError = exception.Message;
                    }

                    var groupingIdentity = linkKind == FontLinkKind.SymbolicOrReparsePoint ? physicalIdentity + "\0" + path : physicalIdentity;
                    return new ObservedPath(path, groupingIdentity, physicalIdentity, linkKind, policy.GetPolicy(path) | discovered.FolderPolicy, discovered.ViaDirectoryLink, identityError);
                })
                .GroupBy(observed => observed.GroupingIdentity, StringComparer.Ordinal)
                .Select(group =>
                {
                    ObservedPath[] members = [.. group];
                    if (members.Length > 1 && members.Any(member => member.ViaDirectoryLink)
                        && identityProvider.GetLinkCount(members[0].Path) < members.Length)
                    {
                        ObservedPath[] direct = [.. members.Where(member => !member.ViaDirectoryLink)];
                        members = direct.Length > 0 ? direct : [members.MinBy(member => member.Path, FontPathComparison.Comparer)!];
                    }

                    var canonical = members
                        .OrderByDescending(member => (member.Policy & FontDirectoryPolicy.Preferred) != 0)
                        .ThenBy(member => member.ViaDirectoryLink)
                        .ThenBy(member => member.Path, FontPathComparison.Comparer)
                        .First();
                    var combinedPolicy = members.Aggregate(FontDirectoryPolicy.None, (current, member) => current | member.Policy);
                    string[] aliases = [.. members.Where(member => member.Path != canonical.Path).Select(member => member.Path).OrderBy(path => path, FontPathComparison.Comparer)];
                    return new ObservedFontFile(canonical.Path, canonical.PhysicalIdentity, canonical.LinkKind, combinedPolicy, aliases, canonical.IdentityError);
                })
                .OrderBy(file => file.Path, FontPathComparison.Comparer)
        ];
    }

    private readonly record struct PendingDirectory(string Path, bool ViaLink, int LinkDepth, FontDirectoryPolicy InheritedPolicy);

    private sealed record Listing(List<DiscoveredPath> Files, List<string> Inaccessible, List<string> VanishedLinks);

    private sealed record DiscoveredPath(string Path, bool ViaDirectoryLink, FontDirectoryPolicy FolderPolicy);

    private sealed record ObservedPath(
        string Path,
        string GroupingIdentity,
        string PhysicalIdentity,
        FontLinkKind LinkKind,
        FontDirectoryPolicy Policy,
        bool ViaDirectoryLink,
        string? IdentityError);
}
