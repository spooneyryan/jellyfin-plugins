using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Tracks;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// <c>candidates.json</c> and <c>dismissed.json</c>: a scan replaces the candidates and probes, the dismissals stay in
/// their own file and win, the first-found time is kept, the order is the highest score first; dismissals one at a
/// time, many at once, listed, and taken back.
/// </summary>
public sealed class CandidateStoreTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new(Now);
    private readonly Guid _admin = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SaveScan_ReplacesTheCandidatesAndProbes_HighestScoreFirst()
    {
        var store = Store();
        var middle = Candidate("Middle", 2);
        await store.SaveScanAsync([Candidate("Old", 1), Candidate("New", 3), middle], [Probe(middle.ItemId)], Scan(), Ct);
        await store.SaveScanAsync([middle, Candidate("Newest", 4), Candidate("Loud", 0) with { Score = 7 }], [], Scan(), Ct);

        Assert.Equal(["Loud", "Newest", "Middle"], store.Current.Candidates.Select(c => c.Name));
        Assert.Empty(store.Current.Probes);
        Assert.Equal(3, Store().Current.Candidates.Count);
    }

    [Fact]
    public async Task SaveScan_KeepsWhenAnItemWasFirstFound()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator with { FoundUtc = Now }], [], Scan(), Ct);

        await store.SaveScanAsync([gladiator with { FoundUtc = Now.AddDays(7) }, Candidate("Alien", 2) with { FoundUtc = Now.AddDays(7) }], [], Scan(), Ct);

        Assert.Equal(Now, store.Current.Candidates.Single(c => c.Name == "Gladiator").FoundUtc);
        Assert.Equal(Now.AddDays(7), store.Current.Candidates.Single(c => c.Name == "Alien").FoundUtc);
    }

    [Fact]
    public async Task Dismiss_WritesTheDismissalToItsOwnFile_WithTheFile_AndTakesTheCandidateOff()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator, Candidate("Alien", 2)], [], Scan(), Ct);

        var (dismissal, already) = await store.DismissAsync(gladiator.ItemId, _admin, Ct);

        Assert.False(already);
        Assert.Equal(["Alien"], store.Current.Candidates.Select(c => c.Name));
        var kept = Assert.Single(Store().Dismissals.Current.Dismissed);
        Assert.Equal(dismissal, kept);
        Assert.Equal((gladiator.ItemId, "Gladiator", gladiator.File, _admin, Now), (kept.ItemId, kept.Name, kept.File, kept.DismissedBy, kept.DismissedUtc));
        Assert.True(System.IO.File.Exists(_temp.Combine("tracknames", DismissalStore.FileName)));
        Assert.DoesNotContain("DismissedUtc", await System.IO.File.ReadAllTextAsync(store.Documents.FilePath, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dismiss_AnEpisode_NamesItsSeries()
    {
        var store = Store();
        var episode = Candidate("Pilot", 1) with { SeriesName = "The Show" };
        await store.SaveScanAsync([episode], [], Scan(), Ct);

        var (dismissal, _) = await store.DismissAsync(episode.ItemId, null, Ct);

        Assert.Equal("The Show - Pilot", dismissal.Name);
        Assert.Null(dismissal.DismissedBy);
    }

    [Fact]
    public async Task Dismiss_Twice_IsTheFirstDismissal_AndWritesNothing()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator], [], Scan(), Ct);
        var first = await store.DismissAsync(gladiator.ItemId, _admin, Ct);
        var written = System.IO.File.GetLastWriteTimeUtc(store.Dismissals.Documents.FilePath);
        var candidatesWritten = System.IO.File.GetLastWriteTimeUtc(store.Documents.FilePath);
        _time.Advance(TimeSpan.FromHours(1));
        await Task.Delay(20, Ct);

        var second = await store.DismissAsync(gladiator.ItemId, Guid.NewGuid(), Ct);

        Assert.True(second.AlreadyDismissed);
        Assert.Equal(first.Dismissal, second.Dismissal);
        Assert.Single(store.Dismissals.Current.Dismissed);
        Assert.Equal(written, System.IO.File.GetLastWriteTimeUtc(store.Dismissals.Documents.FilePath));
        Assert.Equal(candidatesWritten, System.IO.File.GetLastWriteTimeUtc(store.Documents.FilePath));
    }

    [Fact]
    public async Task Dismiss_AnItemNotOnTheList_Is404()
    {
        var store = Store();
        await store.SaveScanAsync([Candidate("Gladiator", 1)], [], Scan(), Ct);

        var error = await Assert.ThrowsAsync<PluginException>(() => store.DismissAsync(Guid.NewGuid(), _admin, Ct));

        Assert.Equal(PluginErrorKind.NotFound, error.Kind);
        Assert.Empty(store.Dismissals.Current.Dismissed);
    }

    [Fact]
    public async Task DismissMany_DismissesTheCandidates_KeepsEarlierOnes_AndNamesTheUnknown()
    {
        var store = Store();
        var (a, b, c) = (Candidate("A", 1), Candidate("B", 2), Candidate("C", 3));
        await store.SaveScanAsync([a, b, c], [], Scan(), Ct);
        await store.DismissAsync(a.ItemId, _admin, Ct);
        var unknown = Guid.NewGuid();

        var result = await store.DismissAsync([a.ItemId, b.ItemId, b.ItemId, unknown, Guid.Empty], null, Ct);

        Assert.Equal([(a.ItemId, true), (b.ItemId, false)], result.Dismissals.Select(d => (d.Dismissal.ItemId, d.AlreadyDismissed)));
        Assert.Equal([unknown, Guid.Empty], result.NotFound);
        Assert.Equal(["C"], store.Current.Candidates.Select(x => x.Name));
        Assert.Equal([a.ItemId, b.ItemId], store.Dismissals.Current.Dismissed.Select(d => d.ItemId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(CandidateStore.MaxDismissAtOnce + 1)]
    public async Task DismissMany_NoneOrTooMany_Is400(int count)
    {
        var store = Store();

        var error = await Assert.ThrowsAsync<PluginException>(() => store.DismissAsync(Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList(), null, Ct));

        Assert.Equal(PluginErrorKind.Invalid, error.Kind);
    }

    [Fact]
    public async Task ADismissal_OutlivesEveryScan_AndWinsOverOneSavedAfterIt()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator], [], Scan(), Ct);
        await store.DismissAsync(gladiator.ItemId, _admin, Ct);

        // A scan that read the library before the dismissal still lists the item; saving it doesn't bring it back.
        await store.SaveScanAsync([gladiator, Candidate("Alien", 2)], [], Scan(), Ct);

        Assert.Equal(["Alien"], store.Current.Candidates.Select(c => c.Name));
        Assert.Single(store.Dismissals.Current.Dismissed);
    }

    [Fact]
    public async Task TakingADismissalBack_RemovesIt_SoTheNextScanListsTheItemAgain()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator], [], Scan(), Ct);
        await store.DismissAsync(gladiator.ItemId, _admin, Ct);

        var removed = await store.Dismissals.RemoveAsync(gladiator.ItemId, Ct);
        await store.SaveScanAsync([gladiator], [], Scan(), Ct);

        Assert.Equal(gladiator.ItemId, removed!.ItemId);
        Assert.Empty(store.Dismissals.Current.Dismissed);
        Assert.Single(store.Current.Candidates);
        Assert.Null(await store.Dismissals.RemoveAsync(gladiator.ItemId, Ct));
    }

    [Fact]
    public async Task AnUnfinishedScan_KeepsTheCandidatesAndProbes()
    {
        var store = Store();
        var gladiator = Candidate("Gladiator", 1);
        await store.SaveScanAsync([gladiator], [Probe(gladiator.ItemId)], Scan(), Ct);

        await store.SaveUnfinishedScanAsync(Scan() with { Outcome = CandidateScanRecord.Cancelled }, Ct);

        Assert.Equal(["Gladiator"], store.Current.Candidates.Select(c => c.Name));
        Assert.Single(store.Current.Probes);
        Assert.Equal(CandidateScanRecord.Cancelled, store.Current.LastScan!.Outcome);
    }

    [Fact]
    public void Sort_HighestScoreFirst_ThenNewest_ThenByNameSeasonAndEpisode()
    {
        var same = Now;
        var sorted = CandidateStore.Sort(
        [
            Candidate("b", 0) with { AddedUtc = same },
            Candidate("E2", 0) with { AddedUtc = same, SeriesName = "A show", SeasonNumber = 1, EpisodeNumber = 2 },
            Candidate("E1", 0) with { AddedUtc = same, SeriesName = "A show", SeasonNumber = 1, EpisodeNumber = 1 },
            Candidate("none", 0) with { AddedUtc = null },
            Candidate("new", 0) with { AddedUtc = same.AddDays(1) },
            Candidate("flagged", 0) with { AddedUtc = null, Score = 5 },
        ]);

        Assert.Equal(["flagged", "new", "E1", "E2", "b", "none"], sorted.Select(c => c.Name));
    }

    [Fact]
    public void TheFiles_AreCandidatesJsonAndDismissedJson_AndStartEmpty()
    {
        var store = Store();

        Assert.Equal("candidates.json", System.IO.Path.GetFileName(store.Documents.FilePath));
        Assert.Equal("dismissed.json", System.IO.Path.GetFileName(store.Dismissals.Documents.FilePath));
        Assert.Empty(store.Current.Candidates);
        Assert.Empty(store.Current.Probes);
        Assert.Empty(store.Dismissals.Current.Dismissed);
        Assert.Null(store.Current.LastScan);
        Assert.Equal((1, 1), (store.Current.Version, store.Dismissals.Current.Version));
    }

    public void Dispose() => _temp.Dispose();

    internal static CandidateRecord Candidate(string name, int addedDay) => new()
    {
        ItemId = Guid.NewGuid(),
        Type = "Movie",
        Name = name,
        File = new FileIdentity(@"C:\media\" + name + ".mkv", 1000, Now),
        AddedUtc = Now.AddDays(addedDay),
        FoundUtc = Now,
        Score = 3,
        AudioTracks = 3,
    };

    internal static CandidateStore NewStore(TempDirectory temp, TimeProvider? time = null)
        => new(
            temp.Combine("tracknames", CandidateStore.FileName),
            new DismissalStore(temp.Combine("tracknames", DismissalStore.FileName), new ListLogger(), time),
            new ListLogger(),
            time);

    private static ProbeRecord Probe(Guid itemId) => new() { ItemId = itemId, Outcome = ProbeOutcomes.Ok, ProbedUtc = Now };

    private static CandidateScanRecord Scan() => new() { StartedUtc = Now, FinishedUtc = Now, Outcome = CandidateScanRecord.Completed };

    private CandidateStore Store() => NewStore(_temp, _time);
}
