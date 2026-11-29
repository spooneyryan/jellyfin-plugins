using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using Jellyfin.Plugin.TagCloud.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Index;

/// <summary>
/// The index: what it holds, how words are keyed and shown, a full build and a patch.
/// </summary>
public sealed class IndexTests
{
    [Fact]
    public void Words_AreKeyedIgnoringCase_AndShowTheCasingMostTitlesUse()
    {
        var state = new IndexState([TagCloudSource.Tags]);
        var a = state.Upsert(new TitleRecord(Guid.NewGuid(), "A", "a", 2000, BaseItemKind.Movie));
        var b = state.Upsert(new TitleRecord(Guid.NewGuid(), "B", "b", 2001, BaseItemKind.Movie));
        var c = state.Upsert(new TitleRecord(Guid.NewGuid(), "C", "c", 2002, BaseItemKind.Movie));
        state.SetWords(a, TagCloudSource.Tags, ["Space", " space ", "", null]);
        state.SetWords(b, TagCloudSource.Tags, ["space"]);
        state.SetWords(c, TagCloudSource.Tags, ["space", "Horror"]);

        var words = state.ToSnapshot(1, null).Words[TagCloudSource.Tags];

        Assert.Equal(["horror", "space"], words.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("space", words["space"].Text);
        Assert.Equal([a, b, c], words["space"].Ordinals);
        Assert.Equal("Horror", words["horror"].Text);
    }

    [Fact]
    public void Replacing_AndRemoving_ATitle_TakeItsWordsAway_AndKeepItsOrdinalAGap()
    {
        var state = new IndexState([TagCloudSource.Tags, TagCloudSource.Genres]);
        var id = Guid.NewGuid();
        var a = state.Upsert(new TitleRecord(id, "A", "a", null, BaseItemKind.Movie));
        var b = state.Upsert(new TitleRecord(Guid.NewGuid(), "B", "b", null, BaseItemKind.Series));
        state.SetWords(a, TagCloudSource.Tags, ["heist", "noir"]);
        state.SetWords(b, TagCloudSource.Tags, ["noir"]);
        state.SetWords(a, TagCloudSource.Genres, ["Crime"]);
        state.SetWords(a, TagCloudSource.Tags, ["noir"]);

        var replaced = state.ToSnapshot(1, null);
        Assert.False(replaced.Words[TagCloudSource.Tags].ContainsKey("heist"));
        Assert.Equal([a, b], replaced.Words[TagCloudSource.Tags]["noir"].Ordinals);

        Assert.True(state.Remove(id));
        Assert.False(state.Remove(id));
        var removed = state.ToSnapshot(2, null);
        Assert.Equal([b], removed.Words[TagCloudSource.Tags]["noir"].Ordinals);
        Assert.False(removed.Words[TagCloudSource.Genres].ContainsKey("crime"));
        Assert.Null(removed.Titles[a]);
        Assert.Equal(1, removed.TitleCount);
    }

    [Fact]
    public void WordsOfASourceNotIndexed_AreIgnored()
    {
        var state = new IndexState([TagCloudSource.Genres]);
        state.SetWords(state.Upsert(new TitleRecord(Guid.NewGuid(), "A", "a", null, BaseItemKind.Movie)), TagCloudSource.Tags, ["heist"]);

        Assert.False(state.ToSnapshot(1, null).Words.ContainsKey(TagCloudSource.Tags));
    }

    [Fact]
    public async Task ABuild_HoldsAMergedVersion_AsAPatchDoes()
    {
        // Jellyfin 12 hides a merged (linked) alternate version from queries unless asked: a build still reads it, so a
        // rebuild and a patch count the same titles, as on 10.11.
        var fixture = new TagCloudFixture();
        var cut = fixture.Movie("Alien (Director's Cut)", 1979, ["space"], ["Horror"], []);
        cut.SetPrimaryVersion(fixture.Alien.Id);

        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);

        Assert.Contains("Alien (Director's Cut)", fixture.Index.Current!.Titles.OfType<TitleRecord>().Select(t => t.Name));
        Assert.Same(cut, fixture.Titles.Read(cut.Id));
    }

