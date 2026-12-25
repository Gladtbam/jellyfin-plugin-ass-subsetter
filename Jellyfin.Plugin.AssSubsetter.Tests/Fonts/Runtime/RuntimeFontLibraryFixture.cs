using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.Fonts.Runtime;
using Jellyfin.Plugin.AssSubsetter.Fonts.Scanning;
using Jellyfin.Plugin.AssSubsetter.Models;
using Jellyfin.Plugin.AssSubsetter.Services;
using Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Runtime;

internal sealed class RuntimeFontLibraryFixture : IDisposable
{
    private readonly FontInventoryScanner _scanner;

    public RuntimeFontLibraryFixture(
        IFontRepository? repository = null,
        FontMaintenanceCoordinator? coordinator = null,
        Func<CancellationToken, Task<IReadOnlyCollection<string>?>>? computeQuarantineFences = null)
    {
        repository ??= new InMemoryFontRepository();
        _scanner = new FontInventoryScanner(
            repository,
            () => new FontDirectoryPolicyResolver(null, null, null, includePlatformDefaults: false),
            new PathPhysicalFileIdentityProvider(),
            NullLogger<FontInventoryScanner>.Instance);
        Library = new RuntimeFontLibrary(repository, _scanner, coordinator ?? new FontMaintenanceCoordinator(), computeQuarantineFences);
    }

    public RuntimeFontLibrary Library { get; }

    public void Dispose()
    {
        Library.Dispose();
        _scanner.Dispose();
    }

    public static async Task<(string Path, int FaceIndex)?> LookupAsync(RuntimeFontLibrary library, FontDescriptor descriptor)
    {
        await using var lease = await library.AcquireFontAsync(descriptor, [], TestContext.Current.CancellationToken);
        return lease is null ? null : (lease.Path, lease.FaceIndex);
    }

    public static FontRuntimeSnapshotStartupService CreateStartupService(
        RuntimeFontLibrary library,
        IFontRepository repository,
        FileRenameManifestStore renameManifests,
        IQuarantineManifestStore quarantineManifests,
        FontMaintenanceCoordinator coordinator,
        FontCatalogReadiness readiness,
        IServerApplicationHost? applicationHost = null,
        IFontFilenameNormalizationExecutor? normalizer = null,
        FontAnalysisRunJournal? analysisRuns = null,
        Microsoft.Extensions.Logging.ILogger<FontRuntimeSnapshotStartupService>? logger = null,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null)
        => new(library, logger ?? NullLogger<FontRuntimeSnapshotStartupService>.Instance, repository, repository, renameManifests,
            new QuarantineFenceCalculator(quarantineManifests, repository, NullLogger<QuarantineFenceCalculator>.Instance),
            coordinator, applicationHost ?? Mock.Of<IServerApplicationHost>(host => host.CoreStartupHasCompleted),
            normalizer ?? Mock.Of<IFontFilenameNormalizationExecutor>(), readiness,
            analysisRuns ?? new FontAnalysisRunJournal(Path.Join(Path.GetTempPath(), "ass-analysis-run-" + Guid.NewGuid().ToString("N") + ".json")),
            lifetime: lifetime);
}
