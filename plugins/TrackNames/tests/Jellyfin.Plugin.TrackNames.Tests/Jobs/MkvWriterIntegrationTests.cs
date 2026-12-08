using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The file jobs with the real mkvmerge, mkvpropedit and ffprobe, on MKV files each test makes in its own temporary
/// folder (by ffmpeg and by mkvmerge).
/// </summary>
/// <remarks>
/// A write and its undo, a cover attachment kept, a 200-character Unicode name, the
/// TITLE-tag refusal, and mkvpropedit killed mid-write again and again, with the file put back byte for byte each time,
/// during a job and at a restart: on a small file (backed up whole) and on a larger one (a head and a tail), a long name
/// written over short ones and short ones over a long one, a restore itself cut off, and a player opening the file during
/// the write. Skipped without MKVToolNix or ffmpeg. The counts are kept small; the <c>TR_*_ATTEMPTS</c> variables raise
/// them.
/// </remarks>
public sealed class MkvWriterIntegrationTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly TempDirectory _temp = new();
    private readonly ITestOutputHelper _output;
    private JobHarness? _harness;

    public MkvWriterIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private JobHarness H => _harness ??= new JobHarness(new ProbeRunner(), RealTools.MkvToolNix, RealTools.Ffprobe) { Reprobe = movie => RealTools.Rows(movie.Path) };

    public void Dispose()
    {
        _harness?.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task AnFfmpegMadeFile_IsWritten_JellyfinReadsTheName_AndTheUndoPutsTheOldNameBack_WithoutTheFlag()
    {
        RealTools.SkipUnlessThere();
        var movie = Movie(RealTools.MakeWithFfmpeg(_temp.Combine("made")));
        var before = RealTools.Identify(movie.Path).AudioTracks[1];
        Assert.Equal(("ENG - DOLBY", (bool?)null), (before.Name, before.FlagCommentary));

        var done = await H.WriteAsync(movie, (2, Ridley, "commentary"));

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        var written = RealTools.Identify(movie.Path).AudioTracks[1];
        Assert.Equal((Ridley, (bool?)true, before.Uid), (written.Name, written.FlagCommentary, written.Uid));
        Assert.Equal(Ridley, RealTools.Rows(movie.Path).Where(r => r.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio).ElementAt(1).Title);
        Assert.Equal(Ridley, H.Fixture.Titles(movie.Id)[1]);

        var entry = (await H.Fixture.EntriesAsync()).Last();
        await H.Service.UndoAsync(entry, Guid.Empty, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var undone = RealTools.Identify(movie.Path).AudioTracks[1];
        Assert.Equal("ENG - DOLBY", undone.Name);
        Assert.NotEqual(true, undone.FlagCommentary);
        Assert.Equal("ENG - DOLBY", H.Fixture.Titles(movie.Id)[1]);
        Assert.NotNull(H.Fixture.History.Find(entry.Id)!.UndoneBy);
    }

    [Fact]
    public async Task AnMkvmergeMadeFile_WithACover_KeepsTheCover_AndTakesA200CharacterUnicodeName()
    {
        RealTools.SkipUnlessThere();
        var movie = Movie(RealTools.MakeWithMkvmerge(_temp.Combine("made")));
        var name = string.Concat(Enumerable.Repeat("Kommentar — 監督の解説 ✓ ", 20))[..200];
        var attachments = RealTools.Run(MkvTools.Program(RealTools.MkvToolNix, "mkvmerge"), "--ui-language", "en", "-J", movie.Path);
        Assert.Contains("cover.jpg", attachments, StringComparison.Ordinal);

        await H.Service.CheckStartAsync(movie, Ct);
        var job = H.Service.StartWrite(movie, [new TrackNameChange(1, name, null)], Guid.Empty);
        var done = await H.EndedAsync(job.Id);

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        Assert.Equal(name, RealTools.Identify(movie.Path).AudioTracks[0].Name);
        Assert.Contains("cover.jpg", RealTools.Run(MkvTools.Program(RealTools.MkvToolNix, "mkvmerge"), "--ui-language", "en", "-J", movie.Path), StringComparison.Ordinal);
        Assert.Equal(name, H.Fixture.Titles(movie.Id)[0]);
    }

    [Fact]
    public async Task AFileWhoseTrackHasATitleTag_IsRefused_AndLeftAsItWas()
    {
        RealTools.SkipUnlessThere();
        var path = RealTools.MakeWithMkvmerge(_temp.Combine("made"));
        RealTools.AddTitleTag(path, 2, "Director's commentary");
        Assert.Equal("Director's commentary", RealTools.Identify(path).AudioTracks[1].TagTitle);
        var movie = Movie(path);
        var sha = Sha(movie.Path);

        var done = await H.WriteAsync(movie, (2, Ridley, "commentary"));

        Assert.Equal(FileJobOutcomes.Refused, done.Outcome);
        Assert.Equal([MkvTrackMatch.TitleTag], done.Refusals.Select(r => r.Code));
        Assert.Equal(sha, Sha(movie.Path));
    }

    // An MP4 and an MPEG transport stream named .mkv, with Jellyfin taking each for an MKV (the worst case): mkvmerge
    // reads another container, so it is refused by that, never by its name, and mkvpropedit never runs on it.
    [Theory]
    [InlineData("mp4", "MP4/QuickTime")]
    [InlineData("ts", "MPEG transport stream")]
    public async Task AFileNamedMkv_ThatMkvmergeReadsAsAnotherContainer_IsRefused_AndMkvpropeditNeverRuns(string kind, string type)
    {
        RealTools.SkipUnlessThere();
        var folder = _temp.Combine("made");
        var made = RealTools.MakeWithFfmpeg(folder);
        var source = Path.Combine(folder, "other." + kind);
        RealTools.Run(RealTools.Ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-i", made, "-map", "0:v", "-map", "0:a", "-c", "copy", "-f", kind == "ts" ? "mpegts" : "mp4", source);
        var runner = new RecordingRunner();
        using var h = new JobHarness(runner, RealTools.MkvToolNix, RealTools.Ffprobe) { Reprobe = movie => RealTools.Rows(movie.Path) };
        var movie = h.AddMovie("Gladiator", source);
        h.Fixture.Repository.Set(movie.Id, RealTools.Rows(movie.Path));
        Assert.Equal(".mkv", Path.GetExtension(movie.Path));
        Assert.Equal("mkv", movie.Container);
        var sha = Sha(movie.Path);

        var done = await h.WriteAsync(movie, (2, Ridley, "commentary"));

        Assert.Equal((FileJobOutcomes.Refused, MkvTrackMatch.NotMatroska), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("isn't a Matroska file, whatever its name says: MKVToolNix reads it as " + type + ".", done.Message, System.StringComparison.Ordinal);
        Assert.Contains("mkvmerge", runner.Programs());
        Assert.All(runner.Runs.Where(r => r.Program == "mkvpropedit"), r => Assert.Equal(["--version"], r.Arguments));
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task MkvpropeditKilledMidWrite_AgainAndAgain_TheFileIsWrittenOrPutBackByteForByte_EveryTime()
    {
        RealTools.SkipUnlessThere();
        var attempts = Attempts("TR_KILL_ATTEMPTS", 25);
        var source = RealTools.MakeWithFfmpeg(_temp.Combine("made"), seconds: 8);
        var original = Sha(source);
        int written = 0, restored = 0;
        for (var i = 0; i < attempts; i++)
        {
            var movie = Movie(source, "Kill" + i.ToString(CultureInfo.InvariantCulture));
            var limit = Random.Shared.Next(5, 120);
            H.Tools.WriteTimeLimit = TimeSpan.FromMilliseconds(limit);
            var done = await H.WriteAsync(movie, (2, Ridley + " " + i.ToString(CultureInfo.InvariantCulture), "commentary"));
            H.Tools.WriteTimeLimit = MkvTools.WriteTimeout;

            if (done.Outcome == FileJobOutcomes.Restored)
            {
                restored++;
                Assert.Equal(original, Sha(movie.Path));
            }
            else
            {
                Assert.Equal(FileJobOutcomes.Written, done.Outcome);
                written++;
                Assert.Equal(Ridley + " " + i.ToString(CultureInfo.InvariantCulture), RealTools.Identify(movie.Path).AudioTracks[1].Name);
            }

            File.Delete(movie.Path);
        }

        _output.WriteLine($"{attempts} kills: {restored} put back byte for byte, {written} written before the kill");
        Assert.Equal(attempts, restored + written);
        Assert.True(restored > 0, "No write was cut off.");
    }

    [Theory]
    [InlineData("small")]
    [InlineData("frontToEnd")]
    [InlineData("endToFront")]
    public async Task MkvpropeditKilledMidWrite_ThenARestart_TheRecoveryWritesOrPutsBackByteForByte_EveryTime(string file)
    {
        RealTools.SkipUnlessThere();
        var small = file == "small";
        var attempts = small ? Attempts("TR_RESTART_ATTEMPTS", 15) : Attempts("TR_LARGE_RESTART_ATTEMPTS", 4);
        var source = small ? RealTools.MakeWithFfmpeg(_temp.Combine("made"), seconds: 8) : Large(file);
        var original = Sha(source);
        var before = RealTools.Identify(source).AudioTracks[1];
        var uid = before.Uid!;
        int written = 0, restored = 0;
        for (var i = 0; i < attempts; i++)
        {
            var movie = Movie(source, "Restart" + i.ToString(CultureInfo.InvariantCulture));
            var name = small ? Ridley + " " + i.ToString(CultureInfo.InvariantCulture) : NameFor(file, i);
            var job = new FileJob
            {
                Id = Guid.NewGuid(),
                ItemId = movie.Id,
                ItemName = movie.Name,
                Path = movie.Path,
                CreatedUtc = DateTime.UtcNow,
                Tracks = [new FileJobTrack { AudioPosition = 2, Name = name, Kind = "commentary", Flag = FlagChange.Set, Uid = uid, OldName = before.Name, ShownBefore = before.Name }]
            };
            var folder = H.Jobs.FolderOf(job.Id);
            var tracks = (await H.Tools.IdentifyAsync(RealTools.MkvToolNix, movie.Path, Ct)).Tracks;
            var streams = (await H.Tools.ProbeAsync(movie.Path, Ct)).Streams;
            H.Jobs.Save(job with { State = FileJobState.Writing, Backup = MkvBackup.Take(movie.Path, folder), TracksBefore = tracks, StreamsBefore = streams });

            // The stop: mkvpropedit killed after a moment, and Jellyfin gone before it checked anything.
            H.Tools.WriteTimeLimit = TimeSpan.FromMilliseconds(small ? Random.Shared.Next(5, 120) : Random.Shared.Next(10, 150));
            await H.Tools.EditAsync(RealTools.MkvToolNix, movie.Path, [new MkvEdit(uid, name, FlagChange.Set)]);
            H.Tools.WriteTimeLimit = MkvTools.WriteTimeout;

            var runner = H.NewRunner();
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct);
            var done = runner.Find(job.Id)!;
            if (done.Outcome == FileJobOutcomes.Restored)
            {
                restored++;
                Assert.Equal(original, Sha(movie.Path));
            }
            else
            {
                Assert.Equal((FileJobState.Done, FileJobOutcomes.Written), (done.State, done.Outcome));
                written++;
                Assert.Equal(name, RealTools.Identify(movie.Path).AudioTracks[1].Name);
            }

            Assert.True(done.Recovered);
            runner.Dispose();
            File.Delete(movie.Path);
        }

        var lines = (await H.Fixture.EntriesAsync()).Count(e => e.Kind == HistoryKinds.Restored);
        _output.WriteLine($"{file}: {attempts} restarts: {restored} put back byte for byte, {written} finished and recorded");
        Assert.Equal(restored, lines);
        Assert.Equal(attempts, restored + written);
    }

    [Theory]
    [InlineData("frontToEnd")]
    [InlineData("endToFront")]
    public async Task ALargeFile_KilledMidWrite_IsWrittenOrPutBackByteForByte_EveryTime(string direction)
    {
        RealTools.SkipUnlessThere();
        var attempts = Attempts("TR_LARGE_KILL_ATTEMPTS", 6);
        var source = Large(direction);
        var original = Sha(source);
        int written = 0, restored = 0;
        for (var i = 0; i < attempts; i++)
        {
            var movie = Movie(source, "Large" + i.ToString(CultureInfo.InvariantCulture));
            var name = NameFor(direction, i);
            H.Tools.WriteTimeLimit = TimeSpan.FromMilliseconds(Random.Shared.Next(10, 150));
            var done = await H.WriteAsync(movie, (2, name, "commentary"));
            H.Tools.WriteTimeLimit = MkvTools.WriteTimeout;

            if (done.Outcome == FileJobOutcomes.Restored)
            {
                restored++;
                Assert.Equal(original, Sha(movie.Path));
            }
            else
            {
                Assert.Equal(FileJobOutcomes.Written, done.Outcome);
                written++;
                Assert.Equal(name, RealTools.Identify(movie.Path).AudioTracks[1].Name);
            }

            File.Delete(movie.Path);
        }

        _output.WriteLine($"{direction}, {new FileInfo(source).Length} bytes: {attempts} kills, {restored} put back byte for byte, {written} written before the kill");
        Assert.Equal(attempts, restored + written);
    }

    [Theory]
    [InlineData("frontToEnd")]
    [InlineData("endToFront")]
    public async Task ALargeFile_KilledMidWrite_ThenItsRestoreCutOff_ThenARestart_IsPutBackByteForByte(string direction)
    {
        RealTools.SkipUnlessThere();
        var attempts = Attempts("TR_LARGE_RESTORE_ATTEMPTS", 4);
        var source = Large(direction);
        var original = Sha(source);
        var uid = RealTools.Identify(source).AudioTracks[1].Uid!;
        for (var i = 0; i < attempts; i++)
        {
            var movie = Movie(source, "Cut" + i.ToString(CultureInfo.InvariantCulture));
            var name = NameFor(direction, i);
            var job = new FileJob
            {
                Id = Guid.NewGuid(),
                ItemId = movie.Id,
                ItemName = movie.Name,
                Path = movie.Path,
                CreatedUtc = DateTime.UtcNow,
                Tracks = [new FileJobTrack { AudioPosition = 2, Name = name, Kind = "commentary", Flag = FlagChange.Set, Uid = uid, OldName = RealTools.Identify(source).AudioTracks[1].Name }]
            };
            var folder = H.Jobs.FolderOf(job.Id);
            var backup = MkvBackup.Take(movie.Path, folder);
            H.Jobs.Save(job with { State = FileJobState.Writing, Backup = backup });
            H.Tools.WriteTimeLimit = TimeSpan.FromMilliseconds(Random.Shared.Next(10, 150));
            await H.Tools.EditAsync(RealTools.MkvToolNix, movie.Path, [new MkvEdit(uid, name, FlagChange.Set)]);
            H.Tools.WriteTimeLimit = MkvTools.WriteTimeout;

            // The restore starts and is cut off part way (as a kill would leave it), then Jellyfin starts again.
            H.Jobs.Save(job with { State = FileJobState.Restoring, Backup = backup });
            var stopAfter = Random.Shared.NextInt64(1, backup.Head + backup.Length - backup.TailStart);
            Assert.Throws<IOException>(() => MkvBackup.Restore(movie.Path, folder, backup, stopAfter));
            var runner = H.NewRunner();
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct);
            var done = runner.Find(job.Id)!;

            Assert.Equal((FileJobState.Failed, FileJobOutcomes.Restored), (done.State, done.Outcome));
            Assert.Equal(original, Sha(movie.Path));
            runner.Dispose();
            File.Delete(movie.Path);
        }

        _output.WriteLine($"{direction}: {attempts} restores cut off and done again at the restart, each byte for byte");
    }

    [Fact]
    public async Task APlayerOpeningTheFile_DuringAKilledWrite_DoesntStopTheRestore()
    {
        RealTools.SkipUnlessThere();
        var attempts = Attempts("TR_READER_ATTEMPTS", 8);
        using var runner = new HoldingRunner();
        using var harness = new JobHarness(runner, RealTools.MkvToolNix, RealTools.Ffprobe) { Reprobe = movie => RealTools.Rows(movie.Path) };
        var source = RealTools.MakeWithFfmpeg(_temp.Combine("made"), seconds: 8);
        var original = Sha(source);
        int written = 0, restored = 0;
        for (var i = 0; i < attempts; i++)
        {
            var movie = harness.AddMovie("Held" + i.ToString(CultureInfo.InvariantCulture), source);
            harness.Fixture.Repository.Set(movie.Id, RealTools.Rows(movie.Path));
            harness.Tools.WriteTimeLimit = TimeSpan.FromMilliseconds(Random.Shared.Next(10, 70));
            runner.HoldOn = movie.Path;
            var done = await harness.WriteAsync(movie, (2, "Commentary " + i.ToString(CultureInfo.InvariantCulture), "commentary"));
            harness.Tools.WriteTimeLimit = MkvTools.WriteTimeout;
            runner.Release();

            if (done.Outcome == FileJobOutcomes.Restored)
            {
                restored++;
                Assert.Equal(original, Sha(movie.Path));
            }
            else
            {
                Assert.True(done.Outcome == FileJobOutcomes.Written, done.Outcome + ": " + done.Message);
                written++;
            }
        }

        _output.WriteLine($"{attempts} kills with a reader open: {restored} put back byte for byte, {written} written before the kill");
    }

    private static int Attempts(string variable, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // The name a large-file attempt writes: a 1,400-character one over the short name (front to end: the track list
    // grows past its space and is moved to the end), or a short one over a 1,400-character one (end to front).
    private static string NameFor(string direction, int i)
        => direction == "frontToEnd" ? new string('L', 1400) + i.ToString(CultureInfo.InvariantCulture) : "Short " + i.ToString(CultureInfo.InvariantCulture);

    // The large file, its second audio track named with 1,400 characters first for the end-to-front direction (mkvpropedit
    // on the test's own file).
    private string Large(string direction)
    {
        var source = RealTools.MakeLarge(_temp.Combine("large-" + direction));
        if (direction == "endToFront")
        {
            var uid = RealTools.Identify(source).AudioTracks[1].Uid!;
            RealTools.Run(MkvTools.Program(RealTools.MkvToolNix, "mkvpropedit"), source, "--edit", "track:=" + uid, "--set", "name=" + new string('L', 1400));
        }

        var backup = MkvBackup.Take(source, _temp.Combine("probe-" + direction));
        _output.WriteLine($"{direction}: length {backup.Length}, head {backup.Head}, tail from {backup.TailStart}");
        Assert.True(backup.TailStart > backup.Head + (1L << 20), "The large file is backed up whole.");
        return source;
    }

    // A movie with its own copy of the file in the library folder, its rows as ffprobe reads them.
    private Movie Movie(string source, string name = "Gladiator")
    {
        var movie = H.AddMovie(name, source);
        H.Fixture.Repository.Set(movie.Id, RealTools.Rows(movie.Path));
        return movie;
    }

    // The real programs; while mkvpropedit runs, a reader opens the file a moment after it started, as direct play would
    // (Read, sharing ReadWrite and Delete), and keeps it open until released.
    private sealed class HoldingRunner : IProbeRunner, IDisposable
    {
        private readonly ProbeRunner _real = new();
        private FileStream? _held;

        public string? HoldOn { get; set; }

        public async Task<ProbeRun> RunAsync(string program, System.Collections.Generic.IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var run = _real.RunAsync(program, arguments, timeout, cancellationToken);
            // A write (its first argument is the file), not the version check.
            if (string.Equals(Path.GetFileNameWithoutExtension(program), "mkvpropedit", StringComparison.Ordinal) && HoldOn is { } path && arguments.Count > 0 && arguments[0] == path)
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                _held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }

            return await run.ConfigureAwait(false);
        }

        public void Release()
        {
            _held?.Dispose();
            _held = null;
            HoldOn = null;
        }

        public void Dispose() => Release();
    }
}
