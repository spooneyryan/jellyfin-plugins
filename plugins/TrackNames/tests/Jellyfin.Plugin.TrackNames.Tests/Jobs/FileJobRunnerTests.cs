using System;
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
using Jellyfin.Plugin.TrackNames.Tests.Files;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The file jobs over a fake MKVToolNix and a synthetic MKV file: the job's states, the guards checked again, the
/// track-match and title-tag refusals, the restore on every failure, the records after a write, the undo and its 409s,
/// and the recovery of interrupted jobs.
/// </summary>
public sealed class FileJobRunnerTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly JobHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeMkvToolNix Fake => _h.Fake!;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AWrite_ThatChecksOut_LetsTheKeptNameGo_RecordsIt_AndJellyfinShowsTheFilesName()
    {
        var movie = _h.AddMovie();
        await _h.Fixture.RenameAsync(movie, (2, "Main"), (3, "Kept"));
        FileJobState? whileWriting = null;
        var backedUp = false;
        Fake.OnWrite = path =>
        {
            var job = _h.Jobs.All().Single();
            whileWriting = job.State;
            backedUp = job.Backup is not null && File.Exists(Path.Combine(_h.Jobs.FolderOf(job.Id), MkvBackup.HeadFile));
        };

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (done.State, done.Outcome));
        Assert.Equal((FileJobState.Writing, true), (whileWriting, backedUp));
        Assert.Equal((Ridley, (bool?)true), (Fake.Audio(3).Name, Fake.Audio(3).Flag));
        Assert.Equal("ENG - DOLBY", Fake.Audio(2).Name);
        var edit = Fake.Runs.Single(r => r.Program.Contains("mkvpropedit", StringComparison.Ordinal) && !r.Arguments.Contains("--version")).Arguments;
        // --ui-language only on Windows: elsewhere it wants a locale installed by its full name, and the C.UTF-8 locale is set.
        string[] language = OperatingSystem.IsWindows() ? ["--ui-language", "en"] : [];
        Assert.Equal([movie.Path, .. language, "--gui-mode", "--flush-on-close", "--edit", "track:=4004", "--set", "name=" + Ridley, "--set", "flag-commentary=1"], edit);

        // The kept name of track 3 is let go; track 2's stays, with the file as it is now.
        var record = await _h.Fixture.RecordAsync(movie.Id);
        Assert.Equal([2], record!.Tracks.Select(t => t.AudioPosition));
        Assert.Equal(new FileInfo(movie.Path).Length, record.File.Size);
        Assert.Equal(done.FileAfter!.Size, record.File.Size);
        Assert.NotNull(record.File.Sample);
        Assert.Equal(new string?[] { null, "Main", Ridley }, _h.Fixture.Titles(movie.Id));

        var entry = (await _h.Fixture.EntriesAsync()).Last();
        Assert.Equal((HistoryKinds.Rename, HistoryWhere.File, HistorySources.Manual, 3), (entry.Kind, entry.Where, entry.Source, entry.AudioPosition));
        Assert.Equal(("Kept", Ridley, "Kept"), (entry.OldName, entry.NewName, entry.Before!.Name));
        Assert.Null(entry.After);
        Assert.Equal(("ENG - DOLBY", Ridley, "4004", (bool?)null, (bool?)true), (entry.FileWrite!.OldFileName, entry.FileWrite.NewFileName, entry.FileWrite.Uid, entry.FileWrite.FlagBefore, entry.FileWrite.FlagAfter));
        Assert.Equal(done.HistoryIds, [entry.Id]);
        Assert.Contains("let go", entry.Detail, StringComparison.Ordinal);
        Assert.True(entry.Undoable);

        // The watcher was kept off the file during the write, the backup is gone, and Jellyfin's records were updated
        // (no refresh): the item has the file's new time and size.
        _h.Monitor.Verify(m => m.ReportFileSystemChangeBeginning(movie.Path), Times.Once);
        _h.Monitor.Verify(m => m.ReportFileSystemChangeComplete(movie.Path, false), Times.Once);
        Assert.False(File.Exists(Path.Combine(_h.Jobs.FolderOf(done.Id), MkvBackup.HeadFile)));
        Assert.Equal(1, _h.Updater.Calls);
        Assert.Equal((new FileInfo(movie.Path).LastWriteTimeUtc, new FileInfo(movie.Path).Length), (movie.DateModified, movie.Size));
        _h.Fixture.Library.Verify(l => l.UpdateItemAsync(movie, It.IsAny<BaseItem>(), ItemUpdateType.None, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithoutTheCommentaryKind_OrWithTheSettingOff_TheFlagIsLeftAlone()
    {
        var movie = _h.AddMovie();
        _h.Settings.SetCommentaryFlag = false;

        await _h.WriteAsync(movie, (2, "Director's cut mix", "commentary"));
        _h.Settings.SetCommentaryFlag = true;
        await _h.WriteAsync(movie, (3, "Music only", "isolated-score"));

        Assert.Equal(((bool?)null, (bool?)null), (Fake.Audio(2).Flag, Fake.Audio(3).Flag));
        Assert.All(Fake.Runs.Where(r => r.Program.Contains("mkvpropedit", StringComparison.Ordinal)), r => Assert.DoesNotContain("flag-commentary=1", r.Arguments));
    }

    [Fact]
    public async Task AFlagSetAlready_IsntWrittenAgain_AndANameTheFileHas_IsNoChange()
    {
        var movie = _h.AddMovie();
        Fake.Audio(3).Flag = true;

        var job = _h.JobRunner.Enqueue(Job(movie, new FileJobTrack { AudioPosition = 3, Name = "ENG - DOLBY", Flag = FlagChange.Set }));
        var done = await _h.EndedAsync(job.Id);

        Assert.Equal((FileJobState.Done, FileJobOutcomes.NoChange), (done.State, done.Outcome));
        Assert.Equal(0, Fake.Writes);
    }

    [Fact]
    public async Task ATitleTag_IsRefused_AndNothingIsWritten()
    {
        Fake.Audio(3).TagTitle = "Director's commentary";
        var movie = _h.AddMovie();

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Refused), (done.State, done.Outcome));
        Assert.Equal([MkvTrackMatch.TitleTag], done.Refusals.Select(r => r.Code));
        Assert.Contains("title tag", done.Message, StringComparison.Ordinal);
        Assert.Equal(0, Fake.Writes);
        Assert.Null(done.Backup);
    }

    [Fact]
    public async Task TracksThatArentTheOnesJellyfinRead_OrAFileMkvmergeCantRead_AreRefused()
    {
        var movie = _h.AddMovie();
        Fake.Audio(2).Channels = 6;

        var differ = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Fake.Audio(2).Channels = 2;
        Fake.Broken = true;
        var broken = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal([MkvTrackMatch.TracksDiffer], differ.Refusals.Select(r => r.Code));
        Assert.Contains("6 channels in the file and 2 in Jellyfin", differ.Message, StringComparison.Ordinal);
        Assert.Equal([MkvTrackMatch.NotMatroska], broken.Refusals.Select(r => r.Code));
        Assert.Equal(0, Fake.Writes);
    }

    [Fact]
    public async Task TheGuards_AreCheckedAgainRightBeforeTheWrite()
    {
        var movie = _h.AddMovie();
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, "commentary")], Guid.Empty);

        // Between the first check and the write the file becomes read-only (ffprobe runs between them).
        Fake.OnProbe = () => File.SetAttributes(movie.Path, FileAttributes.ReadOnly);
        try
        {
            var done = await _h.EndedAsync(job.Id);

            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Refused), (done.State, done.Outcome));
            Assert.Equal([FileRefusals.ReadOnly], done.Refusals.Select(r => r.Code));
            Assert.Equal(0, Fake.Writes);
        }
        finally
        {
            File.SetAttributes(movie.Path, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task AWriteIsRefused_WhilePlaying_OnAHardLinkedFile_ForAnMp4_AndWhileAnotherJobRuns()
    {
        var movie = _h.AddMovie();
        _h.Sessions.Add(new SessionInfo(Mock.Of<ISessionManager>(), NullLogger.Instance) { NowPlayingItem = new BaseItemDto { Id = movie.Id }, PlayState = new PlayerStateInfo { PlayMethod = PlayMethod.DirectPlay } });
        Assert.Equal(FileRefusals.Playing, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.CheckStartAsync(movie, Ct))).Code);
        _h.Sessions.Clear();

        Links.Hard(Path.Combine(_h.Fixture.Folder, "seeding.mkv"), movie.Path);
        var linked = await Assert.ThrowsAsync<PluginException>(() => _h.Service.CheckStartAsync(movie, Ct));
        Assert.Equal((PluginErrorKind.Conflict, FileRefusals.HardLinked), (linked.Kind, linked.Code));

        // An MP4 is copied beside itself: its drive needs its size, 1 % more and 1 GiB free.
        var mp4 = _h.Fixture.AddMovie("Alien", path: Path.Combine(_h.Media, "Alien", "Alien.mp4"));
        mp4.Container = "mp4";
        await File.WriteAllBytesAsync(mp4.Path, new byte[1 << 20], Ct);
        _h.FreeBytes = 1L << 30;
        var space = await Assert.ThrowsAsync<PluginException>(() => _h.Service.CheckStartAsync(mp4, Ct));
        Assert.Equal(FileRefusals.NotEnoughSpace, space.Code);
        Assert.Contains("needs 1.0 GB free", space.Message, StringComparison.Ordinal);
        _h.FreeBytes = 1L << 40;

        var other = _h.AddMovie("Heat");
        using var hold = new ManualResetEventSlim();
        Fake.OnWrite = _ => hold.Wait(TimeSpan.FromSeconds(30));
        await _h.Service.CheckStartAsync(other, Ct);
        var running = _h.Service.StartWrite(other, [new TrackNameChange(3, Ridley, "commentary")], Guid.Empty);
        await _h.JobRunner.WaitAsync(running.Id, j => j.State == FileJobState.Writing, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(FileRefusals.JobRunning, Assert.Throws<PluginException>(() => _h.Service.ThrowIfBusy(other.Id)).Code);
        hold.Set();
        Assert.Equal(FileJobOutcomes.Written, (await _h.EndedAsync(running.Id)).Outcome);
        _h.Service.ThrowIfBusy(other.Id);
    }

    [Theory]
    [InlineData("exit2")]
    [InlineData("timeout")]
    [InlineData("nothing")]
    [InlineData("broken")]
    public async Task AWriteThatFails_OrDoesntCheckOut_PutsTheFileBack_ByteForByte(string how)
    {
        var movie = _h.AddMovie();
        var before = Sha(movie.Path);
        Fake.ExitCode = how == "exit2" ? 2 : 0;
        Fake.TimesOut = how == "timeout";
        Fake.WritesNothing = how == "nothing";
        Fake.BreaksAfterWrite = how == "broken";

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        Assert.Equal(1, Fake.Writes);
        Assert.Equal(before, Sha(movie.Path));
        Assert.Contains("byte for byte", done.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_h.Jobs.FolderOf(done.Id), MkvBackup.HeadFile)));
        var entry = (await _h.Fixture.EntriesAsync()).Single();
        Assert.Equal((HistoryKinds.Restored, HistoryWhere.File, HistorySources.System), (entry.Kind, entry.Where, entry.Source));
        Assert.False(entry.Undoable);

        // No names shown; at most the item's file time, so Jellyfin doesn't see a changed file.
        Assert.InRange(_h.Updater.Calls, 0, 1);
        Assert.Equal("ENG - DOLBY", _h.Fixture.Titles(movie.Id)[2]);
        Assert.False(movie.HasChanged(File.GetLastWriteTimeUtc(movie.Path)));
        _h.Monitor.Verify(m => m.ReportFileSystemChangeComplete(movie.Path, false), Times.Once);
    }

    [Fact]
    public async Task ARestoreThatFindsOtherClusters_IsRefused_TheBackupIsKept_AndTheJobNeedsAttention()
    {
        var movie = _h.AddMovie();
        Fake.ExitCode = 2;
        Fake.OnWrite = path =>
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            file.Position = 10_000;
            file.Write(new byte[64]);
        };

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed), (done.State, done.Outcome));
        Assert.True(File.Exists(Path.Combine(_h.Jobs.FolderOf(done.Id), MkvBackup.HeadFile)));
        Assert.Contains("replaced or changed", done.Message, StringComparison.Ordinal);
        Assert.Equal(HistoryKinds.RestoreFailed, (await _h.Fixture.EntriesAsync()).Single().Kind);
        Assert.Contains(_h.Service.Describe(), e => e.Key == "NeedsAttention");
    }

    [Fact]
    public async Task WhenJellyfinsRecordsCantBeUpdated_TheJobSaysSo()
    {
        var movie = _h.AddMovie();
        _h.Updater.Fails = true;

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Done, FileJobOutcomes.WrittenNotShownYet), (done.State, done.Outcome));
        Assert.True(done.IsWritten);
        Assert.Equal(Ridley, Fake.Audio(3).Name);
    }

    [Fact]
    public async Task AnUndo_WritesTheOldNameBack_RemovesTheFlag_KeepsTheKeptNameAgain_AndCanBeUndoneItself()
    {
        var movie = _h.AddMovie();
        await _h.Fixture.RenameAsync(movie, (3, "Kept"));
        await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var write = (await _h.Fixture.EntriesAsync()).Last();

        var undo = await Undo(write, Guid.Empty, Ct);

        Assert.Equal(("ENG - DOLBY", (bool?)null), (Fake.Audio(3).Name, Fake.Audio(3).Flag));
        var edit = Fake.Runs.Last(r => r.Program.Contains("mkvpropedit", StringComparison.Ordinal)).Arguments;
        Assert.Equal(["--edit", "track:=4004", "--set", "name=ENG - DOLBY", "--delete", "flag-commentary"], edit.SkipWhile(a => a != "--edit"));
        Assert.Equal((HistoryWhere.File, (Guid?)write.Id, "Kept"), (undo.Where, undo.UndoOf, undo.After!.Name));
        Assert.Equal(undo.Id, _h.Fixture.History.Find(write.Id)!.UndoneBy);
        Assert.Equal("Kept", (await _h.Fixture.RecordAsync(movie.Id))!.Track(3)!.Name);
        var job = await _h.EndedAsync(undo.FileWrite!.JobId);
        Assert.Equal(FileJobOutcomes.Written, job.Outcome);
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "Kept" }, _h.Fixture.Titles(movie.Id));

        // The undo's undo writes the name again and lets the kept name go again.
        var redo = await Undo(_h.Fixture.History.Find(undo.Id)!, Guid.Empty, Ct);
        Assert.Equal((Ridley, (bool?)true), (Fake.Audio(3).Name, Fake.Audio(3).Flag));
        Assert.Equal("Kept", redo.Before!.Name);
        await _h.EndedAsync(redo.FileWrite!.JobId);
        Assert.Null((await _h.Fixture.RecordAsync(movie.Id))?.Track(3));
    }

    [Fact]
    public async Task AnUndo_Is409_WhenTheTrackWasRenamedSince_InTheFileOrInJellyfin_OrIsAnotherTrack()
    {
        var movie = _h.AddMovie();
        await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var write = (await _h.Fixture.EntriesAsync()).Last();

        await _h.Fixture.RenameAsync(movie, (3, "Renamed in Jellyfin"));
        var inJellyfin = await Assert.ThrowsAsync<PluginException>(() => Undo(write, Guid.Empty, Ct));
        Assert.Equal((PluginErrorKind.Conflict, UndoRefusals.RenamedSince), (inJellyfin.Kind, inJellyfin.Code));
        await _h.Fixture.Applier.ResetAsync(movie.Id, movie, 3, Guid.Empty, Ct);

        Fake.Audio(3).Name = "Renamed in the file";
        _h.ReadAgain(movie);
        var inFile = await Assert.ThrowsAsync<PluginException>(() => Undo(write, Guid.Empty, Ct));
        Assert.Equal(UndoRefusals.RenamedSince, inFile.Code);
        Assert.Contains("not \"" + Ridley + "\"", inFile.Message, StringComparison.Ordinal);

        Fake.Audio(3).Name = Ridley;
        Fake.Audio(3).Uid = "9999";
        _h.ReadAgain(movie);
        var other = await Assert.ThrowsAsync<PluginException>(() => Undo(write, Guid.Empty, Ct));
        Assert.Equal(UndoRefusals.TrackChanged, other.Code);

        Assert.Equal(1, Fake.Writes);
        Assert.Null(_h.Fixture.History.Find(write.Id)!.UndoneBy);
    }

    [Fact]
    public async Task Jobs_RunOneAtATime_InTheOrderAsked()
    {
        var files = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Generic.List<FakeMkvToolNix.FakeTrack>>(StringComparer.OrdinalIgnoreCase);
        Fake.PerFile = path => files.GetOrAdd(path, _ => FakeMkvToolNix.Gladiator());
        _h.Reprobe = movie => JobHarness.RowsOf(Fake.PerFile(movie.Path));
        var movies = new[] { _h.AddMovie("A"), _h.AddMovie("B"), _h.AddMovie("C") };
        var running = 0;
        var most = 0;
        var order = new System.Collections.Generic.List<string>();
        Fake.OnWrite = path =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            order.Add(Path.GetFileNameWithoutExtension(path));
            Thread.Sleep(50);
            Interlocked.Decrement(ref running);
        };

        var jobs = movies.Select(m => _h.JobRunner.Enqueue(Job(m, new FileJobTrack { AudioPosition = 2, Name = "Main " + m.Name }))).ToList();
        foreach (var job in jobs)
        {
            await _h.EndedAsync(job.Id);
        }

        Assert.Equal(1, most);
        Assert.Equal(["A", "B", "C"], order);
        Assert.All(movies, m => Assert.Equal("Main " + m.Name, Fake.PerFile(m.Path)[2].Name));
    }

    [Fact]
    public async Task AtStartup_AJobThatHadntStarted_EndsAsInterrupted()
    {
        var movie = _h.AddMovie();
        var queued = _h.Jobs.Save(Job(movie, new FileJobTrack { AudioPosition = 3, Name = Ridley }) with { State = FileJobState.Queued });
        var checking = _h.Jobs.Save(Job(movie, new FileJobTrack { AudioPosition = 3, Name = Ridley }) with { State = FileJobState.Checking });

        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        foreach (var id in new[] { queued.Id, checking.Id })
        {
            var job = runner.Find(id)!;
            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Interrupted, true), (job.State, job.Outcome, job.Recovered));
        }

        Assert.Equal(0, Fake.Writes);
    }

    [Fact]
    public async Task AtStartup_AnInterruptedWrite_ThatFinished_IsCheckedAndRecorded()
    {
        var movie = _h.AddMovie();
        await _h.Fixture.RenameAsync(movie, (3, "Kept"));
        var job = await InterruptedAsync(movie, FileJobState.Writing);
        Fake.Audio(3).Name = Ridley;
        Fake.Audio(3).Flag = true;
        Scribble(movie.Path);

        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var done = runner.Find(job.Id)!;

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written, true), (done.State, done.Outcome, done.Recovered));
        var entry = (await _h.Fixture.EntriesAsync()).Last();
        Assert.Equal((HistoryWhere.File, Ridley, "Kept"), (entry.Where, entry.NewName, entry.Before?.Name));
        Assert.Contains("stopped during the write", entry.Detail, StringComparison.Ordinal);
        Assert.Null((await _h.Fixture.RecordAsync(movie.Id))?.Track(3));
        Assert.False(File.Exists(Path.Combine(_h.Jobs.FolderOf(job.Id), MkvBackup.HeadFile)));
    }

    [Theory]
    [InlineData("Writing", false)]
    [InlineData("Verifying", true)]
    [InlineData("Restoring", false)]
    public async Task AtStartup_AnInterruptedWrite_ThatDidntFinish_GetsItsBackupBack(string state, bool damaged)
    {
        var movie = _h.AddMovie();
        var original = Sha(movie.Path);
        var job = await InterruptedAsync(movie, Enum.Parse<FileJobState>(state));
        Scribble(movie.Path);
        Fake.Broken = damaged;

        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var done = runner.Find(job.Id)!;

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored, true), (done.State, done.Outcome, done.Recovered));
        Assert.Equal(original, Sha(movie.Path));
        Assert.Contains("next start", done.Message, StringComparison.Ordinal);
        var entry = (await _h.Fixture.EntriesAsync()).Single();
        Assert.Equal((HistoryKinds.Restored, HistoryWhere.File), (entry.Kind, entry.Where));
    }

    [Fact]
    public async Task AtStartup_AWriteRecordedAlready_IsntRecordedTwice()
    {
        var movie = _h.AddMovie();
        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        _h.Jobs.Save(done with { State = FileJobState.Recording, Outcome = null, FinishedUtc = null });

        var runner = _h.NewRunner();
        runner.Start();
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(FileJobOutcomes.Written, runner.Find(done.Id)!.Outcome);
        Assert.Single(await _h.Fixture.EntriesAsync());
    }

    [Fact]
    public void TheStore_KeepsJobsOverARestart_AndPrunesOldOnes_ButNeverOneThatNeedsAttention()
    {
        var old = _h.Fixture.Time.GetUtcNow().UtcDateTime - TimeSpan.FromDays(40);
        var done = _h.Jobs.Save(new FileJob { Id = Guid.NewGuid(), State = FileJobState.Done, CreatedUtc = old, FinishedUtc = old, Tracks = [new FileJobTrack { AudioPosition = 1, Name = "Ünïcødé ✓" }] });
        var stuck = _h.Jobs.Save(new FileJob { Id = Guid.NewGuid(), State = FileJobState.NeedsAttention, CreatedUtc = old, FinishedUtc = old });
        var recent = _h.Jobs.Save(new FileJob { Id = Guid.NewGuid(), State = FileJobState.Failed, CreatedUtc = old, FinishedUtc = old.AddDays(20) });

        var again = new FileJobStore(_h.JobsFolder, new Kit.TestSupport.Logging.ListLogger());
        Assert.Equal("Ünïcødé ✓", again.Find(done.Id)!.Tracks[0].Name);
        Assert.Equal(1, again.Prune(_h.Fixture.Time.GetUtcNow().UtcDateTime));
        Assert.Null(again.Find(done.Id));
        Assert.False(Directory.Exists(again.FolderOf(done.Id)));
        Assert.NotNull(again.Find(stuck.Id));
        Assert.NotNull(again.Find(recent.Id));
        Assert.Contains("\"State\": \"NeedsAttention\"", File.ReadAllText(Path.Combine(again.FolderOf(stuck.Id), FileJobStore.JobFile)), StringComparison.Ordinal);
    }

    private Task<HistoryEntry> Undo(HistoryEntry entry, Guid by, CancellationToken token)
        => _h.Service.UndoAsync(entry, by, token).WaitAsync(TimeSpan.FromSeconds(60), token);

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // As mkvpropedit leaves a file: its head rewritten and a little added at the end.
    private static void Scribble(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write);
        file.Position = 300;
        file.Write(new byte[] { 1, 2, 3, 4 });
        file.Position = file.Length;
        file.Write(new byte[700]);
    }

    private FileJob Job(MediaBrowser.Controller.Entities.Movies.Movie movie, params FileJobTrack[] tracks) => new()
    {
        Id = Guid.NewGuid(),
        ItemId = movie.Id,
        ItemName = movie.Name,
        Path = movie.Path,
        CreatedUtc = DateTime.UtcNow,
        Tracks = tracks
    };

    // A job a stop cut off while it wrote: checked, backed up, saved in the state given.
    private async Task<FileJob> InterruptedAsync(MediaBrowser.Controller.Entities.Movies.Movie movie, FileJobState state)
    {
        // What the job saves with its Writing state: the file's tracks and streams before the write.
        var tracks = (await _h.Tools.IdentifyAsync(_h.Settings.MkvToolNixFolder!, movie.Path, Ct)).Tracks;
        var streams = (await _h.Tools.ProbeAsync(movie.Path, Ct)).Streams;
        var job = Job(movie, new FileJobTrack
        {
            AudioPosition = 3,
            Name = Ridley,
            Kind = "commentary",
            Flag = FlagChange.Set,
            Uid = "4004",
            OldName = "ENG - DOLBY",
            ShownBefore = "ENG - DOLBY"
        });
        var backup = MkvBackup.Take(movie.Path, _h.Jobs.FolderOf(job.Id));
        return _h.Jobs.Save(job with { State = state, Backup = backup, StartedUtc = job.CreatedUtc, TracksBefore = tracks, StreamsBefore = streams });
    }
}
