using System;
using System.Linq;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.Users;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Hosting;

/// <summary>
/// The two small admin helpers every Data tab shares: <i>Run maintenance now</i>
/// (<see cref="KitMaintenance.QueueNow"/>) and the <c>by</c> of <i>Remap</i> (<see cref="UserReconciler.RequireByName"/>).
/// </summary>
public sealed class KitMaintenanceQueueTests
{
    private readonly ListLogger _logger = new();

    [Fact]
    public void QueueNow_QueuesThePluginsTask_AndAnswersTheNameTheServerShowsItUnder()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var worker = new Mock<IScheduledTaskWorker>();
        worker.SetupGet(w => w.ScheduledTask).Returns(new FxMaintenanceTask(services));
        worker.SetupGet(w => w.Name).Returns("Kit Test: Maintenance");
        var other = new Mock<IScheduledTaskWorker>();
        other.SetupGet(w => w.ScheduledTask).Returns(Mock.Of<IScheduledTask>());
        other.SetupGet(w => w.Name).Returns("Scan Media Library");
        var tasks = new Mock<ITaskManager>();
        tasks.SetupGet(t => t.ScheduledTasks).Returns([other.Object, worker.Object]);

        var answer = KitMaintenance.QueueNow<FxMaintenanceTask>(tasks.Object, _logger);

        Assert.Equal((true, "Kit Test: Maintenance"), (answer["Queued"], answer["Task"]));
        Assert.Equal(["Queued", "Task"], answer.Keys.Order(StringComparer.Ordinal));
        tasks.Verify(t => t.QueueScheduledTask<FxMaintenanceTask>(), Times.Once);
        Assert.Contains("queued the daily maintenance to run now (Kit Test: Maintenance)", Assert.Single(_logger.At(LogLevel.Information)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QueueNow_WithATaskTheServerDoesNotList_AnswersNoName()
    {
        var tasks = new Mock<ITaskManager>();

        var answer = KitMaintenance.QueueNow<FxMaintenanceTask>(tasks.Object, _logger);

        Assert.Equal((true, null), (answer["Queued"], answer["Task"]));
        tasks.Verify(t => t.QueueScheduledTask<FxMaintenanceTask>(), Times.Once);
    }

    [Fact]
    public void QueueNow_WithoutTheTaskManager_Is503()
    {
        var refused = Assert.Throws<PluginException>(() => KitMaintenance.QueueNow<FxMaintenanceTask>(null, _logger));

        Assert.Equal((PluginErrorKind.Unavailable, KitMaintenance.TasksUnavailableMessage), (refused.Kind, refused.Message));
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Name")]
    [InlineData(" name ")]
    [InlineData("NAME")]
    public void RequireByName_TakesNameInAnyCase_OrNothing(string? by) => UserReconciler.RequireByName(by);

    [Theory]
    [InlineData("Id")]
    [InlineData("Names")]
    [InlineData("0")]
    public void RequireByName_RefusesAnotherWayToMatch_With400(string by)
    {
        var refused = Assert.Throws<PluginException>(() => UserReconciler.RequireByName(by));

        Assert.Equal((PluginErrorKind.Invalid, "by must be Name."), (refused.Kind, refused.Message));
    }

    private sealed class FxMaintenanceTask(IServiceProvider services) : KitMaintenanceTaskBase(services, "Kit Test", new TimeSpan(3, 10, 0));
}
