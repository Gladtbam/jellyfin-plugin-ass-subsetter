using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;

/// <summary>Reads one font file into its inventory record, or reuses the record it already has.</summary>
/// <param name="identityProvider">Proves the file opened is the one that was found.</param>
/// <param name="logger">Records files that cannot be read or classified.</param>
internal sealed class FontFileObserver(IPhysicalFileIdentityProvider identityProvider, ILogger logger)
{
    // Reused Faces start as newly inspected ones do: the last publication's scores and preference were for its own files
    // and folders, and the coming analysis writes new ones.
    internal static IReadOnlyList<FontFaceRecord> ReuseFaces(FontFileRecord source, FontDirectoryPolicy policy)
        => [.. source.Faces.Select(face => face with { Id = 0, RetentionScore = 0, IsRuntimePreferred = (policy & FontDirectoryPolicy.Preferred) != 0 })];

    internal static (long Size, DateTimeOffset ModifiedUtc) TryReadPathMetadata(string path)
    {
        try
        {
            return ReadPathMetadata(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (0, DateTimeOffset.MinValue);
        }
    }

    // The file is opened once, and its length, modification time and, on Windows, identity are read from that handle,
    // so a symbolic link is described by its target, and the bytes read are the ones the metadata describes.
    internal async Task<(FontFileRecord Record, bool Reused, bool Verified)> ObserveAsync(
        ObservedFontFile observed, FontFileRecord? existing, Func<FontFileRecord, bool> mustVerify, FontDirectoryPolicyResolver policy, ScanMemory memory, CancellationToken cancellationToken)
    {
        if (observed.IdentityError is not null)
        {
            return Unreadable(observed, existing, observed.IdentityError, transient: false);
        }

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(observed.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (IsReadFailure(exception, observed.Path))
        {
            return Unreadable(observed, existing, exception);
        }

        using (handle)
        {
            if (identityProvider.GetIdentity(handle, observed.Path) != observed.PhysicalIdentity)
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            (var size, var modified) = ReadHandleMetadata(handle);
            byte[]? streamedHash = null;
            var verified = false;
            if (existing is not null && IsReusable(existing) && existing.Size == size && existing.ModifiedUtc == modified)
            {
                // Same physical file, size, and modification time: its content is read only when its group is due.
                if (!mustVerify(existing))
                {
                    EnsureObservationStable(observed, handle, size, modified);
                    return (Reuse(existing, observed) with { ModifiedUtc = modified }, true, false);
                }

                verified = true;
                try
                {
                    streamedHash = await FontFileContent.ReadHashAsync(handle, size, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return Unreadable(observed, existing, exception);
                }

                EnsureObservationStable(observed, handle, size, modified);
                if (existing.Sha256.Span.SequenceEqual(streamedHash))
                {
                    var reused = Reuse(existing, observed) with { ModifiedUtc = modified, Sha256 = streamedHash };
                    return (reused, true, true);
                }
            }

            if (size > Array.MaxLength)
            {
                return (CreateUnclassifiable(observed, size, modified, ReadOnlyMemory<byte>.Empty, $"The file is {size} bytes, more than the inventory can read."), false, verified);
            }

            using var file = memory.Files.Rent((int)size);
            bool complete;
            try
            {
                complete = await FontFileContent.ReadAllAsync(handle, file.Memory, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Unreadable(observed, existing, exception);
            }

            if (!complete)
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            var hash = SHA256.HashData(file.Memory.Span);
            EnsureObservationStable(observed, handle, size, modified);
            if (streamedHash is not null && !streamedHash.AsSpan().SequenceEqual(hash))
            {
                throw new IOException("Font changed while being scanned: " + observed.Path);
            }

            var record = InspectFile(observed, policy, file, memory.Pages, hash, size, modified, cancellationToken);
            return (record, false, verified);
        }
    }

    // A record whose content was judged can be reused while the file's metadata is unchanged: a healthy one, or an
    // unclassifiable one whose bytes were read, which its digest shows. One that could not be read is tried again.
    private static bool IsReusable(FontFileRecord existing)
        => existing.Health switch
        {
            FontFileHealth.Healthy => existing.Faces.Count > 0,
            FontFileHealth.Unclassifiable => existing.Sha256.Length == SHA256.HashSizeInBytes,
            _ => false
        }
        && existing.Faces.All(face => face.NameRecords.Count > 0 && face.UnicodeCoverage.Count > 0);

    // Opening a file can fail for reasons that do not mean it changed: its permissions, another process locking it,
    // or a link whose target is missing. Those make the file unreadable. A file that is gone means the folder changed.
    private static bool IsReadFailure(Exception exception, string path)
        => exception switch
        {
            UnauthorizedAccessException => true,
            FileNotFoundException or DirectoryNotFoundException => IsDanglingLink(path) || FontFileDiscovery.HasUndecodableName(path),
            IOException => true,
            _ => false
        };

    private static bool IsDanglingLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is not { Exists: true };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Another process holding the file without sharing it, as Windows does with fonts in use, fails the open or the read
    // with a sharing or lock violation that passes. On Unix, .NET reports a conflicting advisory lock the same way.
    private static bool IsSharingViolation(Exception exception)
        => exception is IOException { HResult: var result } and not (FileNotFoundException or DirectoryNotFoundException)
            && (OperatingSystem.IsWindows()
                ? result is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                : result == (OperatingSystem.IsLinux() ? 11 : 35));

    private static (long Size, DateTimeOffset ModifiedUtc) ReadHandleMetadata(SafeFileHandle handle)
        => (RandomAccess.GetLength(handle), new DateTimeOffset(File.GetLastWriteTimeUtc(handle)));

    // The metadata of the file a path leads to, following links, read without opening the file.
    private static (long Size, DateTimeOffset ModifiedUtc) ReadPathMetadata(string path)
    {
        FileSystemInfo info = new FileInfo(path);
        if (info.LinkTarget is not null)
        {
            info = info.ResolveLinkTarget(returnFinalTarget: true) ?? info;
        }

        return info is FileInfo { Exists: true } file
            ? (file.Length, new DateTimeOffset(file.LastWriteTimeUtc))
            : (0, DateTimeOffset.MinValue);
    }

    private static FontFileRecord CreateUnclassifiable(
        ObservedFontFile observed,
        long size,
        DateTimeOffset modified,
        ReadOnlyMemory<byte> hash,
        string error)
        => Describe(observed, size, modified, hash) with { Health = FontFileHealth.Unclassifiable, Error = error };

    private static FontFileRecord Describe(ObservedFontFile observed, long size, DateTimeOffset modified, ReadOnlyMemory<byte> hash) => new()
    {
        Path = observed.Path,
        NormalizedPath = NormalizePath(observed.Path),
        PhysicalIdentity = observed.PhysicalIdentity,
        PathAliases = observed.Aliases,
        Size = size,
        ModifiedUtc = modified,
        Sha256 = hash,
        DirectoryPolicy = observed.Policy,
        LinkKind = observed.LinkKind,
        Faces = []
    };

    private static FontFileRecord Reuse(FontFileRecord source, ObservedFontFile observed)
    {
        return source with
        {
            Id = 0,
            GenerationId = 0,
            Path = observed.Path,
            NormalizedPath = NormalizePath(observed.Path),
            PhysicalIdentity = observed.PhysicalIdentity,
            PathAliases = observed.Aliases,
            DirectoryPolicy = observed.Policy,
            LinkKind = observed.LinkKind,
            Faces = ReuseFaces(source, observed.Policy)
        };
    }

    private static string NormalizePath(string path) => FontPathComparison.Key(Path.GetFullPath(path));

    private (FontFileRecord Record, bool Reused, bool Verified) Unreadable(ObservedFontFile observed, FontFileRecord? existing, Exception exception)
        => Unreadable(
            observed,
            existing,
            exception is FileNotFoundException or DirectoryNotFoundException && FontFileDiscovery.HasUndecodableName(observed.Path) ? FontFileDiscovery.UndecodableName : exception.Message,
            IsSharingViolation(exception));

    // A file that cannot be read stays in the inventory as unclassifiable, with no Faces, so the runtime and maintenance
    // leave it alone and the report shows why. A healthy file another process holds for the moment, whose size and
    // modification time are unchanged, keeps its record instead.
    private (FontFileRecord Record, bool Reused, bool Verified) Unreadable(ObservedFontFile observed, FontFileRecord? existing, string error, bool transient)
    {
        (var size, var modified) = TryReadPathMetadata(observed.Path);
        if (transient && existing is { Health: FontFileHealth.Healthy } && existing.Size == size && existing.ModifiedUtc == modified)
        {
            logger.LogWarning("[AssSubsetter] Font {Path} could not be read, and is unchanged since it was last read; its record is kept: {Reason}", observed.Path, error);
            return (Reuse(existing, observed), true, false);
        }

        logger.LogWarning("[AssSubsetter] Font {Path} could not be read: {Reason}", observed.Path, error);
        return (CreateUnclassifiable(observed, size, modified, ReadOnlyMemory<byte>.Empty, "The font file could not be read: " + error), false, false);
    }

    private void EnsureObservationStable(ObservedFontFile observed, SafeFileHandle handle, long size, DateTimeOffset modified)
    {
        if (ReadHandleMetadata(handle) != (size, modified) || identityProvider.GetIdentity(observed.Path) != observed.PhysicalIdentity)
        {
            throw new IOException("Font changed while being scanned: " + observed.Path);
        }
    }

    private FontFileRecord InspectFile(
        ObservedFontFile observed,
        FontDirectoryPolicyResolver policy,
        FontBuffers.Loan file,
        CoveragePages pages,
        byte[] hash,
        long size,
        DateTimeOffset modified,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? suitcaseFont;
        OpenTypeContainer container;
        try
        {
            // A Mac font suitcase is read as the SFNT or TTC of its sfnt resources; its hash stays the file's own.
            suitcaseFont = MacFontSuitcase.ReadFont(file.Memory);
            container = OpenTypeFontReader.Read(suitcaseFont ?? file.Memory);
        }
        catch (InvalidDataException exception)
        {
            logger.LogWarning("Font inventory refused {Path}: {Reason}", observed.Path, exception.Message);
            return CreateUnclassifiable(observed, size, modified, hash, exception.Message);
        }

        // Skia reads every Face of a collection from one view of the bytes already in memory, pinned until Skia
        // releases its last reference instead of copied.
        var faces = new List<FontFaceRecord>(container.Faces.Count);
        var errors = new List<(int FaceIndex, string Error)>();
        using (var skiaData = suitcaseFont is null ? SkiaFaceLoader.Wrap(file) : SkiaFaceLoader.Wrap(suitcaseFont))
        {
            foreach (var face in container.Faces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var inspected = FontFaceInspector.InspectForInventory(skiaData, face);
                if (!inspected.IsClassifiable)
                {
                    errors.Add((face.FaceIndex, inspected.Error ?? "Font Face could not be classified."));
                    continue;
                }

                faces.Add(new FontFaceRecord
                {
                    FaceIndex = face.FaceIndex,
                    StrictFingerprint = FontFingerprintBuilder.BuildStrictFingerprint(face),
                    FamilyName = inspected.FamilyName,
                    StyleName = inspected.StyleName,
                    Names = inspected.Names,
                    NameRecords = inspected.NameRecords,
                    UnicodeCoverage = UnicodeRangeCollection.Create([.. inspected.UnicodeCoverage], pages),

                    // Axes that share a tag cannot be pinned or stored one by one, so the Face is kept as static.
                    VariationAxes = FontNamedInstanceReader.HasDistinctTags(inspected.VariationAxes) ? inspected.VariationAxes : [],
                    NamedInstances = inspected.NamedInstances,
                    Weight = inspected.Weight,
                    Width = inspected.Width,
                    Slant = inspected.Slant,
                    IsItalic = inspected.IsItalic,
                    IsFixedPitch = inspected.IsFixedPitch,
                    Technology = inspected.Technology,
                    UnitsPerEm = inspected.UnitsPerEm,
                    Version = inspected.Version,
                    IsRuntimePreferred = (observed.Policy & FontDirectoryPolicy.Preferred) != 0
                });
            }
        }

        if (errors.Count > 0)
        {
            var error = container.Faces.Count == 1
                ? errors[0].Error
                : $"{errors.Count} of {container.Faces.Count} Faces could not be classified. Face {errors[0].FaceIndex}: {errors[0].Error}";
            logger.LogWarning("Font inventory refused {Path}: {Reason}", observed.Path, error);

            // A collection keeps the Faces that classify, for the runtime, while the file as a whole stays
            // unclassifiable, which keeps maintenance from moving or renaming it.
            return CreateUnclassifiable(observed, size, modified, hash, error) with { Faces = faces };
        }

        return Describe(observed, size, modified, hash) with { Health = FontFileHealth.Healthy, Faces = faces };
    }

    // What the inspections of one scan share.
    internal sealed record ScanMemory(FontBuffers Files, CoveragePages Pages);
}
