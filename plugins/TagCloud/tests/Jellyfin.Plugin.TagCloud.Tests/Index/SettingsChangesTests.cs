using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TagCloud.Configuration;
using Jellyfin.Plugin.TagCloud.Index;
using Jellyfin.Plugin.TagCloud.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Index;

/// <summary>
/// A save of the settings: what changed is logged, and a source turned on that the index doesn't hold is counted at once.
/// </summary>
public sealed class SettingsChangesTests
{
    [Fact]
    public void Describe_NamesEachChangedSetting_WithItsOldAndNewValue()
    {
        var before = new PluginConfiguration();
        var after = new PluginConfiguration { MaxWordsLimit = 500, EnableStudios = false, PageHostMode = "Auto" };

        Assert.Equal(
            ["EnableStudios: True → False", "MaxWordsLimit: 1000 → 500", "PageHostMode: FallbackOnly → Auto"],
            SettingsChanges.Describe(before, after));
        Assert.Empty(SettingsChanges.Describe(before, new PluginConfiguration()));
    }

    [Fact]
    public async Task TurningOnASourceTheIndexDoesntHold_IsLogged_AndRebuildsTheIndex()
    {
        var fixture = new TagCloudFixture();
        fixture.ConfigurationProvider.Configuration.EnableActors = false;
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var log = new ListLogger();
        var changes = new SettingsChanges(fixture.ConfigurationProvider.Configuration, fixture.Index, log);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);

        changes.Saved(new PluginConfiguration { MaxWordsLimit = 500 });

        Assert.Equal(IndexBuildReason.SourceTurnedOn, await asked);
        var lines = log.At(LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("Tag Cloud settings saved: EnableActors: False → True; MaxWordsLimit: 1000 → 500", lines[0]);
        Assert.Contains("Actors", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASaveThatChangesNothing_OrTurnsOnASourceTheIndexHolds_RebuildsNothing()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var log = new ListLogger();
        var changes = new SettingsChanges(new PluginConfiguration { EnableTags = false }, fixture.Index, log);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);

        changes.Saved(new PluginConfiguration());
        changes.Saved(new PluginConfiguration());
        changes.Saved(null);

        Assert.False(asked.IsCompleted);
        Assert.Equal("Tag Cloud settings saved: EnableTags: False → True", Assert.Single(log.At(LogLevel.Information)).Message);
        Assert.Single(log.At(LogLevel.Debug));
    }
}
