using Jellyfin.Plugin.AssSubsetter.Configuration;
using Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;
using Jellyfin.Plugin.AssSubsetter.Fonts.Api;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;
using Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;
using Jellyfin.Plugin.AssSubsetter.ScheduledTasks;
using Jellyfin.Plugin.AssSubsetter.Services;
using MediaBrowser.Controller;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Persistence;

public sealed class FontRepositoryCapabilityRegistrationTests
{
    [Fact]
    public void CapabilityAliases_ShouldCoverExactlyTheCapabilitiesContainerBuiltTypesRequest()
    {
        var repository = new Mock<IFontRepository>(MockBehavior.Strict);
        ServiceCollection services = CreateServices(repository.Object);
        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using IServiceScope scope = provider.CreateScope();
        HashSet<Type> capabilities = [.. typeof(IFontRepository).GetInterfaces()];

        // The container builds registered implementation types, and Jellyfin builds controllers and scheduled tasks.
        // Factory registrations are left out because they pass IFontRepository themselves.
        Type[] requested =
        [
            .. services
                .Select(descriptor => descriptor.ImplementationType)
                .OfType<Type>()
                .Concat(typeof(PluginServiceRegistrator).Assembly.GetTypes().Where(type => !type.IsAbstract
                    && (typeof(ControllerBase).IsAssignableFrom(type) || typeof(IScheduledTask).IsAssignableFrom(type))))
                .SelectMany(type => type.GetConstructors())
                .SelectMany(constructor => constructor.GetParameters())
                .Select(parameter => parameter.ParameterType)
                .Where(capabilities.Contains)
                .Distinct()
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
        ];
        Type[] registered =
        [
            .. services
                .Select(descriptor => descriptor.ServiceType)
                .Where(capabilities.Contains)
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
        ];

        // A missing alias fails only when Jellyfin builds the consumer; an alias nobody requests is dead registration.
        Assert.NotEmpty(requested);
        Assert.Equal(requested, registered);
        Assert.Same(repository.Object, provider.GetRequiredService<IFontRepository>());
        foreach (Type capability in registered)
        {
            Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, item => item.ServiceType == capability).Lifetime);
            Assert.Same(repository.Object, provider.GetRequiredService(capability));
            Assert.Same(repository.Object, scope.ServiceProvider.GetRequiredService(capability));
        }

        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public void MigratedConsumers_ResolveWithOnlyOneAggregateRepositoryMock()
    {
        var repository = new Mock<IFontRepository>(MockBehavior.Strict);
        ServiceCollection services = CreateServices(repository.Object);
        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        Assert.NotNull(provider.GetRequiredService<FontManagementQuery>());
        Assert.IsType<PhysicalFontAnalysisEvidenceSource>(provider.GetRequiredService<IFontAnalysisEvidenceSource>());
        Assert.NotNull(provider.GetRequiredService<FontOperationRequestStore>());
        Assert.NotNull(provider.GetRequiredService<FontOperationRequestScheduler>());
        Assert.NotNull(provider.GetRequiredService<FontRenameCandidateRefreshQueue>());
        Assert.IsType<FontMaintenanceTaskExecutor>(provider.GetRequiredService<IFontMaintenanceTaskExecutor>());

        // These entry points are activated outside ordinary singleton resolution in production.
        Assert.NotNull(ActivatorUtilities.CreateInstance<FontManagementController>(provider));
        using var startup = ActivatorUtilities.CreateInstance<FontRuntimeSnapshotStartupService>(provider);
        Assert.NotNull(startup);

        // Resolution must neither initialize storage nor execute maintenance work.
        repository.VerifyNoOtherCalls();
    }

    private static ServiceCollection CreateServices(IFontRepository repository)
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, Mock.Of<IServerApplicationHost>());
        services.RemoveAll<IFontRepository>();
        services.AddSingleton(repository);
        services.AddSingleton(FontStoragePaths.Create(Path.GetTempPath()));
        services.AddSingleton<Func<PluginConfiguration>>(() => new());
        services.AddSingleton(Mock.Of<ITaskManager>());
        services.AddSingleton(Mock.Of<IServerApplicationHost>());
        services.AddLogging();
        return services;
    }
}
