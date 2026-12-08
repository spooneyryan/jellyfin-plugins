using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>The daily safety net: "Track Names: Re-apply track names", daily, a pass that prunes.</summary>
public sealed class ReapplyNamesTaskTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheTask_IsDaily_InTrackNamesCategory()
    {
        var task = new ReapplyNamesTask(new ServiceCollection().BuildServiceProvider());

        Assert.Equal(("Track Names: Re-apply track names", "TrackNamesReapplyNames", "Track Names"), (task.Name, task.Key, task.Category));
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, Assert.Single(task.GetDefaultTriggers()).Type);
    }

    [Fact]
    public async Task OnTheOtherLine_ItReturnsAtOnce()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(Version.Parse(JellyfinLine.OtherLineVersion));
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        await using var provider = services.BuildServiceProvider();
        var progress = new List<double>();

        await new ReapplyNamesTask(provider).ExecuteAsync(new SyncProgress(progress), Ct);

        Assert.Null(provider.GetService<OverrideApplier>());
        Assert.Equal([100.0], progress);
    }

    [Fact]
    public async Task OnItsLine_ItRunsADailyPass_ThatPrunes()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var services = new ServiceCollection();
        services.AddSingleton(host.Object).AddLogging();
        ServerFakes.Add(services, _temp.Path);
        services.AddSingleton<IMediaStreamRepository, OverrideFixture.RowRepository>();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        services.AddSingleton(Mock.Of<ILibraryManager>());
        await using var provider = services.BuildServiceProvider();
        var orphan = Guid.NewGuid();
        var store = provider.GetRequiredService<OverrideStore>();
        await store.UpdateAsync(d => d.WithItem(orphan, OverrideRulesTests.Record() with { OrphanedUtc = DateTime.UtcNow.AddDays(-31) }), Ct);
        var progress = new List<double>();

        await new ReapplyNamesTask(provider).ExecuteAsync(new SyncProgress(progress), Ct);

        var pass = provider.GetRequiredService<OverrideApplier>().LastPass!;
        Assert.Equal(("Daily", 1), (pass.Reason, pass.Pruned));
        Assert.Null(store.Find(orphan));
        Assert.Equal(100.0, progress[^1]);
    }

    public void Dispose() => _temp.Dispose();

    private sealed class SyncProgress(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }
}
