using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TagCloud.Clouds;
using Jellyfin.Plugin.TagCloud.Configuration;
using Jellyfin.Plugin.TagCloud.Tasks;
using Jellyfin.Plugin.TagCloud.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Storage;

/// <summary>
/// Tag Cloud's steps of the daily maintenance: the snapshot of <c>clouds.json</c> first (the kit's step,
/// <c>SnapshotsToKeep</c> deep, 0 for none), then the index.
/// </summary>
public sealed class MaintenanceStepsTests : IDisposable
{
    private readonly TempDirectory _data = new();
    private readonly FakeConfiguration _configuration = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Snapshots => _data.Combine("tagcloud", "snapshots");

    public void Dispose() => _data.Dispose();

    [Fact]
    public void TheSteps_AreTheSnapshotFirst_ThenTheIndex()
    {
        var steps = new ServiceCollection().AddTagCloudMaintenanceSteps()
            .Select(d => d.ImplementationInstance).OfType<KitComponent<IKitMaintenanceStep>>().ToList();

        Assert.Equal([TagCloudMaintenanceSteps.SnapshotsStep, TagCloudMaintenanceSteps.IndexStep], steps.Select(s => s.Name));
        Assert.Equal("Snapshots", TagCloudMaintenanceSteps.SnapshotsStep);
    }

    [Fact]
    public async Task TheSnapshotStep_KeepsSnapshotsToKeepOfTheSavedClouds_AndNoneWithZero()
    {
        using var owner = new SavedCloudOwner(_data.Combine("tagcloud", SavedCloudOwner.FileName), NullLogger.Instance);
        await using var services = new ServiceCollection()
            .AddSingleton(TagCloudKit.Options)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton<IPluginConfigurationProvider>(_configuration)
            .AddSingleton(owner)
            .BuildServiceProvider();
        var step = new ServiceCollection().AddTagCloudMaintenanceSteps()
            .Select(d => d.ImplementationInstance).OfType<KitComponent<IKitMaintenanceStep>>()
            .Single(s => s.Name == TagCloudMaintenanceSteps.SnapshotsStep)
            .Create(services);
        Assert.Equal(KitMaintenanceOrder.Snapshots, step.Order);

        var taken = (await step.RunAsync(Ct))!;
        _configuration.Configuration = new PluginConfiguration { SnapshotsToKeep = 0 };
        var off = (await step.RunAsync(Ct))!;
        _configuration.Configuration = new PluginConfiguration { SnapshotsToKeep = 5000 };
        var held = (await step.RunAsync(Ct))!;

        Assert.Equal((7, null), (taken["Keep"], taken["Skipped"]));
        Assert.StartsWith("clouds-", Assert.IsType<string>(taken["Snapshot"]), StringComparison.Ordinal);
        Assert.Equal((0, null, "SnapshotsToKeep is 0"), (off["Keep"], off["Snapshot"], off["Skipped"]));
        Assert.Equal((SnapshotRotation.MaxDailySnapshots, 5000), (held["Keep"], held["Configured"]));
        Assert.All(Directory.GetFiles(Snapshots), file => Assert.StartsWith("clouds-", Path.GetFileName(file), StringComparison.Ordinal));
    }
}
