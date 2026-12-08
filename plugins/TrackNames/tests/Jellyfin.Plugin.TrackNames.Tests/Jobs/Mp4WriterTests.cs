using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller.Entities.Movies;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The MP4 writer over a faked ffmpeg and synthetic MP4 files: the copy, its check, the swap and the records; each
/// refusal; every failure ending with the original under the file's name, untouched; a file another program changed
/// never deleted; a job that needs attention holding further writes off; the undo.
/// </summary>
public sealed class Mp4WriterTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly JobHarness _h = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeFfmpeg Fake => _h.FakeMp4!;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task AWrite_CopiesTheFileWithTheNewName_ChecksIt_SwapsItIn_AndJellyfinShowsIt()
    {
        var movie = _h.AddMp4Movie();
        await _h.Fixture.RenameAsync(movie, (2, "Main"), (3, "Kept"));
        var original = Sha(movie.Path);
        var states = new List<FileJobState>();
        _h.JobRunner.TestPoint = point => states.Add(_h.Jobs.All().Single().State);

        var done = await _h.WriteAsync(movie, (3, Ridley, "commentary"));

        Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (done.State, done.Outcome));
        Assert.Equal([FileJobState.Checking, FileJobState.Checking, FileJobState.Writing, FileJobState.Writing, FileJobState.Verifying, FileJobState.Verifying, FileJobState.Swapping, FileJobState.Swapping, FileJobState.Swapping, FileJobState.Recording, FileJobState.Recording], states);
        var copy = Fake.Runs.Single(r => r.Program == FakeFfmpeg.FfmpegPath && r.Arguments[^1] != "-").Arguments;
        var reads = Fake.Runs.Where(r => r.Program == FakeFfmpeg.FfmpegPath && r.Arguments[^1] == "-").Select(r => r.Arguments).ToList();
        Assert.Equal([Mp4PacketRead.Arguments(movie.Path), Mp4PacketRead.Arguments(Mp4Swap.TempOf(movie.Path, done.Id))], reads);
        Assert.Equal(["-metadata:s:a:1", "title=ENG - DOLBY", "-metadata:s:a:2", "title=" + Ridley, "-disposition:a:2", "+comment", "-metadata:s:s:0", "title=English", "-brand", "isom"], copy.Skip(16).Take(10));
        Assert.DoesNotContain("-movflags", copy);

        // The file under its name is the copy: the new name and flag, everything else as it was; nothing left beside it.
        var now = Mp4Probe.Parse(SyntheticMp4.Model(movie.Path)!.ToJsonString())!;
        Assert.Equal((Ridley, true), (now.Audio[2].FileName, now.Audio[2].Comment));
        Assert.Equal(("ENG - DOLBY", false), (now.Audio[1].FileName, now.Audio[1].Comment));
        Assert.NotEqual(original, Sha(movie.Path));
        Assert.True(Mp4Names.NoneBeside(movie.Path));
        Assert.Equal(["Gladiator.mp4"], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));

        // The kept name of track 3 is let go, Jellyfin shows the file's names, its time and size are the file's.
        var record = await _h.Fixture.RecordAsync(movie.Id);
        Assert.Equal([2], record!.Tracks.Select(t => t.AudioPosition));
        Assert.Equal(new string?[] { null, "Main", Ridley }, _h.Fixture.Titles(movie.Id));
        Assert.Equal(new FileInfo(movie.Path).Length, movie.Size);
        Assert.Equal(new FileInfo(movie.Path).LastWriteTimeUtc, movie.DateModified);
        var entry = (await _h.Fixture.EntriesAsync()).Last();
        Assert.Equal((HistoryWhere.File, Ridley, "Kept", "ENG - DOLBY"), (entry.Where, entry.NewName, entry.OldName, entry.FileWrite!.OldFileName));
        Assert.Equal((null, (bool?)false, (bool?)true), (entry.FileWrite!.Uid, entry.FileWrite.FlagBefore, entry.FileWrite.FlagAfter));

        // The watcher was kept off the file, the copy and the backup.
        foreach (var path in new[] { movie.Path, Mp4Swap.TempOf(movie.Path, done.Id), Mp4Swap.BackupOf(movie.Path, done.Id) })
        {
            _h.Monitor.Verify(m => m.ReportFileSystemChangeBeginning(path), Times.Once);
            _h.Monitor.Verify(m => m.ReportFileSystemChangeComplete(path, false), Times.Once);
        }

        Assert.Null(_h.JobRunner.ProgressOf(done.Id));
    }

    [Fact]
    public async Task AnM4V_WithItsIndexFirst_KeepsItFirst_AndItsBrand()
    {
        var model = SyntheticMp4.Gladiator();
        model["format"]!["tags"]!["major_brand"] = "M4V ";
        var movie = _h.AddMp4Movie("Alien", model, extension: ".m4v", fastStart: true);

        var done = await _h.WriteAsync(movie, (2, "Stereo", null));

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        var copy = Fake.Runs.Single(r => r.Program == FakeFfmpeg.FfmpegPath && r.Arguments[^1] != "-").Arguments.ToList();
        Assert.Equal("+faststart", copy[copy.IndexOf("-movflags") + 1]);
        Assert.Equal("M4V ", copy[copy.IndexOf("-brand") + 1]);
        Assert.Equal(Mp4Swap.TempOf(movie.Path, done.Id), copy[^1]);
        Assert.EndsWith(".tntmp-" + done.Id.ToString("N")[..8] + ".m4v", copy[^1], StringComparison.Ordinal);
        Assert.True(Mp4Layout.Read(movie.Path)!.FastStart);
        Assert.Equal("Stereo", _h.Fixture.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task AnUndo_CopiesAgainWithTheOldName_AndPutsTheFlagBack()
    {
        var movie = _h.AddMp4Movie();
        await _h.WriteAsync(movie, (3, Ridley, "commentary"));
        var write = (await _h.Fixture.EntriesAsync()).Last();

        var undo = await _h.Service.UndoAsync(write, Guid.Empty, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        var now = Mp4Probe.Parse(SyntheticMp4.Model(movie.Path)!.ToJsonString())!;
        Assert.Equal(("ENG - DOLBY", false), (now.Audio[2].FileName, now.Audio[2].Comment));
        Assert.Equal((HistoryWhere.File, (Guid?)write.Id), (undo.Where, undo.UndoOf));
        Assert.Equal("ENG - DOLBY", _h.Fixture.Titles(movie.Id)[2]);
        Assert.Equal(2, Fake.Copies);

        // Undoing the write again: the track has the old name now, not the one the write left.
        var again = await Assert.ThrowsAsync<PluginException>(() => _h.Service.UndoAsync(write, Guid.Empty, Ct));
        Assert.NotNull(again.Code);
    }

    [Fact]
    public async Task AnUndo_OfATrackNamesdInTheFileSince_IsRefused_WithNothingCopied()
    {
        var movie = _h.AddMp4Movie();
        await _h.WriteAsync(movie, (3, Ridley, null));
        var write = (await _h.Fixture.EntriesAsync()).Last();
        var model = SyntheticMp4.Model(movie.Path)!;
        model["streams"]![3]!["tags"]!["title"] = "Somebody";
        SyntheticMp4.Write(movie.Path, model);
        _h.Reprobe = _ => SyntheticMp4.Rows(model);
        _h.ReadAgain(movie);

        var refused = await Assert.ThrowsAsync<PluginException>(() => _h.Service.UndoAsync(write, Guid.Empty, Ct));

        Assert.Equal(FileRefusals.RenamedSince, refused.Code);
        Assert.Equal(1, Fake.Copies);
    }

    [Theory]
    [InlineData("exit", "ffmpeg failed (exit code 1): Error writing trailer")]
    [InlineData("hang", "didn't finish the copy within")]
    [InlineData("stall", "read and wrote nothing for 3 minutes")]
    [InlineData("spoil", "audio stream 1's language is eng in the original and fre in the copy")]
    [InlineData("short", "the copy doesn't read as the original: video stream 0 of the copy reads 2499 packets (249900 bytes), and of the original 2500 (250000 bytes)")]
    public async Task ACopyThatFails_OrDoesntCheckOut_IsDeleted_AndTheFileWasNeverTouched(string fault, string why)
    {
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        var written = File.GetLastWriteTimeUtc(movie.Path);
        switch (fault)
        {
            case "exit":
                Fake.ExitCode = 1;
                break;
            case "hang":
                Fake.Hangs = true;
                break;
            case "stall":
                Fake.Stalls = true;
                break;
            case "spoil":
                Fake.Spoil = m => m["streams"]![1]!["tags"]!["language"] = "fre";
                break;
            default:
                Fake.ShortPackets = 1;
                break;
        }

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
        Assert.Contains(why, done.Message, StringComparison.Ordinal);
        Assert.Contains("The file itself was never changed.", done.Message, StringComparison.Ordinal);
        Assert.Equal((original, written), (Sha(movie.Path), File.GetLastWriteTimeUtc(movie.Path)));
        Assert.True(Mp4Names.NoneBeside(movie.Path));
        Assert.Equal("ENG - DOLBY", _h.Fixture.Titles(movie.Id)[2]);
        var entries = (await _h.Fixture.EntriesAsync()).Where(e => e.FileWrite?.JobId == done.Id).ToList();
        Assert.Equal(HistoryKinds.Restored, Assert.Single(entries).Kind);
    }

    [Fact]
    public async Task TheSpace_IsCheckedAgain_RightBeforeTheCopy()
    {
        var movie = _h.AddMp4Movie();
        await _h.Service.CheckStartAsync(movie, Ct);
        _h.FreeBytes = 1L << 29;
        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);

        var done = await _h.EndedAsync(job.Id);

        Assert.Equal((FileJobOutcomes.Refused, FileRefusals.NotEnoughSpace), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("its drive needs 1.0 GB free", done.Message, StringComparison.Ordinal);
        Assert.Equal(0, Fake.Copies);
    }

    // The drive has just what the check before the copy asks for; the copy then takes about the file's size of it, as
    // a real copy does. The checks after the copy don't count the space again (the copy is already there): written.
    [Fact]
    public async Task JustEnoughSpaceBeforeTheCopy_IsEnough_TheCopyItselfNotCountedAfter()
    {
        var movie = _h.AddMp4Movie();
        var size = new FileInfo(movie.Path).Length;
        var start = FileWriteCheck.SpaceNeeded(size) + 1000;
        _h.FreeBytes = start;
        Fake.MidCopy = _ => _h.FreeBytes = start - size;

        var job = _h.Service.StartWrite(movie, [new TrackNameChange(3, Ridley, null)], Guid.Empty);
        var done = await _h.EndedAsync(job.Id);

        Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
        Assert.Equal(Ridley, _h.Fixture.Titles(movie.Id)[2]);
    }

    [Fact]
    public async Task ALeftoverCopyOrBackup_BesideTheFile_IsRefused_AndLeftAlone()
    {
        var movie = _h.AddMp4Movie();
        var leftover = Mp4Swap.BackupOf(movie.Path);
        await File.WriteAllTextAsync(leftover, "someone's", Ct);

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, FileRefusals.LeftoverFiles), (done.Outcome, done.Refusals.Single().Code));
        Assert.Equal("someone's", await File.ReadAllTextAsync(leftover, Ct));
        Assert.Equal(0, Fake.Copies);
    }

    [Fact]
    public async Task ATimecodeTrack_IsRefused()
    {
        var model = SyntheticMp4.Gladiator();
        model["streams"]!.AsArray().Add(SyntheticMp4.Stream(6, "data", null, "tmcd", frames: 1));
        var movie = _h.AddMp4Movie(model: model);

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.DataTrack), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("a timecode track", done.Message, StringComparison.Ordinal);
        Assert.Equal(0, Fake.Copies);
    }

    [Fact]
    public async Task AFileFfprobeReadsAsMpegTs_IsRefused_WithNothingReadOrCopied_EvenWithAnMp4sBoxes()
    {
        // The worst case: Jellyfin says MP4 and the file starts like one, but ffprobe reads a transport stream.
        var model = SyntheticMp4.Gladiator();
        model["format"]!["format_name"] = "mpegts";
        var movie = _h.AddMp4Movie(model: model);
        var original = Sha(movie.Path);

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotMp4), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("ffprobe reads the file as mpegts (an MPEG transport stream)", done.Message, StringComparison.Ordinal);
        Assert.Equal((0, 0), (Fake.Copies, Fake.Reads));
        Assert.Equal(original, Sha(movie.Path));
        Assert.Equal(["Gladiator.mp4"], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ATrackReadOtherThanItsIndexStoresIt_IsRefused_BeforeAnyCopy()
    {
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        Fake.TrimmedAudio = 601;

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.SampleLayout), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("The copy would change how this file's audio is stored: ffmpeg reads 4099 packets of audio track 1, where the file's index has 4700 frames", done.Message, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was changed.", done.Message, StringComparison.Ordinal);
        Assert.Equal((0, 1), (Fake.Copies, Fake.Reads));
        Assert.Equal(original, Sha(movie.Path));
        Assert.Equal(["Gladiator.mp4"], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AFileFfmpegCantReadThrough_IsRefused_BeforeAnyCopy()
    {
        var movie = _h.AddMp4Movie();
        Fake.ReadFails = true;

        var done = await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, FileRefusals.ProbeFailed), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("ffmpeg couldn't read the file through (exit code 1): ", done.Message, StringComparison.Ordinal);
        Assert.EndsWith("Invalid data found when processing input. Nothing was changed.", done.Message, StringComparison.Ordinal);
        Assert.Equal(0, Fake.Copies);
    }

    [Fact]
    public async Task AFileWhoseTracksArentJellyfins_IsRefused()
    {
        var model = SyntheticMp4.Gladiator();
        var movie = _h.AddMp4Movie(model: model, rows: SyntheticMp4.Rows(model).Where(r => r.Index != 3).ToArray());

        var done = await _h.WriteAsync(movie, (2, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.TracksDiffer), (done.Outcome, done.Refusals.Single().Code));
    }

    [Fact]
    public async Task NamesTheFileHasAlready_WriteNothing()
    {
        var movie = _h.AddMp4Movie();

        var done = await _h.WriteAsync(movie, (2, "ENG - DOLBY", null));

        Assert.Equal((FileJobState.Done, FileJobOutcomes.NoChange), (done.State, done.Outcome));
        Assert.Equal(0, Fake.Copies);
    }

    [Fact]
    public async Task ASwapThatFails_PutsTheOriginalBack_AndDeletesTheCopy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rename a file another program holds.");
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        FileStream? held = null;
        _h.JobRunner.TestPoint = point =>
        {
            if (point == "swap:Swap")
            {
                // A player opened the file (without letting it be renamed) as the swap began.
                held = new FileStream(movie.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            else if (point.StartsWith("putback:", StringComparison.Ordinal))
            {
                held?.Dispose();
            }
        };

        try
        {
            var done = await _h.WriteAsync(movie, (3, Ridley, null));

            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
            Assert.Contains("the copy couldn't be swapped in", done.Message, StringComparison.Ordinal);
            Assert.Equal(original, Sha(movie.Path));
            Assert.True(Mp4Names.NoneBeside(movie.Path));
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task AFileChangedByAnotherProgram_DuringTheSwap_IsNeverDeleted_AndTheOriginalIsKeptBesideIt()
    {
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        _h.JobRunner.TestPoint = point =>
        {
            if (point == "swapped")
            {
                using var file = new FileStream(movie.Path, FileMode.Append);
                file.Write(new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'r', (byte)'e', (byte)'e' });
            }
        };

        var done = await _h.WriteAsync(movie, (3, Ridley, null));
        var changed = Sha(movie.Path);

        Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed), (done.State, done.Outcome));
        Assert.Contains("isn't the checked copy after the swap", done.Message, StringComparison.Ordinal);
        Assert.Equal(original, Sha(Mp4Names.Backup(movie.Path)));
        Assert.True(_h.JobRunner.KeepsBackup(done));

        // No other write goes into the file until the job is settled; another start leaves it as it is.
        Assert.Equal(FileRefusals.NeedsAttention, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.CheckStartAsync(movie, Ct))).Code);
        using (var restarted = _h.NewRunner())
        {
            await restarted.RecoverAsync(Ct);
            Assert.Equal(FileJobState.NeedsAttention, restarted.Find(done.Id)!.State);
        }

        Assert.Equal((changed, original), (Sha(movie.Path), Sha(Mp4Names.Backup(movie.Path))));

        // Keeping the file as it is now deletes the original and the copy beside it, and lets writes go into it again.
        var kept = await _h.Service.KeepFileAsync(done.Id, Guid.Empty, Ct);
        Assert.Equal(FileJobOutcomes.BackupDiscarded, kept.Outcome);
        Assert.Equal(changed, Sha(movie.Path));
        Assert.True(Mp4Names.NoneBeside(movie.Path));
        Assert.Null(_h.JobRunner.HoldingBackupFor(movie.Path));
    }

    [Fact]
    public async Task AnOriginalThatCouldntBePutBack_NeedsAttention_AndTryingAgainPutsItBack()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to rename a file another program holds.");
        var movie = _h.AddMp4Movie();
        var original = Sha(movie.Path);
        string? copy = null;
        FileStream? held = null;
        _h.JobRunner.TestPoint = point =>
        {
            if (point == "swapped")
            {
                // The check under the name fails (ffprobe can't read it), and an indexer holds the original's .tnbak.
                Fake.OnProbe = _ => throw new IOException("ffprobe crashed");
                copy = Sha(movie.Path);
                held = new FileStream(Mp4Names.Backup(movie.Path), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        };

        try
        {
            var done = await _h.WriteAsync(movie, (3, Ridley, null));

            Assert.Equal((FileJobState.NeedsAttention, FileJobOutcomes.RestoreFailed), (done.State, done.Outcome));
            Assert.Contains("Track Names tries again at each start", done.Message, StringComparison.Ordinal);

            // The name was never without a file: the checked copy is still there, the original beside it.
            Assert.Equal((copy, original), (Sha(movie.Path), Sha(Mp4Names.Backup(movie.Path))));
            var dto = _h.Service.List(movie.Id).Single();
            Assert.Equal((false, true), (dto.Written, dto.BackupKept));

            // Another program deleted the file meanwhile: keeping "the file as it is" would keep no file, so it is refused.
            File.Delete(movie.Path);
            Assert.Equal(FileRefusals.FileMissing, (await Assert.ThrowsAsync<PluginException>(() => _h.Service.KeepFileAsync(done.Id, Guid.Empty, Ct))).Code);

            await held!.DisposeAsync();
            Fake.OnProbe = null;
            var retried = await _h.Service.RetryRestoreAsync(done.Id, Guid.Empty, Ct);

            Assert.Equal(FileJobOutcomes.Restored, retried.Outcome);
            Assert.Equal(original, Sha(movie.Path));
            Assert.True(Mp4Names.NoneBeside(movie.Path));
            var kinds = (await _h.Fixture.EntriesAsync()).Where(e => e.FileWrite?.JobId == done.Id).Select(e => e.Kind).ToList();
            Assert.Equal([HistoryKinds.RestoreFailed, HistoryKinds.Restored], kinds);
        }
        finally
        {
            if (held is not null)
            {
                await held.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task TheProgress_OfTheCopy_IsShown_WhileItRuns()
    {
        var movie = _h.AddMp4Movie();
        FileJobProgress? during = null;
        Jellyfin.Plugin.TrackNames.Api.Models.TrackNamesFileJobDto? dto = null;
        Fake.MidCopy = _ =>
        {
            var job = _h.Jobs.All().Single();
            during = _h.JobRunner.ProgressOf(job.Id);
            dto = _h.Service.Get(job.Id);
        };

        await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal(FileJobState.Writing, during!.State);
        Assert.InRange(during.Percent!.Value, 45, 50);
        Assert.True(during.EstimatedSeconds >= 1);
        Assert.Equal(("mp4", during.Percent, "Writing"), (dto!.Container, dto.Percent, dto.State));
    }

    [Fact]
    public async Task TheProgress_OfTheReadsOfTheOriginalAndTheCopy_IsShown_WhileTheyRun()
    {
        var movie = _h.AddMp4Movie();
        var seen = new List<(FileJobProgress? Progress, Jellyfin.Plugin.TrackNames.Api.Models.TrackNamesFileJobDto Dto)>();
        Fake.OnRead = _ =>
        {
            var job = _h.Jobs.All().Single();
            seen.Add((_h.JobRunner.ProgressOf(job.Id), _h.Service.Get(job.Id)));
        };

        await _h.WriteAsync(movie, (3, Ridley, null));

        Assert.Equal(2, seen.Count);
        Assert.Equal((FileJobState.Checking, "Checking"), (seen[0].Progress!.State, seen[0].Dto.State));
        Assert.InRange(seen[0].Dto.Percent!.Value, 45, 50);
        Assert.Equal((FileJobState.Verifying, "Verifying"), (seen[1].Progress!.State, seen[1].Dto.State));
        Assert.InRange(seen[1].Dto.Percent!.Value, 45, 50);
        Assert.True(seen[0].Dto.EstimatedSeconds >= 1);
        Assert.Equal(seen[0].Dto.EstimatedSeconds, seen[1].Dto.EstimatedSeconds);
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
