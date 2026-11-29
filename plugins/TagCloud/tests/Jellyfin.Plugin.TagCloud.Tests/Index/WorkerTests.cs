using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using Jellyfin.Plugin.TagCloud.Services;
using Jellyfin.Plugin.TagCloud.Tests.TestSupport;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Index;

/// <summary>
/// The worker's build loop: a failed first build is logged once, said to the page, and tried again after a delay or at
/// once when asked; a failed rebuild keeps the index there is.
/// </summary>
public sealed class WorkerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AFailedFirstBuild_IsLoggedOnce_SaysSoToThePage_AndIsTriedAgainAfterTheDelay()
    {
        var fixture = new TagCloudFixture();
        var log = new ListLogger();
        var clock = new ManualTimerProvider();
        var worker = new TagCloudIndexWorker(new Mock<IServerApplicationHost>().Object, fixture.Index, log, clock);
        fixture.ConfigurationProvider.Failures = 1;
        using var stop = new CancellationTokenSource();
        var loop = worker.BuildLoopAsync(stop.Token);

        await Until(() => log.At(LogLevel.Error).Any());
        var error = Assert.Single(log.At(LogLevel.Error));
        Assert.Contains("reading the titles", error.Message, StringComparison.Ordinal);
        Assert.Contains("tried again in 30 s", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Exception);
        Assert.Equal(IndexStates.Failed, fixture.Index.State);

        // The page is told the count failed (and stops asking), not that it is still being counted.
        var failed = Assert.Throws<PluginException>(() => fixture.Query.GetWords(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, null));
        Assert.Equal(PluginErrorKind.Unavailable, failed.Kind);
        Assert.Equal(TagCloudQueryService.IndexFailedCode, failed.Code);
        Assert.DoesNotContain("0 of 0", failed.Message, StringComparison.Ordinal);

        await clock.WaitForArmedTimersAsync();
        clock.Advance(TagCloudIndexWorker.FirstRetryDelay);
        await Until(() => fixture.Index.Current is not null);
        Assert.Single(log.At(LogLevel.Error));
        Assert.Equal(IndexStates.Ready, fixture.Index.State);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public async Task AFailedFirstBuild_IsTriedAgainAtOnce_WhenARebuildIsAskedFor()
    {
        var fixture = new TagCloudFixture();
        var log = new ListLogger();
        var worker = new TagCloudIndexWorker(new Mock<IServerApplicationHost>().Object, fixture.Index, log, new ManualTimerProvider());
        fixture.ConfigurationProvider.Failures = 1;
        using var stop = new CancellationTokenSource();
        var loop = worker.BuildLoopAsync(stop.Token);
        await Until(() => log.At(LogLevel.Error).Any());

        fixture.Index.RequestRebuild(IndexBuildReason.Admin);

        await Until(() => fixture.Index.Current is not null);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public async Task AFailedRebuild_KeepsTheIndexThereIs()
    {
        var fixture = new TagCloudFixture();
        var log = new ListLogger();
        var worker = new TagCloudIndexWorker(new Mock<IServerApplicationHost>().Object, fixture.Index, log, new ManualTimerProvider());
        using var stop = new CancellationTokenSource();
        var loop = worker.BuildLoopAsync(stop.Token);
        await Until(() => fixture.Index.Current is not null);
        var built = fixture.Index.Current!;

        fixture.ConfigurationProvider.Failures = 1;
        fixture.Index.RequestRebuild(IndexBuildReason.Admin);

        await Until(() => log.At(LogLevel.Error).Any());
        Assert.Contains("the previous index stays in use", Assert.Single(log.At(LogLevel.Error)).Message, StringComparison.Ordinal);
        Assert.Same(built, fixture.Index.Current);
        Assert.Equal(3, fixture.Query.GetWords(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, null).Words.Count(w => w.Count > 1));

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public void WhileTheFirstBuildRuns_ThePageIsToldItIsBeingCounted()
    {
        var fixture = new TagCloudFixture();

        var first = Assert.Throws<PluginException>(() => fixture.Query.GetWords(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, null));

        Assert.Equal(PluginErrorKind.Unavailable, first.Kind);
        Assert.Null(first.Code);
        Assert.Equal("The Tag Cloud is being counted for the first time. Try again in a moment.", first.Message);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Patience);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
