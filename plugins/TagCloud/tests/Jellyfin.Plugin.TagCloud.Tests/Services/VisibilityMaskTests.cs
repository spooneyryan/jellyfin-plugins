using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using Jellyfin.Plugin.TagCloud.Services;
using Jellyfin.Plugin.TagCloud.Tests.TestSupport;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Services;

/// <summary>
/// The kept masks and lists give what a fresh service reads from scratch: every published change of the index (a patch,
/// a patch that failed partway, a change to a folder or a library) and every full build reads them again, and so does
/// age (<see cref="VisibilityMasks.MaxAge"/>); a cloud over several libraries joins the masks the library picker read,
/// and the pages of an "unwatched only" list after the first reuse it.
/// </summary>
public sealed class VisibilityMaskTests
{
    [Fact]
    public async Task AfterAPatch_EveryKeptMaskIsReadAgain_AndTheCloudsAreAFreshServicesOnes()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        Warm(fixture, fixture.Admin, fixture.Kid);

        // Heat changes its tags and a new movie arrives. Alien becomes one the kid can't see without a change of its own
        // (as a blocked tag on its folder would make it): the patch doesn't name it, and the kid still loses it.
        fixture.Heat.Tags = ["heist", "bank robbery"];
        fixture.Library.Hide(fixture.Kid, fixture.Alien);
        var added = fixture.Movie("Prometheus", 2012, ["space", "creature"], ["Science Fiction"], []);
        await fixture.Index.PatchAsync([fixture.Heat.Id, added.Id], [fixture.Scarface.Id], CancellationToken.None);
        var reads = UserQueries(fixture).Count;
        var users = new[] { fixture.Admin, fixture.Kid };
        var kept = users.SelectMany(user => Enum.GetValues<TagCloudScope>().Select(scope => Words(fixture.Query, user, scope))).ToList();

        // Each kept mask was read again in full, not for the patched titles alone.
        var since = UserQueries(fixture).Skip(reads).ToList();
        Assert.Equal(kept.Count, since.Count);
        Assert.All(since, q => Assert.Empty(q.ItemIds));

        var fresh = Fresh(fixture);
        Assert.Equal(users.SelectMany(user => Enum.GetValues<TagCloudScope>().Select(scope => Words(fresh, user, scope))), kept);
        Assert.False(Words(fixture.Query, fixture.Kid, TagCloudScope.Both).ContainsKey("horror"));
        Assert.Equal(2, Words(fixture.Query, fixture.Kid, TagCloudScope.Both)["space"]);
        Assert.Equal(3, Words(fixture.Query, fixture.Admin, TagCloudScope.Both)["space"]);
        Assert.False(Words(fixture.Query, fixture.Admin, TagCloudScope.Both).ContainsKey("gangster"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APatchThatFails_OnItsFirstTitleOrPartway_LeavesNoViewerSeeingATitleTheyMayNoLongerOpen(bool failsFirst)
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        Warm(fixture, fixture.Admin, fixture.Kid);
        var libraries = fixture.Query.GetLibraries(fixture.Admin, TagCloudScope.Both);
        var generation = fixture.Index.Current!.Generation;

        // Alien gets a rating the kid's limit blocks; reading Heat fails, as a locked database makes it. Partway, Aliens
        // is removed first and Alien read before Heat fails.
        fixture.Library.Hide(fixture.Kid, fixture.Alien);
        fixture.Library.Mock.Setup(l => l.GetItemById(fixture.Heat.Id)).Throws(new InvalidOperationException("database is locked"));
        Guid[] removed = [];
        if (!failsFirst)
        {
            fixture.Library.Remove(fixture.Aliens, raiseEvent: false);
            removed = [fixture.Aliens.Id];
        }

        Guid[] changed = failsFirst ? [fixture.Heat.Id, fixture.Alien.Id] : [fixture.Alien.Id, fixture.Heat.Id];
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Index.PatchAsync(changed, removed, CancellationToken.None));

        Assert.True(fixture.Index.Current!.Generation > generation);
        Assert.False(Words(fixture.Query, fixture.Kid, TagCloudScope.Both).ContainsKey("horror"));
        Assert.Equal(failsFirst ? 4 : 3, fixture.Query.GetLibraries(fixture.Admin, TagCloudScope.Both).Single(l => l.Id == fixture.Movies.Id).TitleCount);
        Assert.Equal(failsFirst, Words(fixture.Query, fixture.Admin, TagCloudScope.Both).ContainsKey("sequel"));

        var fresh = Fresh(fixture);
        var users = new[] { fixture.Admin, fixture.Kid };
        Assert.Equal(
            users.SelectMany(user => Enum.GetValues<TagCloudScope>().Select(scope => Words(fresh, user, scope))),
            users.SelectMany(user => Enum.GetValues<TagCloudScope>().Select(scope => Words(fixture.Query, user, scope))));
        Assert.Equal(
            users.Select(user => fresh.GetLibraries(user, TagCloudScope.Both).Select(l => (l.Id, l.TitleCount))).SelectMany(l => l),
            users.Select(user => fixture.Query.GetLibraries(user, TagCloudScope.Both).Select(l => (l.Id, l.TitleCount))).SelectMany(l => l));
        Assert.Equal(2, libraries.Count);
    }

    [Fact]
    public async Task AMaskOlderThanTheMaximumAge_IsReadAgain_AndSoIsTheUnwatchedListOverIt()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        Warm(fixture, fixture.Kid);
        var filter = new TagCloudTitleFilter { Unwatched = true };
        var heist = fixture.Query.GetTitles(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, "heist", TagCloudTitleOrder.Name, 0, 0, 1, filter);
        Assert.Equal(2, heist.Total);

