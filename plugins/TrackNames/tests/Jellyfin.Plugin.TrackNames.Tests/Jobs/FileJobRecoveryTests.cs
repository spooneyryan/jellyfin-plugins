using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The ways a file job can go wrong, over the fake MKVToolNix: a restore that can't write the file (and its tries
/// at later starts), a file gone, a job's state that can't be saved, a power cut that lost a state, a stop in the
/// middle of a restore, and settling a job that needs attention. Every job ends settled or needing attention; none leaves its
/// item busy or the queue stuck.
/// </summary>
public sealed class FileJobRecoveryTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly JobHarness _h = new();
    private FileStream? _held;
    private IDisposable? _blocked;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeMkvToolNix Fake => _h.Fake!;

    public void Dispose()
    {
        _held?.Dispose();
        _blocked?.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task ARestore_WhileAPlayerReadsTheFile_PutsItBack()
    {
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        Fake.ExitCode = 2;

        // Direct play opens the file as Jellyfin does: Read, sharing ReadWrite.
        Fake.OnWrite = path => _held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        await _held!.DisposeAsync();
        Assert.Equal(before, Sha(movie.Path));
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("asked")]
    public async Task ARestoreThatCantWriteTheFile_KeepsTheBackup_BlocksWrites_AndALaterTryPutsItBack(string how)
    {
        Blocks.SkipUnlessTheyHold();
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        Fake.ExitCode = 2;

        // Something else changes the file's head and keeps it open for writing through the job and its tries (on Linux,
        // where that doesn't stop another writer, the file's write permission is taken away instead).
        Fake.OnWrite = path =>
        {
            Scribble(path);
            _blocked = Blocks.Writes(path);
        };

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed), (done.State, done.Outcome));
        Assert.Contains("couldn't be written", done.Message, StringComparison.Ordinal);
        Assert.True(_h.JobRunner.HasBackup(done.Id));
        Assert.True(_h.Service.Get(done.Id).BackupKept);
        var refused = await Assert.ThrowsAsync<PluginException>(() => _h.Service.CheckStartAsync(movie, Ct));
        Assert.Equal(FileRefusals.NeedsAttention, refused.Code);
        Assert.Equal(FileRefusals.NeedsAttention, _h.Service.BackupKeptRefusal(movie)!.Code);
        _h.Service.ThrowIfBusy(movie.Id); // a name kept in Jellyfin is still fine
        _blocked!.Dispose();

        FileJob settled;
        if (how == "restart")
        {
            var runner = _h.NewRunner();
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            settled = runner.Find(done.Id)!;
            Assert.Contains("later start", settled.Message, StringComparison.Ordinal);
        }
        else
        {
            var dto = await _h.Service.RetryRestoreAsync(done.Id, Guid.Empty, Ct);
            Assert.False(dto.BackupKept);
            settled = _h.JobRunner.Find(done.Id)!;
            Assert.Contains("administrator", settled.Message, StringComparison.Ordinal);
        }

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (settled.State, settled.Outcome));
        Assert.Equal(before, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(done.Id)));
        var entries = await _h.Fixture.EntriesAsync();
        Assert.Equal([HistoryKinds.RestoreFailed, HistoryKinds.Restored], entries.Select(e => e.Kind));
        Assert.Equal(how == "asked" ? HistorySources.Manual : HistorySources.System, entries[^1].Source);
        await _h.Service.CheckStartAsync(movie, Ct);
    }

    [Fact]
    public async Task AJobThatNeedsAttention_IsTriedOncePerStart_AndRecordedOnce()
    {
        var movie = _h.AddMovie();
        var done = await RefusedRestoreAsync(movie);

        for (var i = 0; i < 3; i++)
        {
            var runner = _h.NewRunner();
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(FileJobState.NeedsAttention, runner.Find(done.Id)!.State);
            Assert.Null(runner.ActiveFor(movie.Id));
        }

        Assert.Single(await _h.Fixture.EntriesAsync(), e => e.Kind == HistoryKinds.RestoreFailed);
        Assert.True(MkvBackup.HasFiles(_h.Jobs.FolderOf(done.Id)));
    }

    [Fact]
    public async Task KeepingTheFile_DiscardsTheBackup_IsRecorded_AndLetsWritesThroughAgain()
    {
        var movie = _h.AddMovie();
        var done = await RefusedRestoreAsync(movie);
        var changed = Sha(movie.Path);

        var unknown = await Assert.ThrowsAsync<PluginException>(() => _h.Service.KeepFileAsync(Guid.NewGuid(), null, Ct));
        Assert.Equal(PluginErrorKind.NotFound, unknown.Kind);
        var kept = await _h.Service.KeepFileAsync(done.Id, Guid.Empty, Ct);

        Assert.Equal((nameof(FileJobState.Failed), FileJobOutcomes.BackupDiscarded, false), (kept.State, kept.Outcome, kept.BackupKept));
        Assert.Equal(changed, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(done.Id)));
        var entry = (await _h.Fixture.EntriesAsync()).Last();
        Assert.Equal((HistoryKinds.BackupDiscarded, HistorySources.Manual), (entry.Kind, entry.Source));
        Assert.False(entry.Undoable);
        await _h.Service.CheckStartAsync(movie, Ct);

        // Settled: neither action applies any more.
        var again = await Assert.ThrowsAsync<PluginException>(() => _h.Service.RetryRestoreAsync(done.Id, null, Ct));
        Assert.Equal(FileJobsService.NotNeedsAttention, again.Code);
        Assert.Equal(FileJobsService.NotNeedsAttention, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.KeepFileAsync(done.Id, null, Ct))).Code);
    }

    [Fact]
    public async Task AnInterruptedWrite_WhoseFileIsGone_NeedsAttention_AndLeavesTheItemFree()
    {
        var movie = _h.AddMovie();
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        File.Delete(movie.Path);

        for (var i = 0; i < 2; i++)
        {
            var runner = _h.NewRunner();
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var now = runner.Find(job.Id)!;
            Assert.Equal(FileJobState.NeedsAttention, now.State);
            Assert.Null(runner.ActiveFor(movie.Id));
        }

        Assert.Single(await _h.Fixture.EntriesAsync());
        Assert.True(MkvBackup.HasFiles(_h.Jobs.FolderOf(job.Id)));
    }

    [Fact]
    public async Task AStateThatCantBeSavedBeforeTheWrite_EndsTheJob_WithNothingWritten_AndTheNextJobRuns()
    {
        var movie = _h.AddMovie();
        var other = _h.AddMovie("Other");
        var before = Sha(movie.Path);
        var once = 0;

        // After the check's save: the job's file can't be replaced any more (a folder in the temporary file's way).
        Fake.OnProbe = () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                Directory.CreateDirectory(Path.Combine(Directory.EnumerateDirectories(_h.JobsFolder).Single(), FileJobStore.JobFile + ".tmp"));
            }
        };

        var first = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var second = await _h.WriteAsync(other, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Error), (first.State, first.Outcome));
        Assert.Contains("couldn't be saved", first.Message, StringComparison.Ordinal);
        Assert.Equal(before, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(first.Id)));
        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (second.State, second.Outcome));
        Assert.Equal(1, Fake.Writes);
        Assert.Null(_h.JobRunner.ActiveFor(movie.Id));
    }

    [Fact]
    public async Task AStateThatCantBeSavedAfterTheWrite_PutsTheFileBack_AndTheNextJobRuns()
    {
        // Each file its own tracks: the fake's model of the first file is put back by hand with its bytes.
        var files = new System.Collections.Concurrent.ConcurrentDictionary<string, List<FakeMkvToolNix.FakeTrack>>(StringComparer.OrdinalIgnoreCase);
        Fake.PerFile = path => files.GetOrAdd(path, _ => FakeMkvToolNix.Gladiator());
        var movie = _h.AddMovie();
        var other = _h.AddMovie("Other");
        var before = Sha(movie.Path);
        var once = 0;
        Fake.OnWrite = path =>
        {
            if (Interlocked.Exchange(ref once, 1) == 0)
            {
                Directory.CreateDirectory(Path.Combine(Directory.EnumerateDirectories(_h.JobsFolder).Single(), FileJobStore.JobFile + ".tmp"));
            }
        };

        var first = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var second = await _h.WriteAsync(other, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (first.State, first.Outcome));
        Assert.Equal(before, Sha(movie.Path));
        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (second.State, second.Outcome));
        files[movie.Path] = FakeMkvToolNix.Gladiator();

        // On the disk the first job's state is an earlier one; the next start puts it right without touching the file.
        Directory.Delete(Path.Combine(_h.Jobs.FolderOf(first.Id), FileJobStore.JobFile + ".tmp"));
        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(runner.Find(first.Id)!.IsFinished);
        Assert.Equal(before, Sha(movie.Path));
    }

    [Fact]
    public async Task AtStartup_AWriteThatLostAnotherTrack_IsPutBack()
    {
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        Fake.Audio(3).Name = Ridley;
        Fake.Audio(3).Flag = true;
        Fake.Tracks.RemoveAll(t => t.Type == "subtitles");
        Scribble(movie.Path);

        var done = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        Assert.Contains("tracks after the write", done.Message, StringComparison.Ordinal);
        Assert.Equal(original, Sha(movie.Path));
    }

    [Fact]
    public async Task AtStartup_AWriteWithoutTheTracksBefore_IsPutBack()
    {
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        _h.Jobs.Save(job with { TracksBefore = null, StreamsBefore = null });
        Fake.Audio(3).Name = Ridley;
        Fake.Audio(3).Flag = true;
        Scribble(movie.Path);

        var done = await RestartAsync(job.Id);

        Assert.Equal(FileJobOutcomes.Restored, done.Outcome);
        Assert.Equal(original, Sha(movie.Path));
    }

    [Fact]
    public async Task AtStartup_ACheckingJobWithABackup_AndAChangedFile_IsPutBack()
    {
        // Its Writing state lost (a power cut before the save was on the disk): the backup says what was there.
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = new FileJob { Id = Guid.NewGuid(), ItemId = movie.Id, ItemName = movie.Name, Path = movie.Path, CreatedUtc = DateTime.UtcNow, Tracks = [new FileJobTrack { AudioPosition = 3, Name = Ridley }] };
        MkvBackup.Take(movie.Path, _h.Jobs.FolderOf(job.Id));
        _h.Jobs.Save(job with { State = FileJobState.Checking });
        Scribble(movie.Path);

        var done = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored, true), (done.State, done.Outcome, done.Recovered));
        Assert.Equal(original, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(job.Id)));
    }

    [Fact]
    public async Task AtStartup_ACheckingJobWithABackup_AndTheSameFile_IsInterrupted_AndItsBackupGoes()
    {
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = new FileJob { Id = Guid.NewGuid(), ItemId = movie.Id, ItemName = movie.Name, Path = movie.Path, CreatedUtc = DateTime.UtcNow, Tracks = [new FileJobTrack { AudioPosition = 3, Name = Ridley }] };
        MkvBackup.Take(movie.Path, _h.Jobs.FolderOf(job.Id));
        _h.Jobs.Save(job with { State = FileJobState.Checking });

        var done = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Interrupted), (done.State, done.Outcome));
        Assert.Equal(original, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(job.Id)));
        Assert.Empty(await _h.Fixture.EntriesAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AtStartup_ARestoringJobWhoseBackupIsGone_Ends(bool fileChanged)
    {
        // A stop after the restore wrote the file and before its end was saved (or a backup deleted by hand).
        var movie = _h.AddMovie();
        var job = await InterruptedAsync(movie, FileJobState.Restoring);
        MkvBackup.Delete(_h.Jobs.FolderOf(job.Id));
        if (fileChanged)
        {
            Scribble(movie.Path);
        }

        // The harness's own runner starts here, so the service sees what its recovery did.
        _h.JobRunner.Start();
        await _h.JobRunner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var done = _h.JobRunner.Find(job.Id)!;

        Assert.True(done.IsFinished);
        Assert.Equal(fileChanged ? FileJobOutcomes.RestoreFailed : FileJobOutcomes.Restored, done.Outcome);
        Assert.Null(_h.JobRunner.ActiveFor(movie.Id));
        if (fileChanged)
        {
            Assert.Contains("backup is gone", done.Message, StringComparison.Ordinal);

            // Nothing to put back, so the file isn't held: only the job waits to be settled.
            Assert.Null(_h.JobRunner.HoldingBackupFor(movie.Path));
            await _h.Service.CheckStartAsync(movie, Ct);
            Assert.Equal(FileJobsService.NoBackup, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.RetryRestoreAsync(done.Id, null, Ct))).Code);
        }
    }

    [Fact]
    public async Task AtStartup_ARestoreStoppedHalfway_IsDoneAgain()
    {
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = await InterruptedAsync(movie, FileJobState.Restoring);
        Scribble(movie.Path);
        Assert.Throws<IOException>(() => MkvBackup.Restore(movie.Path, _h.Jobs.FolderOf(job.Id), job.Backup!, stopAfter: 100));
        Assert.NotEqual(original, Sha(movie.Path));

        var done = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        Assert.Equal(original, Sha(movie.Path));
    }

    [Fact]
    public async Task AtStartup_AWrittenJobWithItsBackupLeft_LetsTheBackupGo_AndEnds()
    {
        var movie = _h.AddMovie();
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var written = Sha(movie.Path);
        MkvBackup.Take(movie.Path, _h.Jobs.FolderOf(done.Id));
        _h.Jobs.Save(done with { State = FileJobState.Recording, Outcome = null, FinishedUtc = null });

        var again = await RestartAsync(done.Id);

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (again.State, again.Outcome));
        Assert.Equal(written, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(done.Id)));
    }

    [Fact]
    public async Task TheWritingState_IsOnTheDisk_WithTheTracksBefore_BeforeMkvpropeditStarts()
    {
        var movie = _h.AddMovie();
        FileJob? seen = null;
        var infoThere = false;
        Fake.OnWrite = _ =>
        {
            seen = new FileJobStore(_h.JobsFolder, new Kit.TestSupport.Logging.ListLogger()).All().Single();
            infoThere = File.Exists(Path.Combine(_h.Jobs.FolderOf(seen.Id), MkvBackup.InfoFile));
        };

        await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal(FileJobState.Writing, seen!.State);
        Assert.NotNull(seen.Backup);
        Assert.Equal(5, seen.TracksBefore!.Tracks.Count);
        Assert.Equal("ENG - DOLBY", seen.TracksBefore.AudioTracks[2].Name);
        Assert.Equal(5, seen.StreamsBefore!.Streams.Count);
        Assert.True(infoThere);
        Assert.Empty(Directory.EnumerateFiles(_h.Jobs.FolderOf(seen.Id), "*.tmp"));
    }

    [Fact]
    public async Task AnotherKind_ClearsTheCommentaryFlag_WithTheSettingOn_AndNoKindLeavesIt()
    {
        var movie = _h.AddMovie();
        Fake.Audio(3).Flag = true;
        _h.Settings.SetCommentaryFlag = true;

        await _h.WriteAsync(movie, (3, "Renamed only", null));
        Assert.True(Fake.Audio(3).Flag);
        await _h.WriteAsync(movie, (3, "Music only", "isolated-score"));

        Assert.False(Fake.Audio(3).Flag);
        var edit = Fake.Runs.Last(r => r.Program.Contains("mkvpropedit", StringComparison.Ordinal)).Arguments;
        Assert.Equal(["--set", "name=Music only", "--set", "flag-commentary=0"], edit.TakeLast(4));
    }

    [Fact]
    public async Task AnItemsSecondWrite_IsRefused_WhileItsFirstIsQueued()
    {
        var movie = _h.AddMovie();
        Fake.OnWrite = _ => Thread.Sleep(300);

        var first = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, "commentary")], Guid.Empty);
        var second = Assert.Throws<PluginException>(() => _h.Service.StartWrite(movie, [new TrackNameChange(2, "Main", null)], Guid.Empty));

        Assert.Equal(FileRefusals.JobRunning, second.Code);
        Assert.Equal(FileJobOutcomes.Written, (await _h.EndedAsync(first.Id)).Outcome);
    }

    [Fact]
    public async Task TheUpdater_SetsTheTitles_AndTheItemsFile_WithoutARefresh()
    {
        var movie = _h.AddMovie();
        var updater = new ItemUpdater(new StreamRows(_h.Fixture.Repository), _h.Fixture.Locks, () => _h.Fixture.Library.Object);
        var titlesBefore = _h.Fixture.Titles(movie.Id);
        var written = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        await updater.ShowAsync(movie, new Dictionary<int, string?> { [3] = Ridley, [9] = "No such track" }, null, Ct);
        Assert.Equal(new[] { titlesBefore[0], titlesBefore[1], Ridley }, _h.Fixture.Titles(movie.Id));
        _h.Fixture.Library.Verify(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);

        await updater.ShowAsync(movie, new Dictionary<int, string?> { [3] = null }, new Jellyfin.Plugin.TrackNames.Tracks.FileIdentity(movie.Path, 1234, written), Ct);
        Assert.Equal(new[] { titlesBefore[0], titlesBefore[1], null }, _h.Fixture.Titles(movie.Id));
        Assert.Equal((written, 1234L), (movie.DateModified, movie.Size!.Value));
        _h.Fixture.Library.Verify(l => l.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.None, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // As mkvpropedit leaves a file: its head rewritten and a little added at the end.
    private static void Scribble(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        file.Position = 300;
        file.Write(new byte[] { 1, 2, 3, 4 });
        file.Position = file.Length;
        file.Write(new byte[700]);
    }

    // A write whose restore is refused: something changed the file's clusters during it.
    private async Task<FileJob> RefusedRestoreAsync(Movie movie)
    {
        Fake.ExitCode = 2;
        Fake.OnWrite = path =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            file.Position = 10_000;
            file.Write(new byte[64]);
        };
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        Fake.ExitCode = 0;
        Fake.OnWrite = null;
        Assert.Equal(FileJobState.NeedsAttention, done.State);
        return done;
    }

    private async Task<FileJob> RestartAsync(Guid jobId)
    {
        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return runner.Find(jobId)!;
    }

    private async Task<FileJob> InterruptedAsync(Movie movie, FileJobState state)
    {
        var tracks = (await _h.Tools.IdentifyAsync(_h.Settings.MkvToolNixFolder!, movie.Path, Ct)).Tracks;
        var streams = (await _h.Tools.ProbeAsync(movie.Path, Ct)).Streams;
        var job = new FileJob
        {
            Id = Guid.NewGuid(),
            ItemId = movie.Id,
            ItemName = movie.Name,
            Path = movie.Path,
            CreatedUtc = DateTime.UtcNow,
            Tracks = [new FileJobTrack { AudioPosition = 3, Name = Ridley, Kind = "commentary", Flag = FlagChange.Set, Uid = "4004", OldName = "ENG - DOLBY", ShownBefore = "ENG - DOLBY" }]
        };
        var backup = MkvBackup.Take(movie.Path, _h.Jobs.FolderOf(job.Id));
        return _h.Jobs.Save(job with { State = state, Backup = backup, StartedUtc = job.CreatedUtc, TracksBefore = tracks, StreamsBefore = streams });
    }
}
