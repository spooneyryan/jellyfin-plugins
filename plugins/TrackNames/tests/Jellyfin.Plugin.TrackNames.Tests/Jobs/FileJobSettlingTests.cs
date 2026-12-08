using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// How a file job settles once its write checked out, or once its file was put back: a checked write is never put back
/// (by a start or by an administrator), only recorded; a restored file isn't a changed file for Jellyfin; an older write
/// finished at a later start doesn't show its names over a later write's; Jellyfin's own save of the item doesn't wait on
/// the item's lock; a job ended again at a later start leaves one history line; and the restore at its byte boundaries,
/// and across a real kill of the process (the two <c>KillHost</c> phases, run only by an outside script that sets
/// <c>TR_KILLHOST_DIR</c> and kills the test host while the restore runs).
/// </summary>
public sealed class FileJobSettlingTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly JobHarness _h = new();
    private readonly TempDirectory _temp = new();
    private readonly ITestOutputHelper _output;
    private readonly List<IDisposable> _held = [];
    private readonly List<FileJobRunner> _runners = [];

    public FileJobSettlingTests(ITestOutputHelper output) => _output = output;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeMkvToolNix Fake => _h.Fake!;

    public void Dispose()
    {
        Release();
        foreach (var runner in _runners)
        {
            runner.Dispose();
        }

        _h.Dispose();
        _temp.Dispose();
    }

    // A write that checked out (Recording on the disk: the stop came before its backup went), whose leftover backup
    // couldn't be deleted (an indexer holding it on Windows; on Linux, where an open file can be deleted, a folder that
    // can't be written) and whose recording failed at the start (the library lookup threw): it needs attention, but its
    // backup is never put back, by the next start or by an administrator.
    [Fact]
    public async Task AVerifiedWrite_WhoseRecordingFailed_IsNeverPutBack_ByAStartOrAnAdministrator()
    {
        var movie = _h.AddMovie();
        var (job, written) = await WrittenNotRecordedAsync(movie, holdBackup: true);
        var folder = _h.Jobs.FolderOf(job.Id);
        var runner = _runners[^1];
        var service = ServiceFor(runner);
        var first = runner.Find(job.Id)!;

        Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.Error), (first.State, first.Outcome));
        Assert.DoesNotContain("backup is kept", first.Message, StringComparison.Ordinal);
        Assert.Contains("never undone", first.Message, StringComparison.Ordinal);
        Assert.True(MkvBackup.HasFiles(folder));
        Assert.Equal(written, Sha(movie.Path));

        // What the History tab sees: the names in the file, no backup to put back, and no other write held off.
        var dto = service.List(movie.Id).Single();
        Assert.Equal((true, false), (dto.Written, dto.BackupKept));
        Assert.Null(runner.HoldingBackupFor(movie.Path));
        Assert.Null(await runner.RetryRestoreAsync(job.Id, null, Ct));
        Assert.Equal(FileJobsService.NamesInFile, (await Assert.ThrowsAsync<PluginException>(() => service.RetryRestoreAsync(job.Id, null, Ct))).Code);
        Assert.Equal(written, Sha(movie.Path));

        // The next start records it, and the leftover backup goes.
        Release();
        _h.Fixture.LibraryFails = null;
        var second = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (second.State, second.Outcome));
        Assert.Equal(written, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(folder));
        Assert.Equal(Ridley, _h.Fixture.Titles(movie.Id)[2]);
    }

    [Fact]
    public async Task FinishRecording_RecordsAWriteThatNeedsAttention_AndRefusesAJobThatWasntWritten()
    {
        // A job whose restore failed has no write to record.
        var other = _h.AddMovie("Other");
        var failed = await RefusedRestoreAsync(other);
        Assert.Equal(FileJobsService.NotWritten, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.FinishRecordingAsync(failed.Id, Ct))).Code);
        Release();

        var movie = _h.AddMovie();
        var (job, written) = await WrittenNotRecordedAsync(movie, holdBackup: false);
        var service = ServiceFor(_runners[^1]);
        _h.Fixture.LibraryFails = null;

        var done = await service.FinishRecordingAsync(job.Id, Ct);

        Assert.Equal((nameof(FileJobState.Done), FileJobOutcomes.Written, true), (done.State, done.Outcome, done.Written));
        Assert.Equal(written, Sha(movie.Path));
        Assert.Contains(await _h.Fixture.EntriesAsync(), e => e.Kind == HistoryKinds.Rename && e.FileWrite?.JobId == job.Id);
        Assert.Equal(FileJobsService.NotNeedsAttention, (await Assert.ThrowsAsync<PluginException>(() => service.FinishRecordingAsync(job.Id, Ct))).Code);
        Assert.Equal(PluginErrorKind.NotFound, (await Assert.ThrowsAsync<PluginException>(() => service.FinishRecordingAsync(Guid.NewGuid(), Ct))).Kind);
    }

    // Keep on a job whose names are in the file records the write as written (not as a discarded backup); when even that
    // fails, the job ends all the same, its names in the file.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_OnAWrittenJob_RecordsTheWrite_AndEndsIt(bool libraryStillFails)
    {
        var movie = _h.AddMovie();
        var (job, written) = await WrittenNotRecordedAsync(movie, holdBackup: false);
        var service = ServiceFor(_runners[^1]);
        _h.Fixture.LibraryFails = libraryStillFails ? new InvalidOperationException("The database is busy.") : null;

        var kept = await service.KeepFileAsync(job.Id, Guid.Empty, Ct);

        Assert.Equal(written, Sha(movie.Path));
        Assert.False(MkvBackup.HasFiles(_h.Jobs.FolderOf(job.Id)));
        Assert.True(kept.Written);
        var entries = await _h.Fixture.EntriesAsync();
        if (libraryStillFails)
        {
            Assert.Equal((nameof(FileJobState.Done), FileJobOutcomes.WrittenNotShownYet), (kept.State, kept.Outcome));
            Assert.Single(entries, e => e.Kind == HistoryKinds.BackupDiscarded && e.Source == HistorySources.Manual);
        }
        else
        {
            Assert.Equal((nameof(FileJobState.Done), FileJobOutcomes.Written), (kept.State, kept.Outcome));
            Assert.Contains(entries, e => e.Kind == HistoryKinds.Rename && e.FileWrite?.JobId == job.Id);
            Assert.DoesNotContain(entries, e => e.Kind == HistoryKinds.BackupDiscarded);
        }
    }

    [Fact]
    public async Task AJobThatNeedsAttention_WithItsNamesInTheFile_IsRecordedAtTheNextStart()
    {
        var movie = _h.AddMovie();
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        _h.Jobs.Save(done with { State = FileJobState.NeedsAttention, Outcome = FileJobOutcomes.Error, Message = "The names are in the file, but Track Names failed afterwards" });

        var settled = await RestartAsync(done.Id);

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (settled.State, settled.Outcome));
    }

    // A restored file is byte for byte as before, with a new last-write time (never set back: a backup program that
    // copied the half-written file must see it changed again); Jellyfin's DateModified takes that time, so it doesn't
    // see a changed file. For a restore right after the write, at a start, and asked for by an administrator.
    [Theory]
    [InlineData("now")]
    [InlineData("startup")]
    [InlineData("asked")]
    public async Task ARestoredWrite_LeavesTheFileUnchanged_ForJellyfin(string when)
    {
        var movie = _h.AddMovie();
        var old = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(movie.Path, old);
        JobHarness.UpdateFromDisk(movie);
        var before = Sha(movie.Path);
        FileJob done;
        switch (when)
        {
            case "now":
                Fake.ExitCode = 2;
                done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
                break;
            case "startup":
                var job = await InterruptedAsync(movie, FileJobState.Writing);
                await _h.Tools.EditAsync(_h.Settings.MkvToolNixFolder!, movie.Path, [new MkvEdit("4004", "Not what was asked", FlagChange.Keep)]);
                done = await RestartAsync(job.Id);
                break;
            default:
                var failed = await RefusedRestoreAsync(movie);
                Release();
                await _h.Service.RetryRestoreAsync(failed.Id, Guid.Empty, Ct);
                done = _h.JobRunner.Find(failed.Id)!;
                break;
        }

        Assert.Equal(FileJobOutcomes.Restored, done.Outcome);
        Assert.Equal(before, Sha(movie.Path));
        var now = File.GetLastWriteTimeUtc(movie.Path);
        _output.WriteLine($"{when}: item DateModified {movie.DateModified:o}, file {now:o}");
        Assert.NotEqual(old, now);
        Assert.False(movie.HasChanged(now), "Jellyfin sees the restored file as changed");
        Assert.Equal(new FileInfo(movie.Path).Length, movie.Size);
    }

    [Fact]
    public async Task ARestore_ForAnItemNoLongerInTheLibrary_StillEnds()
    {
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        await _h.Tools.EditAsync(_h.Settings.MkvToolNixFolder!, movie.Path, [new MkvEdit("4004", "Not what was asked", FlagChange.Keep)]);
        _h.Fixture.Remove(movie.Id);

        var done = await RestartAsync(job.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        Assert.Equal(before, Sha(movie.Path));
    }

    // Jellyfin raises ItemUpdated inside UpdateItemAsync (12.4), and the applier's handler takes the item's lock, here
    // with something to check (another track's kept name): the updater has let the lock go by then.
    [Fact]
    public async Task AWriteOnAnItemWithAKeptName_DoesntWaitOnItsOwnLock()
    {
        var movie = _h.AddMovie();
        await _h.Fixture.RenameAsync(movie, (2, "Main"));
        _h.Fixture.Library
            .Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Callback((BaseItem item, BaseItem _, ItemUpdateType _, CancellationToken _) => _h.Fixture.Applier.OnItemUpdated(item))
            .Returns(Task.CompletedTask);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        watch.Stop();
        _output.WriteLine($"{done.State}/{done.Outcome} in {watch.Elapsed.TotalSeconds:F1} s");

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the write took {watch.Elapsed.TotalSeconds:F1} s");
        Assert.Equal("Main", _h.Fixture.Titles(movie.Id)[1]);
        Assert.Equal(Ridley, _h.Fixture.Titles(movie.Id)[2]);
    }

    // A write A whose end couldn't be saved (job.json stays at Refreshing: the plugin's disk full for a moment), then a
    // later write B into the same track: the next start finishes A, without A's names or A's file time over B's.
    [Fact]
    public async Task ALaterStart_DoesntShowAnOlderWritesNamesOverALaterWrite()
    {
        var movie = _h.AddMovie();
        Guid? block = null;
        var updater = new BlockingUpdater(new ItemUpdater(new StreamRows(_h.Fixture.Repository), _h.Fixture.Locks, () => _h.Fixture.Library.Object), () => block, _h.Jobs);
        using (var runner = new FileJobRunner(_h.Jobs, _h.Check, _h.Locator, _h.Tools, _h.Watcher, updater, _h.Recorder, _h.Fixture.Store, new StreamRows(_h.Fixture.Repository), _h.Fixture.History, () => _h.Fixture.Library.Object, new ListLogger(), TimeProvider.System) { RestoreDelay = TimeSpan.FromMilliseconds(50) })
        {
            var service = ServiceFor(runner);
            await service.CheckStartAsync(movie, Ct);
            var a = service.StartWrite(movie, [new TrackNameChange(3, "Name A", null)], Guid.Empty);
            block = a.Id;
            var aDone = await runner.WaitAsync(a.Id, j => j.IsFinished, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            block = null;
            Directory.Delete(Path.Combine(_h.Jobs.FolderOf(a.Id), FileJobStore.JobFile + ".tmp"));
            Assert.Equal(FileJobOutcomes.Written, aDone.Outcome);
            Assert.Equal(FileJobState.Refreshing, new FileJobStore(_h.JobsFolder, new ListLogger()).Find(a.Id)!.State);

            await Task.Delay(1500, Ct);
            await service.CheckStartAsync(movie, Ct);
            var b = service.StartWrite(movie, [new TrackNameChange(3, "Name B", null)], Guid.Empty);
            var bDone = await runner.WaitAsync(b.Id, j => j.IsFinished, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(FileJobOutcomes.Written, bDone.Outcome);
            Assert.Equal("Name B", _h.Fixture.Titles(movie.Id)[2]);
        }

        var again = await StartAgainAsync();
        var aAgain = again.Jobs.All().Single(j => j.Tracks[0].Name == "Name A");
        _output.WriteLine($"after the start: {aAgain.State}/{aAgain.Outcome}; row title {_h.Fixture.Titles(movie.Id)[2]}, DateModified {movie.DateModified:o}, file {File.GetLastWriteTimeUtc(movie.Path):o}");

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Superseded), (aAgain.State, aAgain.Outcome));
        Assert.Equal("Name B", _h.Fixture.Titles(movie.Id)[2]);
        Assert.False(movie.HasChanged(File.GetLastWriteTimeUtc(movie.Path)));
        Assert.Single(await _h.Fixture.EntriesAsync(), e => e.FileWrite?.JobId == aAgain.Id);
    }

    // A restore whose end can't be saved (job.json can't be replaced) after its backup went: the next start ends the
    // job again, and the history still has one line for it.
    [Fact]
    public async Task ARestoreEndedAgainAtTheNextStart_LeavesOneHistoryLine()
    {
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        Fake.ExitCode = 2;
        string? blocked = null;
        Fake.OnWrite = _ =>
        {
            blocked = Path.Combine(_h.Jobs.FolderOf(_h.JobRunner.ActiveFor(movie.Id)!.Id), FileJobStore.JobFile + ".tmp");
            Directory.CreateDirectory(blocked);
        };

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        Fake.ExitCode = 0;
        Fake.OnWrite = null;
        Directory.Delete(blocked!);
        Assert.Equal(FileJobOutcomes.Restored, done.Outcome);
        Assert.Equal(FileJobState.Writing, new FileJobStore(_h.JobsFolder, new ListLogger()).Find(done.Id)!.State);

        var again = await RestartAsync(done.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (again.State, again.Outcome));
        Assert.Equal(before, Sha(movie.Path));
        Assert.Single(await _h.Fixture.EntriesAsync(), e => e.Kind == HistoryKinds.Restored && e.FileWrite?.JobId == done.Id);
    }

    [Fact]
    public async Task AnEndedJob_WhoseBackupWasLeft_HasItDeletedAtTheNextStart()
    {
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        Fake.ExitCode = 2;
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        Fake.ExitCode = 0;
        var folder = _h.Jobs.FolderOf(done.Id);
        MkvBackup.Take(movie.Path, folder);

        var again = await RestartAsync(done.Id);

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (again.State, again.Outcome));
        Assert.False(MkvBackup.HasFiles(folder));
        Assert.Equal(before, Sha(movie.Path));
    }

    // The streaming restore at its boundaries, on a real file of about 10 MB (head, clusters, tail): random changes in
    // the head and the tail, the file longer or shorter (not below the tail's start), and a restore cut at a random byte
    // then done again: always byte for byte.
    [Fact]
    public void TheRestore_IsByteForByte_AtEveryBoundary()
    {
        RealTools.SkipUnlessThere();
        var attempts = int.TryParse(Environment.GetEnvironmentVariable("TR_RESTORE_BOUNDARY_ATTEMPTS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 50;
        var source = RealTools.MakeLarge(_temp.Combine("made"));
        var original = File.ReadAllBytes(source);
        var sha = Sha(source);
        var folder = _temp.Combine("backup");
        var backup = MkvBackup.Take(source, folder);
        _output.WriteLine($"length {backup.Length}, head {backup.Head}, tail {backup.TailStart}");
        Assert.True(backup.TailStart > backup.Head + (1L << 20));
        var path = _temp.Combine("work.mkv");
        var random = new Random(12345);
        var cuts = 0;
        for (var i = 0; i < attempts; i++)
        {
            File.WriteAllBytes(path, original);
            Damage(path, backup, i % 5, random);
            if (i % 2 == 0)
            {
                var stop = random.NextInt64(0, backup.Head + backup.Length - backup.TailStart);
                try
                {
                    _ = MkvBackup.Restore(path, folder, backup, stop);
                }
                catch (IOException)
                {
                    cuts++;
                }
            }

            var refused = MkvBackup.Restore(path, folder, backup);
            Assert.True(refused is null, $"iteration {i} kind {i % 5}: {refused}");
            Assert.Equal(sha, Sha(path));
        }

        _output.WriteLine($"{attempts} restores, {cuts} cut first, all byte for byte");
    }

    // A real process kill during a restore, phase 1: a file the outside script made (TR_KILLHOST_DIR\source.mkv, a copy
    // made for the run), written by the real mkvpropedit with a name the job didn't ask for, so the recovery restores it;
    // the script kills this process while job.json says Restoring.
    [Fact]
    public async Task KillHost_Phase1_TheRecoveryRestores_UntilKilled()
    {
        var dir = Environment.GetEnvironmentVariable("TR_KILLHOST_DIR") ?? string.Empty;
        Assert.SkipWhen(dir.Length == 0, "Run by the kill script only.");
        RealTools.SkipUnlessThere();

        // Not disposed: phase 2 reads the file it holds; the script removes it.
        var harness = new JobHarness(new ProbeRunner(), RealTools.MkvToolNix, RealTools.Ffprobe);
        var movie = harness.AddMovie("KillHost", Path.Combine(dir, "source.mkv"));
        harness.Fixture.Repository.Set(movie.Id, RealTools.Rows(movie.Path));
        await File.WriteAllTextAsync(Path.Combine(dir, "path.txt"), movie.Path, Ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "original.sha"), Sha(movie.Path), Ct);
        var tracks = (await harness.Tools.IdentifyAsync(RealTools.MkvToolNix, movie.Path, Ct)).Tracks!;
        var streams = (await harness.Tools.ProbeAsync(movie.Path, Ct)).Streams!;
        var uid = tracks.AudioTracks[1].Uid!;
        var store = new FileJobStore(Path.Combine(dir, "jobs"), new ListLogger());
        var job = new FileJob
        {
            Id = Guid.NewGuid(),
            ItemId = movie.Id,
            ItemName = movie.Name,
            Path = movie.Path,
            CreatedUtc = DateTime.UtcNow,
            Tracks = [new FileJobTrack { AudioPosition = 2, Name = "Not what was written", Flag = FlagChange.Keep, Uid = uid, OldName = tracks.AudioTracks[1].Name }]
        };
        var backup = MkvBackup.Take(movie.Path, store.FolderOf(job.Id));
        store.Save(job with { State = FileJobState.Writing, Backup = backup, TracksBefore = tracks, StreamsBefore = streams });
        var name = Environment.GetEnvironmentVariable("TR_KILLHOST_NAME") ?? new string('L', 1400);
        RealTools.Run(MkvTools.Program(RealTools.MkvToolNix, "mkvpropedit"), movie.Path, "--edit", "track:=" + uid, "--set", "name=" + name);
        Assert.NotEqual(await File.ReadAllTextAsync(Path.Combine(dir, "original.sha"), Ct), Sha(movie.Path));
        await File.WriteAllTextAsync(Path.Combine(dir, "ready.txt"), "ready", Ct);
        for (var w = 0; w < 3000 && !File.Exists(Path.Combine(dir, "go.txt")); w++)
        {
            await Task.Delay(10, Ct);
        }

        using var runner = harness.NewRunner(store);
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(300), Ct);
        var ended = runner.Find(job.Id)!;
        await File.WriteAllTextAsync(Path.Combine(dir, "notkilled.txt"), ended.State + "/" + ended.Outcome, Ct);
    }

    // Phase 2: the next start recovers the killed restore; the file must be the original byte for byte.
    [Fact]
    public async Task KillHost_Phase2_TheNextStart_PutsTheFileBack()
    {
        var dir = Environment.GetEnvironmentVariable("TR_KILLHOST_DIR") ?? string.Empty;
        Assert.SkipWhen(dir.Length == 0 || !File.Exists(Path.Combine(dir, "ready.txt")), "Run by the kill script only.");
        RealTools.SkipUnlessThere();
        using var harness = new JobHarness(new ProbeRunner(), RealTools.MkvToolNix, RealTools.Ffprobe);
        var store = new FileJobStore(Path.Combine(dir, "jobs"), new ListLogger());
        var job = store.All().Single();
        var path = await File.ReadAllTextAsync(Path.Combine(dir, "path.txt"), Ct);
        var original = await File.ReadAllTextAsync(Path.Combine(dir, "original.sha"), Ct);
        var atKill = Sha(path);
        using var runner = harness.NewRunner(store);
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(300), Ct);
        var done = runner.Find(job.Id)!;
        var result = $"state at kill {job.State}; file at kill original={atKill == original}; after: {done.State}/{done.Outcome}; byte for byte {Sha(path) == original}; backup left {MkvBackup.HasFiles(store.FolderOf(job.Id))}";
        await File.WriteAllTextAsync(Path.Combine(dir, "result.txt"), result, Ct);
        _output.WriteLine(result);
        Assert.Equal(original, Sha(path));
    }

    private static string Sha(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    // One of five changes: the head, the tail, the file made longer, the head and the tail, the file cut (not below the
    // tail's start).
    private static void Damage(string path, MkvBackupInfo backup, int kind, Random random)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var bytes = new byte[random.Next(1, 3000)];
        random.NextBytes(bytes);
        if (kind is 0 or 3)
        {
            var head = bytes.AsSpan(0, (int)Math.Min(bytes.Length, backup.Head));
            file.Position = random.NextInt64(0, backup.Head - head.Length + 1);
            file.Write(head);
        }

        if (kind is 1 or 3)
        {
            file.Position = random.NextInt64(backup.TailStart, backup.Length - 1);
            file.Write(bytes);
        }

        if (kind == 2)
        {
            file.SetLength(backup.Length + random.Next(1, 3_000_000));
            file.Position = backup.Length;
            file.Write(bytes);
        }

        if (kind == 4)
        {
            file.SetLength(random.NextInt64(backup.TailStart, backup.Length));
        }
    }

    private void Release()
    {
        foreach (var file in _held)
        {
            file.Dispose();
        }

        _held.Clear();
    }

    private FileJobsService ServiceFor(FileJobRunner runner)
        => new(runner, _h.Check, _h.Locator, _h.Fixture.Store, new StreamRows(_h.Fixture.Repository), _h.Configuration, () => _h.Fixture.Library.Object, TimeProvider.System);

    private async Task<FileJob> RestartAsync(Guid jobId)
        => (await StartAgainAsync()).Find(jobId)!;

    private async Task<FileJobRunner> StartAgainAsync()
    {
        var runner = _h.NewRunner();
        _runners.Add(runner);
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return runner;
    }

    // A write that checked out (Recording on the disk, its backup left), then a start whose recording failed (the
    // library lookup threw; with holdBackup, the backup's files held open so they can't be deleted): the job needs
    // attention with its names in the file. Leaves the library failing.
    private async Task<(FileJob Job, string Written)> WrittenNotRecordedAsync(Movie movie, bool holdBackup)
    {
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        var folder = _h.Jobs.FolderOf(job.Id);
        await _h.Tools.EditAsync(_h.Settings.MkvToolNixFolder!, movie.Path, [new MkvEdit("4004", Ridley, FlagChange.Set)]);
        var written = Sha(movie.Path);
        _h.Jobs.Save(job with { State = FileJobState.Recording, WriteChecked = true, FileAfter = FileIdentity.FromFileSystem(movie.Path), HistoryIds = [Guid.NewGuid()] });
        if (holdBackup)
        {
            // On Linux the job's folder is made read-only, so the job's own state can't be saved there either: the start
            // keeps it in memory, and the disk's Recording is what the next start finds (recorded all the same).
            Blocks.SkipUnlessTheyHold();
            _held.Add(Blocks.Deletes(folder, MkvBackup.HeadFile, MkvBackup.TailFile));
        }

        _h.Fixture.LibraryFails = new InvalidOperationException("The database is busy.");
        var first = await RestartAsync(job.Id);
        _output.WriteLine($"after the first start: {first.State}/{first.Outcome}: {first.Message}; backup kept {MkvBackup.HasFiles(folder)}");
        Assert.Equal(FileJobState.NeedsAttention, first.State);
        return (first, written);
    }

    // A write that fails, and a restore that can't write the file (something holds it open for writing on Windows; on
    // Linux its write permission is gone): the job needs attention with its backup kept. Release() lets the file go.
    private async Task<FileJob> RefusedRestoreAsync(Movie movie)
    {
        Blocks.SkipUnlessTheyHold();
        Fake.ExitCode = 2;
        Fake.OnWrite = path =>
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                file.Position = 300;
                file.Write([1, 2, 3, 4]);
            }

            _held.Add(Blocks.Writes(path));
        };
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        Fake.ExitCode = 0;
        Fake.OnWrite = null;
        Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed), (done.State, done.Outcome));
        return done;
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
        return _h.Jobs.Save(job with { State = state, Backup = backup, StartedUtc = job.CreatedUtc, TracksBefore = tracks, StreamsBefore = streams, FileBefore = FileIdentity.FromFileSystem(movie.Path) });
    }

    // The real updater; for the job named, the job's next save is made to fail (a folder in its temporary file's way),
    // as a full disk would, so job.json stays at Refreshing.
    private sealed class BlockingUpdater(ItemUpdater real, Func<Guid?> block, FileJobStore jobs) : IItemUpdater
    {
        public Task ShowAsync(Video item, IReadOnlyDictionary<int, string?> titles, FileIdentity? file, CancellationToken cancellationToken)
        {
            if (block() is { } id)
            {
                Directory.CreateDirectory(Path.Combine(jobs.FolderOf(id), FileJobStore.JobFile + ".tmp"));
            }

            return real.ShowAsync(item, titles, file, cancellationToken);
        }
    }
}
