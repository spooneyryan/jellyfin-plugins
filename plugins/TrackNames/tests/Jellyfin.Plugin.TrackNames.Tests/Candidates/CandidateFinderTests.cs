using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Streams;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// The scan: only files with candidate tracks are kept and probed, unchanged files aren't probed twice, dismissals are
/// never read again and win over a scan that was running, a cancelled scan keeps the earlier list.
/// </summary>
public sealed class CandidateFinderTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new(Now);
    private readonly FakeLibrary _library = new();
    private readonly Dictionary<Guid, MediaStream[]> _rows = [];
    private readonly FakeProbe _probe = new();
    private readonly ListLogger<CandidateFinder> _logger = new();
    private readonly Mock<IMediaStreamRepository> _repository;
    private CandidateStore _store;

    public CandidateFinderTests()
    {
        _repository = Repository(_rows);
        _store = CandidateStoreTests.NewStore(_temp, _time);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StorePath => _temp.Combine("tracknames", CandidateStore.FileName);

    [Fact]
    public async Task Scan_KeepsOnlyTheFilesWithCandidateTracks_AndProbesOnlyThose()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        Add(Movie("One track"), Video(0), Audio(1, null, "truehd", 8, isDefault: true));
        Add(Movie("Named"), Video(0), Audio(1, null, "truehd", 8, isDefault: true), Audio(2, "Commentary with Ridley Scott"));
        Add(Movie("No audio"), Video(0));
        _probe.Answer = (_, _) => new ProbeResult(ProbeOutcomes.Ok, new FileFlags([2], []), null);

        var scan = await Finder().RunAsync(null, Ct);

        var candidate = Assert.Single(_store.Current.Candidates);
        Assert.Equal(gladiator.Id, candidate.ItemId);
        Assert.Equal([(gladiator.Path, 3)], _probe.Calls);
        Assert.Equal([2, 3], candidate.Tracks.Select(t => t.AudioPosition));
        Assert.Equal(TrackKinds.Commentary, candidate.Tracks[0].Kind);
        Assert.Contains(candidate.Tracks[0].Reasons, r => r.Code == CandidateReasons.CommentFlag);
        Assert.Null(candidate.Tracks[1].Kind);
        Assert.Equal(candidate.Tracks[0].Score, candidate.Score);
        Assert.True(candidate.Tracks[0].Score > candidate.Tracks[1].Score);
        Assert.Equal("ENG - DOLBY", candidate.Tracks[0].Title);
        Assert.Equal(3, candidate.AudioTracks);
        Assert.Equal(new FileIdentity(gladiator.Path, gladiator.Size, Written), candidate.File);
        Assert.Equal(9_300_000, candidate.DurationMs);
        Assert.Equal(Now, candidate.FoundUtc);
        Assert.Equal(ProbeOutcomes.Ok, candidate.Probe!.Outcome);
        Assert.Equal(CandidateScanRecord.Completed, scan.Outcome);
        Assert.Equal((4, 6, 1, 2, 1, 0), (scan.Files, scan.Tracks, scan.Candidates, scan.CandidateTracks, scan.Probed, scan.ProbesReused));
        Assert.Equal(scan, _store.Current.LastScan);
        Assert.Single(_logger.At(Microsoft.Extensions.Logging.LogLevel.Information));
    }

    [Fact]
    public async Task Rescan_ReusesTheProbe_OfAnUnchangedFile_AndProbesAReplacedOne()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        var alien = Add(Movie("Alien"), Gladiator());
        await Finder().RunAsync(null, Ct);
        Assert.Equal(2, _probe.Calls.Count);

        alien.Size += 1;
        var scan = await Finder().RunAsync(null, Ct);

        Assert.Equal(3, _probe.Calls.Count);
        Assert.Equal(alien.Path, _probe.Calls.Last().Path);
        Assert.Equal((1, 1), (scan.Probed, scan.ProbesReused));
        Assert.Equal(alien.Size, _store.Current.Candidates.Single(c => c.ItemId == alien.Id).Probe!.File!.Size);
        Assert.Equal(gladiator.Size, _store.Current.Candidates.Single(c => c.ItemId == gladiator.Id).Probe!.File!.Size);
    }

    [Fact]
    public async Task Rescan_ProbesAMovedFileAgain_EvenOfTheSameSizeAndTime()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        await Finder().RunAsync(null, Ct);

        gladiator.Path = @"C:\media\Moved\Gladiator.mkv";
        var scan = await Finder().RunAsync(null, Ct);

        Assert.Equal([gladiator.Path], _probe.Calls.Skip(1).Select(c => c.Path));
        Assert.Equal((1, 0), (scan.Probed, scan.ProbesReused));
        Assert.Equal(gladiator.Path, Assert.Single(_store.Current.Candidates).Probe!.File!.Path);
    }

    [Fact]
    public async Task ADub_IsProbedButNotListed_AndItsProbeIsKeptForTheNextScan()
    {
        // Japanese first, an English dub named "English": its name looks unnamed, so the file is probed for a flag.
        var dub = Add(Movie("Dub"), Video(0), Audio(1, null, "aac", 2, "jpn", 256_000, isDefault: true), Audio(2, "English", "aac", 2, "eng", 256_000));

        var first = await Finder().RunAsync(null, Ct);
        var second = await Finder().RunAsync(null, Ct);

        Assert.Empty(_store.Current.Candidates);
        Assert.Equal([dub.Path], _probe.Calls.Select(c => c.Path));
        Assert.Equal((1, 0, 0), (first.Probed, first.ProbesReused, first.Candidates));
        Assert.Equal((0, 1), (second.Probed, second.ProbesReused));
        Assert.Equal(dub.Id, Assert.Single(_store.Current.Probes).ItemId);
    }

    [Fact]
    public async Task AnotherLanguagesTrack_FlaggedAsACommentary_IsListed()
    {
        var film = Add(Movie("Seven Samurai"), Video(0), Audio(1, null, "flac", 1, "jpn", 900_000, isDefault: true), Audio(2, "English", "ac3", 2, "eng", 192_000));
        _probe.Answer = (_, _) => new ProbeResult(ProbeOutcomes.Ok, new FileFlags([2], []), null);

        await Finder().RunAsync(null, Ct);

        var track = Assert.Single(Assert.Single(_store.Current.Candidates).Tracks);
        Assert.Equal((2, TrackKinds.Commentary), (track.AudioPosition, track.Kind));
        Assert.Equal(film.Id, _store.Current.Candidates[0].ItemId);
    }

    [Fact]
    public async Task ACompatibilityCore_BehindTrueHd_IsNeverListed()
    {
        Add(Movie("Core"), Video(0), Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true), Audio(2, "AC3 5.1", "ac3", 6, "eng", 640_000));

        var scan = await Finder().RunAsync(null, Ct);

        Assert.Empty(_store.Current.Candidates);
        Assert.Equal(1, scan.Probed);
    }

    [Fact]
    public async Task AProbeWithoutFlags_ListsTheCandidateAnyway_AndIsTriedAgainNextScan()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        _probe.Answer = (_, _) => new ProbeResult(ProbeOutcomes.TimedOut, null, "ffprobe took too long.");

        var first = await Finder().RunAsync(null, Ct);
        var second = await Finder().RunAsync(null, Ct);

        Assert.Equal(2, _probe.Calls.Count);
        Assert.Equal((1, 1), (second.Probed, second.ProbesWithoutFlags));
        var candidate = Assert.Single(_store.Current.Candidates);
        Assert.Equal(ProbeOutcomes.TimedOut, candidate.Probe!.Outcome);
        Assert.All(candidate.Tracks, t => Assert.DoesNotContain(t.Reasons, r => r.Code == CandidateReasons.CommentFlag));
        Assert.Equal(1, first.ProbesWithoutFlags);
        Assert.Equal(gladiator.Id, candidate.ItemId);
    }

    [Fact]
    public async Task ADismissedItem_IsNeverReadAgain()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        var alien = Add(Movie("Alien"), Gladiator());
        await Finder().RunAsync(null, Ct);
        await _store.DismissAsync(gladiator.Id, null, Ct);
        _repository.Invocations.Clear();

        var scan = await Finder().RunAsync(null, Ct);

        Assert.Equal([alien.Id], _store.Current.Candidates.Select(c => c.ItemId));
        Assert.Equal(1, scan.Dismissed);
        Assert.Equal(1, scan.Files);
        _repository.Verify(r => r.GetMediaStreams(It.Is<MediaStreamQuery>(q => q.ItemId == gladiator.Id)), Times.Never);
    }

    [Fact]
    public async Task ADismissalMadeDuringTheScan_Wins()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        await Finder().RunAsync(null, Ct);
        gladiator.Size += 1;
        _probe.Before = async () => await _store.DismissAsync(gladiator.Id, null, Ct);

        await Finder().RunAsync(null, Ct);

        Assert.Empty(_store.Current.Candidates);
        Assert.Equal([gladiator.Id], _store.Dismissals.Current.Dismissed.Select(d => d.ItemId));
    }

    [Fact]
    public async Task ACancelledScan_KeepsTheEarlierCandidates_AndSaysSo()
    {
        var gladiator = Add(Movie("Gladiator"), Gladiator());
        await Finder().RunAsync(null, Ct);
        var earlier = _store.Current.Candidates;
        gladiator.Size += 1;
        Add(Movie("Alien"), Gladiator());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _probe.Before = () => cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Finder().RunAsync(null, cancel.Token));

        Assert.Equal(earlier, _store.Current.Candidates);
        Assert.Equal(CandidateScanRecord.Cancelled, _store.Current.LastScan!.Outcome);
        Assert.Equal(2, _store.Current.LastScan.Files);
    }

    [Fact]
    public async Task AScanCancelledBeforeItStarts_ReadsAndWritesNothing()
    {
        Add(Movie("Gladiator"), Gladiator());
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Finder().RunAsync(null, cancel.Token));

        Assert.Empty(_probe.Calls);
        Assert.Equal(0, _library.IdReads);
        Assert.Null(_store.Current.LastScan);
    }

    [Fact]
    public async Task AnItemThatCantBeRead_IsCounted_AndTheScanGoesOn()
    {
        var broken = Add(Movie("Broken"), Gladiator());
        var alien = Add(Movie("Alien"), Gladiator());
        _repository.Setup(r => r.GetMediaStreams(It.Is<MediaStreamQuery>(q => q.ItemId == broken.Id))).Throws(new InvalidOperationException("database is locked"));

        var scan = await Finder().RunAsync(null, Ct);

        Assert.Equal(1, scan.ReadErrors);
        Assert.Equal([alien.Id], _store.Current.Candidates.Select(c => c.ItemId));
    }

    [Fact]
    public async Task ALibraryThatFails_FailsTheScan_KeepingTheEarlierCandidates()
    {
        Add(Movie("Gladiator"), Gladiator());
        await Finder().RunAsync(null, Ct);
        _library.Fail = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Finder().RunAsync(null, Ct));

        Assert.Single(_store.Current.Candidates);
        Assert.Equal(CandidateScanRecord.Failed, _store.Current.LastScan!.Outcome);
        Assert.Equal("The library is gone.", _store.Current.LastScan.Error);
    }

    [Fact]
    public async Task TheLibrary_IsReadInChunks_AndProgressEndsAt100()
    {
        for (var i = 0; i < 1200; i++)
        {
            Add(Movie("Movie " + i), Video(0), Audio(1, null, "truehd", 8, isDefault: true));
        }

        Add(Movie("Gladiator"), Gladiator());
        var progress = new ListProgress();

        var scan = await Finder().RunAsync(progress, Ct);

        Assert.Equal([500, 500, 201], _library.Chunks);
        Assert.Equal(1201, scan.Files);
        Assert.Equal([70.0 / 3, 140.0 / 3, 70], progress.Values.Take(3));
        Assert.Equal(100, progress.Values.Last());
        Assert.All(progress.Values, v => Assert.InRange(v, 0, 100));
        Assert.Equal(progress.Values.Order(), progress.Values);
    }

    [Fact]
    public async Task ASecondScan_WhileOneRuns_Is409()
    {
        Add(Movie("Gladiator"), Gladiator());
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        _probe.Before = () =>
        {
            started.TrySetResult();
            return release.Task;
        };
        using var finder = Finder();
        var first = finder.RunAsync(null, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(finder.IsRunning);
        var error = await Assert.ThrowsAsync<PluginException>(() => finder.RunAsync(null, Ct));
        Assert.Equal(PluginErrorKind.Conflict, error.Kind);

        release.SetResult();
        await first;
        Assert.False(finder.IsRunning);
    }

    [Fact]
    public async Task AStoreThatCantBeRead_StopsTheScan_BeforeAnythingIsRead()
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StorePath)!);
        await System.IO.File.WriteAllTextAsync(StorePath, "{ not json", Ct);
        _store = CandidateStoreTests.NewStore(_temp, _time);
        Add(Movie("Gladiator"), Gladiator());

        var error = await Assert.ThrowsAsync<PluginException>(() => Finder().RunAsync(null, Ct));

        Assert.Equal(PluginErrorKind.Unavailable, error.Kind);
        Assert.Equal(0, _library.IdReads);
        Assert.Equal("{ not json", await System.IO.File.ReadAllTextAsync(StorePath, Ct));
    }

    [Fact]
    public void Describe_AnEpisodeVersion_NamesItsSeries_AndItsPrimaryVersion()
    {
        var primary = Guid.NewGuid();
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            SeriesName = "The Show",
            ParentIndexNumber = 1,
            IndexNumber = 2,
            Path = @"C:\media\The Show\Season 1\The Show S01E02 - 1080p.mkv",
            Size = 1000,
            DateModified = Written,
            DateCreated = Written,
            PrimaryVersionId = primary,
            Container = "mkv"
        };

        var record = CandidateFinder.Describe(episode);

        Assert.Equal(("Episode", "Pilot", "The Show", 1, 2), (record.Type, record.Name, record.SeriesName, record.SeasonNumber, record.EpisodeNumber));
        Assert.Equal(primary, record.PrimaryItemId);
        Assert.Equal(Written, record.AddedUtc);
        Assert.Null(record.DurationMs);
        Assert.Null(CandidateFinder.Describe(Movie("Gladiator")).PrimaryItemId);
    }

    public void Dispose() => _temp.Dispose();

    private T Add<T>(T video, params MediaStream[] rows)
        where T : Video
    {
        _library.Items.Add(video);
        _rows[video.Id] = rows;
        return video;
    }

    private CandidateFinder Finder()
    {
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(new PluginConfiguration());
        return new CandidateFinder(_library, new TrackReader(_repository.Object, NoStoredNames.Instance), _probe, _store, configuration.Object, _logger, _time);
    }

    private sealed class FakeLibrary : ICandidateLibrary
    {
        public List<Video> Items { get; } = [];

        public List<int> Chunks { get; } = [];

        public int IdReads { get; private set; }

        public bool Fail { get; set; }

        public IReadOnlyList<Guid> VideoIds(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IdReads++;
            return Fail ? throw new InvalidOperationException("The library is gone.") : Items.Select(i => i.Id).ToList();
        }

        public IReadOnlyList<Video> Videos(IReadOnlyList<Guid> ids)
        {
            Chunks.Add(ids.Count);
            return Items.Where(i => ids.Contains(i.Id)).ToList();
        }
    }

    private sealed class FakeProbe : IDispositionProbe
    {
        private readonly ConcurrentQueue<(string? Path, int Expected)> _calls = new();

        public Func<string?, int, ProbeResult> Answer { get; set; } = (_, _) => new ProbeResult(ProbeOutcomes.Ok, FileFlags.None, null);

        public Func<Task>? Before { get; set; }

        public List<(string? Path, int Expected)> Calls => [.. _calls];

        public async Task<ProbeResult> ProbeAsync(string? path, int expectedAudioTracks, CancellationToken cancellationToken)
        {
            _calls.Enqueue((path, expectedAudioTracks));
            if (Before is { } before)
            {
                await before();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Answer(path, expectedAudioTracks);
        }
    }

    private sealed class ListProgress : IProgress<double>
    {
        private readonly List<double> _values = [];

        public List<double> Values
        {
            get
            {
                lock (_values)
                {
                    return [.. _values];
                }
            }
        }

        public void Report(double value)
        {
            lock (_values)
            {
                _values.Add(value);
            }
        }
    }
}