    [Fact]
    public async Task ABuild_HoldsMoviesAndSeries_ButNotEpisodesExtrasOrVirtualItems_WithTheirWordsAndCredits()
    {
        var fixture = new TagCloudFixture();

        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var snapshot = fixture.Index.Current!;

        Assert.Equal(["Alien", "Aliens", "Heat", "Scarface", "The Wire"], snapshot.Titles.OfType<TitleRecord>().Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["baltimore", "creature", "gangster", "heist", "horror", "los angeles, california", "police", "sequel", "space"], snapshot.Words[TagCloudSource.Tags].Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2, snapshot.Words[TagCloudSource.Actors]["sigourney weaver"].Ordinals.Count);
        Assert.Equal("James Cameron", snapshot.Words[TagCloudSource.Writers]["james cameron"].Text);
        Assert.False(snapshot.Words[TagCloudSource.Actors].ContainsKey("someone"));
        Assert.Equal(PeopleReader.PerItemPath, fixture.Index.Describe().PeoplePath);
        Assert.Equal("Ready", fixture.Index.Describe().State);
    }

    [Fact]
    public async Task APatch_ReadsAChangedTitleAgain_AndDropsARemovedOne()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!;

        fixture.Heat.Tags = ["heist", "bank robbery"];
        fixture.People[fixture.Heat.Id].Add(new MediaBrowser.Controller.Entities.PersonInfo { Name = "Robert De Niro", Type = PersonKind.Actor });
        var count = await fixture.Index.PatchAsync([fixture.Heat.Id], [fixture.Scarface.Id], CancellationToken.None);
        var after = fixture.Index.Current!;

