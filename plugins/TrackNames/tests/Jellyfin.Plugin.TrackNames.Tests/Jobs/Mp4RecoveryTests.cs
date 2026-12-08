using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// A stop at each point of an MP4 write (the worker frozen there, as a killed process leaves its files and its saved
/// state), then the next start's recovery: before the checked copy is under the file's name the original ends there
/// byte for byte; from then on the checked copy does and the write is recorded; never a <c>.tntmp</c> or <c>.tnbak</c>
/// left, one history line per job and outcome, and the job settled.
/// </summary>
public sealed class Mp4RecoveryTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly JobHarness _h = new();
    private readonly ManualResetEventSlim _gate = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeFfmpeg Fake => _h.FakeMp4!;

    public void Dispose()
    {
        _gate.Set();
        _h.Dispose();
        _gate.Dispose();
    }

    [Theory]
    [InlineData("writing-saved", "Writing", false)]
    [InlineData("mid-copy", "Writing", false)]
    [InlineData("copied", "Writing", false)]
    [InlineData("verifying-saved", "Verifying", false)]
    [InlineData("checked", "Verifying", false)]
    [InlineData("swapping-saved", "Swapping", false)]
    [InlineData("swap:Swap", "Swapping", false)]
    [InlineData("half-swap", "Swapping", false)]
    [InlineData("swapped", "Swapping", true)]
    [InlineData("recording-saved", "Recording", true)]
    [InlineData("tidied", "Recording", true)]
    [InlineData("putback", "Restoring", false)]
    public async Task AStop_AtEachPoint_EndsWithTheOriginalOrTheCheckedCopy_AndNothingBesideIt(string point, string savedState, bool written)
    {
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Freeze()
        {
            stopped.TrySetResult();
            _gate.Wait();
        }

        switch (point)
        {
            case "mid-copy":
                Fake.MidCopy = _ =>
                {
                    Fake.MidCopy = null;
                    Freeze();
                };
                break;
            case "half-swap":
                _h.JobRunner.TestPoint = p =>
                {
                    if (p == "swap:Swap")
                    {
                        // The Linux swap without links: the original renamed to .tnbak, the copy not yet to the name.
                        File.Move(movie.Path, Mp4Swap.BackupOf(movie.Path, _h.Jobs.All().Single().Id));
                        Freeze();
                    }
                };
                break;
            case "putback":
                _h.JobRunner.TestPoint = p =>
                {
                    if (p == "swapped")
                    {
                        Fake.OnProbe = _ =>
                        {
                            Fake.OnProbe = null;
                            throw new IOException("ffprobe crashed");
                        };
                    }
                    else if (p == "putback:BackupOverName")
                    {
                        Freeze();
                    }
                };
                break;
            default:
                _h.JobRunner.TestPoint = p =>
                {
                    if (p == point)
                    {
                        Freeze();
                    }
                };
                break;
        }

        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, "commentary")], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var atStop = new FileJobStore(_h.JobsFolder, new ListLogger()).Find(job.Id)!;
        Assert.Equal(savedState, atStop.State.ToString());

        using var next = _h.NewRunner();
        await next.RecoverAsync(Ct);
        var ended = next.Find(job.Id)!;

        Assert.True(ended.Recovered);
        Assert.True(Mp4Names.NoneBeside(movie.Path), ".tntmp or .tnbak left: " + string.Join(", ", Mp4Swap.LeftoversOf(movie.Path)));
        var kinds = (await _h.Fixture.EntriesAsync()).Where(e => e.FileWrite?.JobId == job.Id).Select(e => e.Kind).ToList();
        if (written)
        {
            Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (ended.State, ended.Outcome));
            Assert.Equal(ended.Mp4!.CopyFingerprint, Mp4Layout.Fingerprint(movie.Path));
            var now = Mp4Probe.Parse(SyntheticMp4.Model(movie.Path)!.ToJsonString())!;
            Assert.Equal((Ridley, true), (now.Audio[2].FileName, now.Audio[2].Comment));
            Assert.Equal(Ridley, _h.Fixture.Titles(movie.Id)[2]);
            Assert.Equal(HistoryKinds.Rename, Assert.Single(kinds));
        }
        else
        {
            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (ended.State, ended.Outcome));
            Assert.Equal(original, Sha(movie.Path));
            Assert.Equal("ENG - DOLBY", _h.Fixture.Titles(movie.Id)[2]);
            Assert.Equal(HistoryKinds.Restored, Assert.Single(kinds));
        }

        // A further start changes nothing and records nothing more.
        var settled = Sha(movie.Path);
        using (var again = _h.NewRunner())
        {
            await again.RecoverAsync(Ct);
            Assert.Equal((ended.State, ended.Outcome), (again.Find(job.Id)!.State, again.Find(job.Id)!.Outcome));
        }

        Assert.Equal(settled, Sha(movie.Path));
        Assert.Equal(kinds.Count, (await _h.Fixture.EntriesAsync()).Count(e => e.FileWrite?.JobId == job.Id));
    }

    [Fact]
    public async Task AStop_WhileTheOriginalIsRead_EndsInterrupted_WithNothingChanged()
    {
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fake.OnRead = _ =>
        {
            stopped.TrySetResult();
            _gate.Wait();
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(FileJobState.Checking, new FileJobStore(_h.JobsFolder, new ListLogger()).Find(job.Id)!.State);

        using var next = _h.NewRunner();
        await next.RecoverAsync(Ct);
        var ended = next.Find(job.Id)!;

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Interrupted, true), (ended.State, ended.Outcome, ended.Recovered));
        Assert.Equal(original, Sha(movie.Path));
        Assert.Equal(["Gladiator.mp4"], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
        Assert.DoesNotContain(await _h.Fixture.EntriesAsync(), e => e.FileWrite?.JobId == job.Id);
    }

    [Fact]
    public async Task AWrittenJob_WhoseFileChangedSince_IsRecordedAsSuperseded_WithJellyfinsRecordsLeftAlone()
    {
        var movie = _h.AddMp4Movie();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.JobRunner.TestPoint = p =>
        {
            if (p == "tidied")
            {
                stopped.TrySetResult();
                _gate.Wait();
            }
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // Another program remuxed the file before the next start.
        var model = SyntheticMp4.Model(movie.Path)!;
        model["streams"]![3]!["tags"]!["title"] = "Remuxed";
        SyntheticMp4.Write(movie.Path, model, fastStart: true);

        using var next = _h.NewRunner();
        await next.RecoverAsync(Ct);

        Assert.Equal(FileJobOutcomes.Superseded, next.Find(job.Id)!.Outcome);
        Assert.Equal("ENG - DOLBY", _h.Fixture.Titles(movie.Id)[2]);
        Assert.Equal("Remuxed", Mp4Probe.Parse(SyntheticMp4.Model(movie.Path)!.ToJsonString())!.Audio[2].FileName);
    }

    // Job A needed attention and an administrator kept the file as it was (BackupDiscarded). Within the days a finished
    // job is kept, job B on the same file needs attention too: its original is kept beside the file (a player held the
    // file, so the original couldn't be put back). At the next start, the player still holding the file, B still needs
    // attention and its original is still there: A, finished, never touches files once a later job on the file exists,
    // and a backup is deleted only when it is the one its job recorded. Each job's names are its own.
    [Fact]
    public async Task ADiscardedJob_NeverDeletes_ALaterJobsKeptOriginal_AtTheNextStart()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows refuses to rename over a held file.");
        var movie = _h.AddMp4Movie();
        FileStream? held = null;
        void FailAfterSwap(string point)
        {
            if (point == "swapped")
            {
                Fake.OnProbe = _ => throw new IOException("ffprobe crashed");
                held = new FileStream(movie.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        }

        _h.JobRunner.TestPoint = FailAfterSwap;
        var a = await _h.WriteAsync(movie, (3, "Commentary A", null));
        Assert.Equal(FileJobState.NeedsAttention, a.State);
        await held!.DisposeAsync();
        Fake.OnProbe = null;
        var kept = await _h.Service.KeepFileAsync(a.Id, Guid.Empty, Ct);
        Assert.Equal(FileJobOutcomes.BackupDiscarded, kept.Outcome);

        // Jellyfin reads the file as it is now (A's copy), then job B.
        var model = SyntheticMp4.Model(movie.Path)!;
        _h.Reprobe = _ => SyntheticMp4.Rows(model);
        _h.ReadAgain(movie);
        var originalOfB = Sha(movie.Path);
        _h.JobRunner.TestPoint = FailAfterSwap;
        var b = await _h.WriteAsync(movie, (2, "Commentary B", null));
        Assert.Equal(FileJobState.NeedsAttention, b.State);
        var backupOfB = Mp4Swap.BackupOf(movie.Path, b.Id);
        Assert.Equal(originalOfB, Sha(backupOfB));
        Assert.NotEqual(Mp4Swap.BackupOf(movie.Path, a.Id), backupOfB);
        Fake.OnProbe = null;

        // The next start, the file still held.
        try
        {
            using var next = _h.NewRunner();
            await next.RecoverAsync(Ct);
            Assert.True(File.Exists(backupOfB), "B's original was deleted at the next start; job B: " + next.Find(b.Id)!.State + " / " + next.Find(b.Id)!.Message);
            Assert.Equal(originalOfB, Sha(backupOfB));
        }
        finally
        {
            await held!.DisposeAsync();
        }
    }

    // A copy an ffmpeg that outlived the server still writes (held open, so Windows refuses its delete): the next start
    // waits for it; a copy still held past the wait is said to be left, and the start after deletes it (it is the job's
    // own name, never checked, with the original under the file's name).
    [Theory]
    [InlineData(300, true)]
    [InlineData(2500, false)]
    public async Task ACopyStillWritten_AtTheNextStart_IsWaitedFor_ThenDeleted_OrAtTheStartAfter(int heldMs, bool deletedFirst)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux deletes a file still open.");
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fake.MidCopy = _ =>
        {
            Fake.MidCopy = null;
            stopped.TrySetResult();
            _gate.Wait();
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var temp = Mp4Swap.TempOf(movie.Path, job.Id);
        var held = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var release = Task.Delay(heldMs, Ct).ContinueWith(_ => held.Dispose(), Ct, TaskContinuationOptions.None, TaskScheduler.Default);

        using (var next = _h.NewRunner())
        {
            await next.RecoverAsync(Ct);
            var ended = next.Find(job.Id)!;
            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (ended.State, ended.Outcome));
            Assert.Contains(deletedFirst ? "the copy was deleted" : "the copy was left as " + Path.GetFileName(temp), ended.Message, StringComparison.Ordinal);
            Assert.Equal(!deletedFirst, File.Exists(temp));
        }

        await release;
        using (var after = _h.NewRunner())
        {
            await after.RecoverAsync(Ct);
        }

        Assert.True(Mp4Names.NoneBeside(movie.Path), "left: " + string.Join(", ", Mp4Swap.LeftoversOf(movie.Path)));
        Assert.Equal(original, Sha(movie.Path));
    }

    // An ended job's copy left beside the file (held when it was to be deleted) goes at a later start even once a later
    // job on the file exists, one refused because of that very copy: the copy's name is the ended job's own.
    [Fact]
    public async Task ALeftCopy_IsDeletedAtALaterStart_EvenAfterALaterJobWasRefusedOverIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Linux deletes a file still open.");
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fake.MidCopy = _ =>
        {
            Fake.MidCopy = null;
            stopped.TrySetResult();
            _gate.Wait();
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var temp = Mp4Swap.TempOf(movie.Path, job.Id);
        using (new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            using var next = _h.NewRunner();
            await next.RecoverAsync(Ct);
            Assert.Contains("the copy was left as", next.Find(job.Id)!.Message, StringComparison.Ordinal);
        }

        // The administrator asks again: job B is refused for the copy beside the file, later than A, with no files.
        var store = new FileJobStore(_h.JobsFolder, new ListLogger());
        var a = store.Find(job.Id)!;
        store.Save(a with
        {
            Id = Guid.NewGuid(),
            CreatedUtc = a.CreatedUtc.AddMinutes(5),
            StartedUtc = a.CreatedUtc.AddMinutes(5),
            FinishedUtc = a.CreatedUtc.AddMinutes(5),
            State = FileJobState.Failed,
            Outcome = FileJobOutcomes.Refused,
            Message = "A file named " + Path.GetFileName(temp) + " is in the file's folder already",
            Mp4 = null,
            HistoryIds = []
        });

        using (var after = _h.NewRunner())
        {
            await after.RecoverAsync(Ct);
        }

        Assert.False(File.Exists(temp), "job A's copy is still beside the file: " + Path.GetFileName(temp));
        Assert.True(Mp4Names.NoneBeside(movie.Path), "left: " + string.Join(", ", Mp4Swap.LeftoversOf(movie.Path)));
        Assert.Equal(original, Sha(movie.Path));
    }

    // An ended job's backup left beside the file (the file's bytes, by its fingerprint) goes at a later start even once
    // a later job is on the file, when its name is the job's own; a job from before 0.12.16, whose backup's name any job
    // on the file could have given, leaves it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEndedJobsBackup_GoesByItsOwnName_EvenWithALaterJob_ButNotByALegacyName(bool legacy)
    {
        var movie = _h.AddMp4Movie();
        var later = await _h.WriteAsync(movie, (3, Ridley, null));
        Assert.Equal(FileJobOutcomes.Written, later.Outcome);
        var id = Guid.NewGuid();
        var backup = legacy ? Mp4Swap.BackupOf(movie.Path) : Mp4Swap.BackupOf(movie.Path, id);
        File.Copy(movie.Path, backup);
        var store = new FileJobStore(_h.JobsFolder, new ListLogger());
        store.Save(later with
        {
            Id = id,
            CreatedUtc = later.CreatedUtc.AddMinutes(-5),
            State = FileJobState.Failed,
            Outcome = FileJobOutcomes.Restored,
            WriteChecked = false,
            FileAfter = null,
            HistoryIds = [],
            Mp4 = later.Mp4! with
            {
                TempPath = legacy ? Mp4Swap.TempOf(movie.Path) : Mp4Swap.TempOf(movie.Path, id),
                BackupPath = backup,
                Size = new FileInfo(movie.Path).Length,
                OriginalFingerprint = Mp4Layout.Fingerprint(movie.Path)!,
                CopyFingerprint = null
            }
        });

        using (var next = _h.NewRunner())
        {
            await next.RecoverAsync(Ct);
        }

        Assert.Equal(legacy, File.Exists(backup));
    }

    // What the copy couldn't keep of the original's attributes (on Linux its owner, when the server's account may not
    // give a file to another user) is said in the job's message and the history line, not only in the log.
    [Fact]
    public async Task WhatTheCopyCouldntKeep_IsSaid_InTheJobAndTheHistory()
    {
        var movie = _h.AddMp4Movie();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.JobRunner.TestPoint = p =>
        {
            if (p == "tidied")
            {
                stopped.TrySetResult();
                _gate.Wait();
            }
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var store = new FileJobStore(_h.JobsFolder, new ListLogger());
        var saved = store.Find(job.Id)!;
        store.Save(saved with { Mp4 = saved.Mp4! with { NotKept = ["its owner (user 1000; the server's account may not give a file to another user, error 1)"] } });

        using var next = _h.NewRunner();
        await next.RecoverAsync(Ct);

        const string Note = "The new file couldn't keep the original's owner (user 1000; the server's account may not give a file to another user, error 1): it has the server's instead.";
        var ended = next.Find(job.Id)!;
        Assert.Equal(FileJobOutcomes.Written, ended.Outcome);
        Assert.EndsWith(Note, ended.Message, StringComparison.Ordinal);
        var entry = Assert.Single(await _h.Fixture.EntriesAsync(), e => e.FileWrite?.JobId == job.Id);
        Assert.Contains(Note, entry.Detail, StringComparison.Ordinal);
    }

    // A backup under a job's name that isn't the original the job recorded (another program put a file there) is
    // never deleted by the job's clean-up.
    [Fact]
    public async Task ABackupThatIsntTheOneRecorded_IsNeverDeleted()
    {
        var movie = _h.AddMp4Movie();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.JobRunner.TestPoint = p =>
        {
            if (p == "swapped")
            {
                stopped.TrySetResult();
                _gate.Wait();
            }
        };
        await _h.Service.CheckStartAsync(movie, Ct);
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var backup = Mp4Swap.BackupOf(movie.Path, job.Id);
        Assert.True(File.Exists(backup));
        await File.WriteAllTextAsync(backup, "someone else's", Ct);

        using var next = _h.NewRunner();
        await next.RecoverAsync(Ct);

        Assert.Equal("someone else's", await File.ReadAllTextAsync(backup, Ct));
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