        // Heat and Scarface become ones these users can't see, with no library change the index hears of (a change no
        // event names): the kept masks hold until they are too old.
        fixture.Library.Hide(fixture.Kid, fixture.Heat);
        fixture.Library.Hide(fixture.Admin, fixture.Scarface);
        fixture.Clock.Advance(VisibilityMasks.MaxAge - TimeSpan.FromSeconds(1));
        Assert.True(Words(fixture.Query, fixture.Kid, TagCloudScope.Both).ContainsKey("los angeles, california"));

        fixture.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(Words(fixture.Query, fixture.Kid, TagCloudScope.Both).ContainsKey("los angeles, california"));
        Assert.Equal(Words(Fresh(fixture), fixture.Kid, TagCloudScope.Both), Words(fixture.Query, fixture.Kid, TagCloudScope.Both));
        var next = fixture.Query.GetTitles(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, "heist", TagCloudTitleOrder.Name, 0, 1, 1, filter);
        Assert.Equal(1, next.Total);
        Assert.Empty(next.Items);
    }

    [Fact]
    public async Task AfterAFullBuild_TheMasksAreReadAgain()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        Warm(fixture, fixture.Kid);
        fixture.Library.Hide(fixture.Kid, fixture.Heat);

        await fixture.Index.BuildAsync(IndexBuildReason.Admin, CancellationToken.None);
        var reads = UserQueries(fixture).Count;
        var kept = Words(fixture.Query, fixture.Kid, TagCloudScope.Both);

        Assert.Empty(UserQueries(fixture).Skip(reads).First().ItemIds);
        Assert.Equal(Words(Fresh(fixture), fixture.Kid, TagCloudScope.Both), kept);
        Assert.False(kept.ContainsKey("los angeles, california"));
    }

    [Fact]
    public async Task ACloudOverEveryLibrary_JoinsTheLibrariesMasks_InsteadOfReadingTheTitlesAgain()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);

        var libraries = fixture.Query.GetLibraries(fixture.Admin, TagCloudScope.Both);
        var reads = UserQueries(fixture).Count;
        var words = Words(fixture.Query, fixture.Admin, TagCloudScope.Both);

        Assert.Equal(2, libraries.Count);
        Assert.Equal(reads, UserQueries(fixture).Count);
        Assert.Equal(Words(Fresh(fixture), fixture.Admin, TagCloudScope.Both), words);
        Assert.Equal(5, fixture.Query.GetWords(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, null).TitleCount);
    }

    [Fact]
    public async Task ThePagesOfAnUnwatchedList_AfterTheFirst_ReuseIt_AndMatchAFreshServicesPages()
    {
        var fixture = new TagCloudFixture();
        await fixture.Index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var more = Enumerable.Range(1, 6).Select(n => fixture.Movie("Space film " + n, 2000 + n, ["space"], [], [])).ToList();
        await fixture.Index.PatchAsync(more.Select(m => m.Id).ToList(), [], CancellationToken.None);
        fixture.Played.Add((fixture.Admin.Id, more[2].Id));
        var filter = new TagCloudTitleFilter { Unwatched = true };

        var first = Page(fixture.Query, fixture, 0, filter);
        var asked = PlayedStateReads(fixture);
        var second = Page(fixture.Query, fixture, 3, filter);
        var third = Page(fixture.Query, fixture, 6, filter);

        Assert.Equal(asked, PlayedStateReads(fixture));
        Assert.Equal(7, first.Total);
        Assert.Equal(8, first.Unfiltered);
        var all = first.Items.Concat(second.Items).Concat(third.Items).Select(t => t.Id).ToList();
        Assert.Equal(7, all.Distinct().Count());
        Assert.DoesNotContain(more[2].Id, all);
        var fresh = Fresh(fixture);
        Assert.Equal(
            Enumerable.Range(0, 3).SelectMany(p => Page(fresh, fixture, p * 3, filter).Items).Select(t => t.Id),
            all);

        // A first page asks again: a title watched since then leaves the list.
        fixture.Played.Add((fixture.Admin.Id, more[0].Id));
        Assert.Equal(6, Page(fixture.Query, fixture, 0, filter).Total);
    }

    private static TagCloudTitlesDto Page(TagCloudQueryService query, TagCloudFixture fixture, int start, TagCloudTitleFilter filter)
        => query.GetTitles(fixture.Admin, TagCloudSource.Tags, TagCloudScope.Both, null, null, "space", TagCloudTitleOrder.Name, 0, start, 3, filter);

    private static int PlayedStateReads(TagCloudFixture fixture)
        => fixture.UserData.Invocations.Count(i => i.Method.Name is nameof(IUserDataManager.GetUserData) or nameof(IUserDataManager.GetUserDataDto));

    private static void Warm(TagCloudFixture fixture, params User[] users)
    {
        foreach (var user in users)
        {
            foreach (var scope in Enum.GetValues<TagCloudScope>())
            {
                fixture.Query.GetWords(user, TagCloudSource.Tags, scope, null, null, null);
            }
        }
    }

    private static TagCloudQueryService Fresh(TagCloudFixture fixture)
        => new(fixture.Index, fixture.Access, fixture.Library.Object, fixture.ConfigurationProvider, NullLogger.Instance, fixture.Images.Object, fixture.UserData.Object);

    private static List<InternalItemsQuery> UserQueries(TagCloudFixture fixture) => fixture.Library.Queries.Where(q => q.User is not null).ToList();

    private static Dictionary<string, int> Words(TagCloudQueryService query, User user, TagCloudScope scope)
        => query.GetWords(user, TagCloudSource.Tags, scope, null, null, 250).Words.ToDictionary(w => w.Key, w => w.Count, StringComparer.Ordinal);
}
