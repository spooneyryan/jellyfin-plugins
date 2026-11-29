using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.SmartSearch.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SmartSearch.Tests;

/// <summary>
/// The daily maintenance's snapshot steps as the registrator adds them: one for the saved queries and one for the
/// dynamic collection definitions, each <c>SnapshotsToKeep</c> deep in <c>data/smartsearch/snapshots</c>, the setting held
/// to the settings page's 0 to 100.
/// </summary>
public sealed class MaintenanceStepsTests : IDisposable
{
    private readonly TempDirectory _data = new();
    private readonly PluginConfiguration _configuration = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Snapshots => _data.Combine("smartsearch", "snapshots");

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task BothStores_GetADailySnapshot_TheSavedQueriesAndTheAutoCollectionDefinitions()
    {
        var (provider, steps) = Build();
        await using var disposing = provider;
        Assert.Equal(
            [PluginServiceRegistrator.AutoCollectionSnapshotsStep, PluginServiceRegistrator.SnapshotsStep],
            steps.Where(s => s.Order == KitMaintenanceOrder.Snapshots).Select(s => s.Name).Order(StringComparer.Ordinal));

        var queries = (await Step(steps, PluginServiceRegistrator.SnapshotsStep).RunAsync(Ct))!;
        var definitions = (await Step(steps, PluginServiceRegistrator.AutoCollectionSnapshotsStep).RunAsync(Ct))!;

        Assert.Equal((7, null), (queries["Keep"], queries["Skipped"]));
        Assert.Equal((7, null), (definitions["Keep"], definitions["Skipped"]));
        Assert.StartsWith("saved-queries-", Assert.IsType<string>(queries["Snapshot"]), StringComparison.Ordinal);
        Assert.StartsWith("auto-collections-", Assert.IsType<string>(definitions["Snapshot"]), StringComparison.Ordinal);
        Assert.Equal(
            [(string)definitions["Snapshot"]!, (string)queries["Snapshot"]!],
            Directory.GetFiles(Snapshots, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The definitions' run state can be rebuilt: no step snapshots it.
        Assert.DoesNotContain(steps, s => s.Name.Contains("State", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASettingSavedPastTheSettingsPage_IsHeldToThePagesMaximum_AndZeroTakesNone()
    {
        var (provider, steps) = Build();
        await using var disposing = provider;

        _configuration.SnapshotsToKeep = 5000;
        var held = (await Step(steps, PluginServiceRegistrator.AutoCollectionSnapshotsStep).RunAsync(Ct))!;
        _configuration.SnapshotsToKeep = 0;
        var off = (await Step(steps, PluginServiceRegistrator.SnapshotsStep).RunAsync(Ct))!;

        Assert.Equal((PluginServiceRegistrator.MaxSnapshotsToKeep, 5000), (held["Keep"], held["Configured"]));
        Assert.Equal(365, PluginServiceRegistrator.MaxSnapshotsToKeep);
        Assert.Equal((0, null, "SnapshotsToKeep is 0"), (off["Keep"], off["Snapshot"], off["Skipped"]));
    }

    private static IKitMaintenanceStep Step(IReadOnlyList<IKitMaintenanceStep> steps, string name) => steps.Single(s => s.Name == name);

    // The registrator's own services over a data folder of the test's, with the settings the test changes; only the
    // snapshot steps are created (the others need the server's library and users).
    private (ServiceProvider Provider, IReadOnlyList<IKitMaintenanceStep> Steps) Build()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(_data.Path);
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        services.AddSingleton(paths.Object);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IPluginConfigurationProvider>(new FixedConfiguration(_configuration));
        var provider = services.BuildServiceProvider();
        var steps = services.Select(d => d.ImplementationInstance).OfType<KitComponent<IKitMaintenanceStep>>()
            .Where(c => c.Name.Contains("Snapshots", StringComparison.Ordinal))
            .Select(c => c.Create(provider))
            .ToList();
        return (provider, steps);
    }

    private sealed class FixedConfiguration(PluginConfiguration configuration) : IPluginConfigurationProvider
    {
        public PluginConfiguration GetConfiguration() => configuration;
    }
}