        Assert.Equal(2, count);
        Assert.True(after.Generation > before.Generation);
        Assert.True(after.Words[TagCloudSource.Tags].ContainsKey("bank robbery"));
        Assert.False(after.Words[TagCloudSource.Tags].ContainsKey("los angeles, california"));
        Assert.False(after.Words[TagCloudSource.Tags].ContainsKey("gangster"));
        Assert.True(after.Words[TagCloudSource.Actors].ContainsKey("robert de niro"));
        Assert.Single(after.Words[TagCloudSource.Actors]["al pacino"].Ordinals);
        Assert.Equal(2, fixture.Index.Describe().Patched);
    }

    [Fact]
    public async Task ASourceTurnedOff_IsntIndexed()
    {
        var fixture = new TagCloudFixture();
        fixture.ConfigurationProvider.Configuration.EnableActors = false;

        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);

        Assert.False(fixture.Index.Current!.Words.ContainsKey(TagCloudSource.Actors));
        Assert.True(fixture.Index.Current.Words.ContainsKey(TagCloudSource.Directors));
    }

    [Fact]
    public async Task TheConsumer_PatchesABatchUpToTheThreshold()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!.Generation;
        fixture.ConfigurationProvider.Configuration.FullRebuildAfterChanges = 2;
        var log = new ListLogger();
        var consumer = new TagCloudLibraryConsumer(fixture.Index, fixture.ConfigurationProvider, log);
        Assert.Equal(new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Folder, BaseItemKind.CollectionFolder }.Order(), consumer.Filter.Kinds!.Order());
        fixture.Heat.Tags = ["heist", "bank robbery"];

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);
        await consumer.HandleAsync(Batch([Change(LibraryChangeKind.Updated, fixture.Heat.Id)], [Change(LibraryChangeKind.Removed, fixture.Scarface.Id)]), CancellationToken.None);

        Assert.False(asked.IsCompleted);
        Assert.True(fixture.Index.Current!.Generation > before);
        Assert.True(fixture.Index.Current.Words[TagCloudSource.Tags].ContainsKey("bank robbery"));
        Assert.DoesNotContain(fixture.Index.Current.Titles.OfType<TitleRecord>(), t => t.Id == fixture.Scarface.Id);
        Assert.Empty(log.At(LogLevel.Information));
    }

    [Fact]
    public async Task TheConsumer_AsksForARebuild_PastTheThreshold_AndSaysWhy()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!.Generation;
        fixture.ConfigurationProvider.Configuration.FullRebuildAfterChanges = 1;
        var log = new ListLogger();
        var consumer = new TagCloudLibraryConsumer(fixture.Index, fixture.ConfigurationProvider, log);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);
        await consumer.HandleAsync(Batch([Change(LibraryChangeKind.Updated, fixture.Heat.Id), Change(LibraryChangeKind.Added, fixture.Alien.Id)], []), CancellationToken.None);

        Assert.Equal(IndexBuildReason.LibraryChanges, await asked);
        Assert.Equal(before, fixture.Index.Current!.Generation);
        var line = Assert.Single(log.At(LogLevel.Information));
        Assert.Contains("more than the 1 patched one by one", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConsumer_AsksForARebuild_ForARemovedFolder_HoweverSmallTheBatch()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!.Generation;
        var log = new ListLogger();
        var consumer = new TagCloudLibraryConsumer(fixture.Index, fixture.ConfigurationProvider, log);
        var folder = Change(LibraryChangeKind.Removed, Guid.NewGuid());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);
        await consumer.HandleAsync(new LibraryChangeBatch([], [], [folder], [folder], [], fullPass: false, duringPostScan: false), CancellationToken.None);

        Assert.Equal(IndexBuildReason.RemovedFolder, await asked);
        Assert.Equal(before, fixture.Index.Current!.Generation);
        Assert.Contains("removed 1 folders", Assert.Single(log.At(LogLevel.Information)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConsumer_PublishesANewGeneration_ForAChangedFolderOrLibrary_SoEveryViewersTitlesAreReadAgain()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!.Generation;
        fixture.ConfigurationProvider.Configuration.FullRebuildAfterChanges = 1;
        var consumer = new TagCloudLibraryConsumer(fixture.Index, fixture.ConfigurationProvider, new ListLogger());
        Assert.True(Kid(fixture).ContainsKey("los angeles, california"));

        // A blocked tag on the library hides Heat from the kid: only the library's own row changed. Two folder changes
        // don't count against the threshold of titles.
        fixture.Library.Hide(fixture.Kid, fixture.Heat);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var asked = fixture.Index.WaitForRebuildRequestAsync(timeout.Token);
        await consumer.HandleAsync(
            Batch(
                [
                    new ItemChange { Kind = LibraryChangeKind.Updated, ItemId = fixture.Movies.Id, ItemKind = BaseItemKind.CollectionFolder, IsFolder = true },
                    new ItemChange { Kind = LibraryChangeKind.Updated, ItemId = Guid.NewGuid(), ItemKind = BaseItemKind.Folder, IsFolder = true }
                ],
                []),
            CancellationToken.None);

        Assert.False(asked.IsCompleted);
        Assert.Equal(before + 1, fixture.Index.Current!.Generation);
        Assert.False(Kid(fixture).ContainsKey("los angeles, california"));
        Assert.Equal(0, fixture.Index.Describe().Patched);
    }

    [Fact]
    public async Task TheAdminsRebuild_SaysWhoAsked_AndItsStatusTellsTheBuildItAskedForApartFromPatchesAndEarlierBuilds()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var log = new ListLogger();
        var admin = new Jellyfin.Plugin.TagCloud.Services.TagCloudAdminService(fixture.Index, log);
        var adminId = Guid.NewGuid();

        var asked = admin.RequestRebuild(adminId);
        admin.RequestRebuild(null);
        await fixture.Index.PatchAsync([fixture.Heat.Id], [], CancellationToken.None);

        Assert.Equal(1, asked.BuildsStarted);
        Assert.Equal(1, asked.BuildsFinished);
        Assert.Equal(1, fixture.Index.Describe().BuildsFinished);
        Assert.True(fixture.Index.Describe().Generation > asked.Generation, "a patch is a new generation, not the build asked for");

        // The build asked for ends, here in failure: its number passes what the request answered with.
        fixture.ConfigurationProvider.Failures = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Index.BuildAsync(IndexBuildReason.Admin, CancellationToken.None));
        Assert.Equal(2, fixture.Index.Describe().BuildsStarted);
        Assert.True(fixture.Index.Describe().BuildsFinished > asked.BuildsStarted);

        var lines = log.At(LogLevel.Information).Select(l => l.Message).ToList();
        Assert.Equal(["Admin " + adminId + " asked for a full rebuild of the Tag Cloud index", "An API key asked for a full rebuild of the Tag Cloud index"], lines);
    }

    [Fact]
    public async Task TheConsumer_IgnoresAnEmptyBatch()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var before = fixture.Index.Current!.Generation;
        var consumer = new TagCloudLibraryConsumer(fixture.Index, fixture.ConfigurationProvider, new ListLogger());

        await consumer.HandleAsync(Batch([], []), CancellationToken.None);

        Assert.Equal(before, fixture.Index.Current!.Generation);
    }

    private static System.Collections.Generic.Dictionary<string, int> Kid(TagCloudFixture fixture)
        => fixture.Query.GetWords(fixture.Kid, TagCloudSource.Tags, TagCloudScope.Both, null, null, 250).Words.ToDictionary(w => w.Key, w => w.Count, StringComparer.Ordinal);

    private static ItemChange Change(LibraryChangeKind kind, Guid id) => new() { Kind = kind, ItemId = id, ItemKind = BaseItemKind.Movie };

    private static LibraryChangeBatch Batch(ItemChange[] changed, ItemChange[] removed)
        => new(changed.Where(c => c.Kind == LibraryChangeKind.Added).ToList(), changed.Where(c => c.Kind == LibraryChangeKind.Updated).ToList(), removed, [], [], fullPass: false, duringPostScan: false);
}
