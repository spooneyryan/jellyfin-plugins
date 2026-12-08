using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// The scan task and its schedule: weekly on Sunday at 04:30 by default, daily, or by hand only, following the setting;
/// a day or time an admin picked on the Scheduled Tasks page is kept while it is the setting's kind of schedule.
/// </summary>
public sealed class CandidateScheduleTests : IDisposable
{
    private static readonly long At0430 = new TimeSpan(4, 30, 0).Ticks;
    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(PluginConfiguration.ScanWeekly)]
    [InlineData("weekly")]
    [InlineData(null)]
    [InlineData("Hourly")]
    public void DefaultTriggers_Weekly_IsSundayAt0430(string? schedule)
    {
        var trigger = Assert.Single(CandidateScanSchedule.DefaultTriggers(schedule));

        Assert.Equal((TaskTriggerInfoType.WeeklyTrigger, DayOfWeek.Sunday, At0430), (trigger.Type, trigger.DayOfWeek, trigger.TimeOfDayTicks));
    }

    [Fact]
    public void DefaultTriggers_Daily_IsAt0430_AndManual_IsNone()
    {
        var trigger = Assert.Single(CandidateScanSchedule.DefaultTriggers("DAILY"));

        Assert.Equal((TaskTriggerInfoType.DailyTrigger, At0430), (trigger.Type, trigger.TimeOfDayTicks));
        Assert.Empty(CandidateScanSchedule.DefaultTriggers(PluginConfiguration.ScanManual));
    }

    [Theory]
    [InlineData(PluginConfiguration.ScanWeekly, "Weekly", true)]
    [InlineData(PluginConfiguration.ScanWeekly, "Daily", false)]
    [InlineData(PluginConfiguration.ScanWeekly, "", false)]
    [InlineData(PluginConfiguration.ScanWeekly, "Weekly,Weekly", false)]
    [InlineData(PluginConfiguration.ScanDaily, "Daily", true)]
    [InlineData(PluginConfiguration.ScanDaily, "Interval", false)]
    [InlineData(PluginConfiguration.ScanManual, "", true)]
    [InlineData(PluginConfiguration.ScanManual, "Startup", false)]
    public void Fits_ByKindAndCount(string schedule, string triggers, bool fits)
    {
        Assert.Equal(fits, CandidateScanSchedule.Fits(Triggers(triggers), schedule));
    }

    [Fact]
    public void Apply_KeepsAnAdminsDayAndTime_OfTheSettingsKind()
    {
        var (manager, worker) = Manager(new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Wednesday, TimeOfDayTicks = TimeSpan.FromHours(2).Ticks });
        var logger = new ListLogger();

        Assert.False(CandidateScanSchedule.Apply(manager.Object, PluginConfiguration.ScanWeekly, logger));

        Assert.Equal(DayOfWeek.Wednesday, Assert.Single(worker.Object.Triggers).DayOfWeek);
        worker.VerifySet(w => w.Triggers = It.IsAny<IReadOnlyList<TaskTriggerInfo>>(), Times.Never);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void Apply_ReplacesTriggersOfAnotherKind_AndSaysSo()
    {
        var (manager, worker) = Manager(new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = At0430 });
        var logger = new ListLogger();

        Assert.True(CandidateScanSchedule.Apply(manager.Object, PluginConfiguration.ScanDaily, logger));
        Assert.Equal(TaskTriggerInfoType.DailyTrigger, Assert.Single(worker.Object.Triggers).Type);
        Assert.Contains("daily", Assert.Single(logger.Entries).Message, StringComparison.Ordinal);

        Assert.True(CandidateScanSchedule.Apply(manager.Object, PluginConfiguration.ScanManual, logger));
        Assert.Empty(worker.Object.Triggers);
    }

    [Fact]
    public void Apply_WithoutTheTask_DoesNothing()
    {
        var manager = new Mock<ITaskManager>();
        manager.SetupGet(m => m.ScheduledTasks).Returns([]);

        Assert.False(CandidateScanSchedule.Apply(manager.Object, PluginConfiguration.ScanDaily, new ListLogger()));
    }

    [Fact]
    public void TheKeeper_LogsATaskManagerThatFails_AndNeverThrows()
    {
        var manager = new Mock<ITaskManager>();
        manager.SetupGet(m => m.ScheduledTasks).Throws(new InvalidOperationException("not ready"));
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration { CandidateScanSchedule = PluginConfiguration.ScanDaily });
        var logger = new ListLogger<CandidateScheduleKeeper>();
        using var keeper = new CandidateScheduleKeeper(Mock.Of<IServerApplicationHost>(), manager.Object, configuration.Object, logger);

        keeper.Keep();

        Assert.Single(logger.At(LogLevel.Warning));
    }

    [Fact]
    public void TheKeeper_AppliesTheSetting()
    {
        var (manager, worker) = Manager(new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = DayOfWeek.Sunday, TimeOfDayTicks = At0430 });
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration { CandidateScanSchedule = PluginConfiguration.ScanManual });
        using var keeper = new CandidateScheduleKeeper(Mock.Of<IServerApplicationHost>(), manager.Object, configuration.Object, new ListLogger<CandidateScheduleKeeper>());

        keeper.Keep();

        Assert.Empty(worker.Object.Triggers);
    }

    [Fact]
    public void TheTask_IsTrackNamesScan_InItsOwnCategory_WeeklyByDefault()
    {
        var task = new FindCandidatesTask(new ServiceCollection().BuildServiceProvider());

        Assert.Equal(("Track Names: Find unnamed commentary tracks", "TrackNamesFindCandidates", "Track Names"), (task.Name, task.Key, task.Category));

        // The defaults follow the loaded plugin's setting; another test class running alongside may have loaded one with
        // a daily scan (Plugin.Instance is static), so the default without a setting is checked on its own.
        Assert.Equal(TaskTriggerInfoType.WeeklyTrigger, Assert.Single(CandidateScanSchedule.DefaultTriggers(null)).Type);
        Assert.Equal(
            CandidateScanSchedule.DefaultTriggers(Plugin.Instance?.Configuration.CandidateScanSchedule).Select(t => t.Type),
            task.GetDefaultTriggers().Select(t => t.Type));
    }

    [Fact]
    public async Task TheTask_OnTheOtherLine_ReturnsAtOnce()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(Version.Parse(JellyfinLine.OtherLineVersion));
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        await using var provider = services.BuildServiceProvider();
        var progress = new List<double>();

        await new FindCandidatesTask(provider).ExecuteAsync(new SyncProgress(progress), Ct);

        Assert.False(KitAbiGuard.IsActive(provider));
        Assert.Null(provider.GetService<CandidateFinder>());
        Assert.Equal([100.0], progress);
    }

    [Fact]
    public async Task TheTask_OnItsLine_RunsTheScan_WithTheRegistratorsServices()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        services.AddSingleton(host.Object).AddLogging();
        ServerFakes.Add(services, _temp.Path);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([]);
        services.AddSingleton(library.Object);
        await using var provider = services.BuildServiceProvider();
        var progress = new List<double>();

        await new FindCandidatesTask(provider).ExecuteAsync(new SyncProgress(progress), Ct);

        var store = provider.GetRequiredService<CandidateStore>();
        Assert.Equal(CandidateScanRecord.Completed, store.Current.LastScan!.Outcome);
        Assert.True(System.IO.File.Exists(System.IO.Path.Combine(_temp.Path, "tracknames", CandidateStore.FileName)));
        Assert.Equal(100.0, progress.Last());
        library.Verify(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.IncludeItemTypes.Length == 4 && Array.IndexOf(q.IncludeItemTypes, Jellyfin.Data.Enums.BaseItemKind.Video) >= 0 && q.IsVirtualItem == false)), Times.Once);
    }

    public void Dispose() => _temp.Dispose();

    private static TaskTriggerInfo[] Triggers(string kinds)
        => kinds.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(k => new TaskTriggerInfo { Type = Enum.Parse<TaskTriggerInfoType>(k + "Trigger"), TimeOfDayTicks = At0430 })
            .ToArray();

    private static (Mock<ITaskManager> Manager, Mock<IScheduledTaskWorker> Worker) Manager(params TaskTriggerInfo[] triggers)
    {
        var worker = new Mock<IScheduledTaskWorker>();
        worker.SetupGet(w => w.ScheduledTask).Returns(new FindCandidatesTask(new ServiceCollection().BuildServiceProvider()));
        worker.SetupProperty(w => w.Triggers, triggers);
        var other = new Mock<IScheduledTaskWorker>();
        other.SetupGet(w => w.ScheduledTask).Returns(Mock.Of<IScheduledTask>(t => t.Key == "RefreshLibrary"));
        other.SetupProperty(w => w.Triggers, []);
        var manager = new Mock<ITaskManager>();
        manager.SetupGet(m => m.ScheduledTasks).Returns([other.Object, worker.Object]);
        return (manager, worker);
    }

    private sealed class SyncProgress(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }
}
