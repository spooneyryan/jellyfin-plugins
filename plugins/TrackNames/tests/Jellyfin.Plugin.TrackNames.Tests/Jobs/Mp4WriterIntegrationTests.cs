using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The MP4 writer with Jellyfin's real ffmpeg and ffprobe, on MP4 and M4V files each test makes in its own temporary
/// folder: chapters, a cover, two audio tracks, a mov_text subtitle, languages, names, default flags and global tags,
/// with the index first and without; a write and its undo, everything but the asked change kept; a timecode track
/// refused; a track trimmed by its edit list and PCM audio refused once read; CBR AC-3 and E-AC-3 written with their
/// samples as they were; ffmpeg killed mid-copy and stopped at its time limit, again and again, the original untouched each time.
/// Skipped without ffmpeg (<c>TR_FFMPEG_DIR</c>).
/// </summary>
public sealed class Mp4WriterIntegrationTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private readonly TempDirectory _temp = new();
    private readonly ITestOutputHelper _output;
    private JobHarness? _harness;
    private KillingRunner? _runner;

    public Mp4WriterIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private JobHarness H => _harness ??= new JobHarness(new ProbeRunner(), null, RealTools.Ffprobe, _runner = new KillingRunner(), RealTools.Ffmpeg)
    {
        Reprobe = movie => SyntheticMp4.Rows(RealTools.ProbeMp4(movie.Path))
    };

    public void Dispose()
    {
        _harness?.Dispose();
        _temp.Dispose();
    }

    [Theory]
    [InlineData(false, ".mp4")]
    [InlineData(true, ".mp4")]
    [InlineData(true, ".m4v")]
    public async Task AFilmsMp4_GetsTheNewName_WithEverythingElseKept_AndTheUndoPutsTheOldNameBack(bool fastStart, string extension)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = RealTools.MakeMp4(_temp.Combine("made"), "film" + extension, fastStart: fastStart);
        var movie = Movie(source);
        var before = RealTools.ProbeMp4(movie.Path);
        var original = Sha(movie.Path);
        var times = Times();

        var done = await H.WriteAsync(movie, (2, Ridley, "commentary"));

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        _output.WriteLine(Timing(times, new FileInfo(movie.Path).Length));
        var after = RealTools.ProbeMp4(movie.Path);
        var (was, now) = (Mp4Probe.Parse(before.ToJsonString())!, Mp4Probe.Parse(after.ToJsonString())!);
        Assert.Equal((Ridley, true), (now.Audio[1].FileName, now.Audio[1].Comment));
        Assert.Null(Mp4Check.CompareCopy(was, now, new Dictionary<int, (string?, bool)> { [2] = (Ridley, true) }));
        Assert.Equal(["Opening", "Battle"], now.Chapters.Select(c => c.Title));
        Assert.Equal(("Gladiator", "A test film"), (now.Tags["title"], now.Tags["comment"]));
        Assert.Single(now.Streams, s => s.AttachedPicture);
        var subtitle = now.Streams.Single(s => s.CodecType == "subtitle");
        Assert.Equal(("English", true), (subtitle.FileName, subtitle.Flag("default")));
        Assert.Equal(extension == ".m4v" ? "M4V " : "isom", now.Tags["major_brand"]);
        Assert.Equal(fastStart, Mp4Layout.Read(movie.Path)!.FastStart);
        Assert.Equal(was.Tags["major_brand"], now.Tags["major_brand"]);
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
        Assert.Equal(new string?[] { null, Ridley }, H.Fixture.Titles(movie.Id));

        // Jellyfin's own reading of the file (its rows made again from ffprobe) shows the new name.
        H.ReadAgain(movie);
        Assert.Equal(Ridley, H.Fixture.Titles(movie.Id)[1]);

        var write = (await H.Fixture.EntriesAsync()).Last();
        await H.Service.UndoAsync(write, Guid.Empty, Ct).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        var undone = Mp4Probe.Parse(RealTools.ProbeMp4(movie.Path).ToJsonString())!;
        Assert.Equal(("ENG - DOLBY", false), (undone.Audio[1].FileName, undone.Audio[1].Comment));
        Assert.Null(Mp4Check.CompareCopy(was, undone, new Dictionary<int, (string?, bool)>()));
        Assert.NotEqual(original, Sha(movie.Path));
        Assert.Equal("ENG - DOLBY", H.Fixture.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task ANameClearedAndAnotherTrack_AreWrittenTogether()
    {
        RealTools.SkipUnlessFfmpeg();
        var movie = Movie(RealTools.MakeMp4(_temp.Combine("made")));

        var done = await H.WriteAsync(movie, (1, "Main", null), (2, string.Empty, null));

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        var now = Mp4Probe.Parse(RealTools.ProbeMp4(movie.Path).ToJsonString())!;
        Assert.Equal(("Main", (string?)null), (now.Audio[0].FileName, now.Audio[1].FileName));
        var titles = H.Fixture.Titles(movie.Id);
        Assert.Equal("Main", titles[0]);
        Assert.True(string.IsNullOrEmpty(titles[1]));
    }

    [Fact]
    public async Task ATimecodeTrack_IsRefused_AndTheFileLeftAsItWas()
    {
        RealTools.SkipUnlessFfmpeg();
        var movie = Movie(RealTools.MakeMp4(_temp.Combine("made"), timecode: true));
        var sha = Sha(movie.Path);

        var done = await H.WriteAsync(movie, (2, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.DataTrack), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("a timecode track", done.Message, StringComparison.Ordinal);
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // A file ffmpeg reads other than its index stores it, which a copy would store otherwise: an AAC track whose edit
    // list ends half way (ffmpeg's read leaves out the rest, and a copy loses it for good). Refused once the original is
    // read, before anything is copied.
    [Fact]
    public async Task ATrackTrimmedByItsEditList_IsRefused_OnceRead_BeforeAnyCopy()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = RealTools.MakeMp4(_temp.Combine("made"));
        Mp4Tables.TrimFirstAudio(source);
        var movie = Movie(source);
        var sha = Sha(movie.Path);
        var times = Times();

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.SampleLayout), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("The copy would change how this file's audio is stored: ffmpeg reads ", done.Message, StringComparison.Ordinal);
        Assert.Contains(" packets of audio track 1, where the file's index has ", done.Message, StringComparison.Ordinal);
        Assert.True(times.ContainsKey("read"), "not read");
        Assert.False(times.ContainsKey("writing-saved"), "copied");
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // PCM audio (ffmpeg reads it in chunks of samples, and its sample entry isn't one a copy is known to keep): refused
    // from the original's boxes, before it is read through.
    [Fact]
    public async Task PcmAudio_IsRefused_FromItsBoxes_BeforeTheRead()
    {
        RealTools.SkipUnlessFfmpeg();
        var movie = Movie(MakeAv(_temp.Combine("made"), "pcm.mp4", ["-c:a", "pcm_s16le"]));
        var sha = Sha(movie.Path);
        var times = Times();

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotKept), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("/stsd/", done.Message, StringComparison.Ordinal);
        Assert.False(times.ContainsKey("reading"), "read through");
        Assert.Equal(sha, Sha(movie.Path));
    }

    // An MPEG transport stream named .mp4, with Jellyfin taking it for an MP4 (the worst case): ffprobe reads mpegts, so
    // it is refused by that, never by its name, and ffmpeg never runs on it (it would remux the stream into an MP4).
    [Theory]
    [InlineData(".mp4")]
    [InlineData(".m4v")]
    public async Task AnMpegTsNamedMp4_IsRefused_AsNotAnMp4_AndFfmpegNeverRunsOnIt(string extension)
    {
        RealTools.SkipUnlessFfmpeg();
        var source = MakeAv(_temp.Combine("made"), "ts" + extension, ["-c:a", "aac", "-f", "mpegts"]);
        var model = RealTools.ProbeMp4(source);
        Assert.Equal("mpegts", (string?)model["format"]!["format_name"]);
        var runner = new RecordingRunner();
        using var h = new JobHarness(runner, null, RealTools.Ffprobe, runner, RealTools.Ffmpeg);
        var movie = h.AddMp4Movie("Film", model, source, SyntheticMp4.Rows(model), extension);
        Assert.Equal("mov,mp4,m4a,3gp,3g2,mj2", movie.Container);
        var sha = Sha(movie.Path);

        var done = await h.WriteAsync(movie, (1, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.NotMp4), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains("isn't an MP4, whatever its name says: ffprobe reads the file as mpegts (an MPEG transport stream)", done.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ffmpeg", runner.Programs());
        Assert.Contains("ffprobe", runner.Programs());
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // CBR AC-3 and E-AC-3 at 48 kHz, every frame 1536 bytes (stsz one sample size): ffmpeg reads one packet a frame, and
    // the copy keeps one sample a frame with the same sizes; only the last sample's duration is written as the others'.
    [Fact]
    public async Task CbrAc3AndEac3_AreWritten_OneSampleAFrame_TheSameSizesAndBytes()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = MakeAv(_temp.Combine("made"), "cbr.mp4", ["-map", "1", "-c:a:0", "ac3", "-b:a:0", "384k", "-ac:a:0", "6", "-c:a:1", "eac3", "-b:a:1", "384k", "-ac:a:1", "6"]);
        var movie = Movie(source);
        var before = Mp4Tables.Read(movie.Path);
        Assert.All(before.Where(t => t.Handler == "soun"), t => Assert.Equal(1536u, t.SampleSize));
        var read = await ReadAsync(movie.Path);

        var done = await H.WriteAsync(movie, (2, Ridley, null));

        Assert.Equal(FileJobOutcomes.Written, done.Outcome);
        var after = Mp4Tables.Read(movie.Path);
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Sizes, after[i].Sizes);
            Assert.Equal(before[i].Durations.SkipLast(1), after[i].Durations.SkipLast(1));
        }

        Assert.All(after.Where(t => t.Handler == "soun"), t => Assert.Equal(1536u, t.SampleSize));
        Assert.Null(Mp4Check.ComparePackets(read, await ReadAsync(movie.Path)));
        Assert.Equal(Ridley, Mp4Probe.Parse(RealTools.ProbeMp4(movie.Path).ToJsonString())!.Audio[1].FileName);
    }

    // Malignant's AC-3, made again: 448 kb/s frames (1792 bytes) stored back to back but labelled as samples of 1536
    // bytes, stts as many as stsz, no edit list, so the index looks whole. ffmpeg's mov reader sets its AC-3 parser on
    // (need_parsing full), so the read gives the stream's own frames, fewer than the index's samples, and a copy would
    // store them as those frames. Refused once read, before anything is copied.
    [Fact]
    public async Task Ac3StoredInSamplesThatArentItsFrames_AsInMalignant_IsRefused_BeforeAnyCopy()
    {
        RealTools.SkipUnlessFfmpeg();
        var source = MakeAv(_temp.Combine("made"), "malignant.mp4", ["-c:a", "ac3", "-b:a", "448k"]);
        var samples = Mp4Tables.RelabelFirstAudio(source);
        var audio = Mp4Tables.Read(source).Single(t => t.Handler == "soun");
        Assert.Equal((1536u, samples, samples), (audio.SampleSize, audio.Sizes.Count, audio.Durations.Count));
        var read = (await ReadAsync(source)).Single(r => r.Kind == "audio");
        _output.WriteLine($"{samples} samples of 1536 bytes; ffmpeg reads {read.Packets} packets of {read.Bytes} bytes");
        Assert.InRange(read.Packets, 1, samples - 1);
        var movie = Movie(source);
        var sha = Sha(movie.Path);
        var times = Times();

        var done = await H.WriteAsync(movie, (1, Ridley, null));

        Assert.Equal((FileJobOutcomes.Refused, Mp4Check.SampleLayout), (done.Outcome, done.Refusals.Single().Code));
        Assert.Contains(FormattableString.Invariant($"The copy would change how this file's audio is stored: ffmpeg reads {read.Packets} packets of audio track 1, where the file's index has {samples} frames"), done.Message, StringComparison.Ordinal);
        Assert.False(times.ContainsKey("writing-saved"), "copied");
        Assert.Equal(sha, Sha(movie.Path));
        Assert.Equal([Path.GetFileName(movie.Path)], Directory.GetFiles(Path.GetDirectoryName(movie.Path)!).Select(Path.GetFileName));
    }

    // ffmpeg killed by another program mid-copy, and stopped at the job's time limit, again and again: the copy is
    // deleted and the original is under its name byte for byte every time.
    [Theory]
    [InlineData("killed")]
    [InlineData("timeLimit")]
    public async Task FfmpegStoppedMidCopy_AgainAndAgain_LeavesTheOriginalByteForByte_EveryTime(string how)
    {
        RealTools.SkipUnlessFfmpeg();
        var attempts = Attempts("TR_MP4_KILL_ATTEMPTS", 4);
        var source = RealTools.MakeMp4(_temp.Combine("made"), big: true);
        var original = Sha(source);
        _output.WriteLine($"source: {new FileInfo(source).Length / (1024 * 1024)} MB");
        int stopped = 0, written = 0;
        for (var i = 0; i < attempts; i++)
        {
            var movie = Movie(source, "Kill" + i.ToString(CultureInfo.InvariantCulture));
            if (how == "killed")
            {
                _ = H;
                _runner!.KillAfterBytes = Random.Shared.NextInt64(1, 80) * 1024 * 1024;
            }
            else
            {
                H.Mp4.CopyTimeLimit = TimeSpan.FromMilliseconds(Random.Shared.Next(5, 150));
            }

            var times = Times();
            var done = await H.WriteAsync(movie, (2, Ridley + " " + i.ToString(CultureInfo.InvariantCulture), null));
            H.Mp4.CopyTimeLimit = null;
            if (done.Outcome == FileJobOutcomes.Written)
            {
                _output.WriteLine(Timing(times, new FileInfo(movie.Path).Length));
            }

            _runner!.KillAfterBytes = null;

            Assert.True(Mp4Names.NoneBeside(movie.Path));
            if (done.Outcome == FileJobOutcomes.Restored)
            {
                stopped++;
                Assert.Equal(original, Sha(movie.Path));
                Assert.Contains(how == "killed" ? "ffmpeg failed" : "didn't finish the copy within", done.Message, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(FileJobOutcomes.Written, done.Outcome);
                written++;
            }

            File.Delete(movie.Path);
        }

        _output.WriteLine($"{attempts} stops ({how}): {stopped} with the original untouched, {written} written before the stop");
        Assert.True(stopped > 0, "No copy was stopped.");
    }

    private static string Sha(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static int Attempts(string variable, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;

    // A film of four seconds: H.264 video, and a sine at 48 kHz as audio with the given arguments (one track unless they
    // map more).
    private static string MakeAv(string folder, string name, string[] audio)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        RealTools.Run(RealTools.Ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=4", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4", "-map", "0", "-map", "1", "-c:v", "libx264", "-preset", "ultrafast", .. audio, path]);
        return path;
    }

    // ffmpeg's read of a file whole, as the writer reads it.
    private static async Task<IReadOnlyList<Mp4PacketRead>> ReadAsync(string path)
    {
        var run = await new ProbeRunner().RunAsync(RealTools.Ffmpeg, Mp4PacketRead.Arguments(path), TimeSpan.FromMinutes(2), Ct);
        return Mp4PacketRead.Parse(run.ErrorTail) ?? throw new InvalidOperationException("ffmpeg's read had no statistics: " + run.Error);
    }

    private static string Timing(Dictionary<string, TimeSpan> times, long size)
        => FormattableString.Invariant($"{size / (1024.0 * 1024):0.0} MB: read {(times["read"] - times["reading"]).TotalSeconds:0.00} s, copy {(times["copied"] - times["writing-saved"]).TotalSeconds:0.00} s, check {(times["checked"] - times["verifying-saved"]).TotalSeconds:0.00} s, swap {(times["swapped"] - times["swapping-saved"]).TotalSeconds:0.00} s");

    // The times of the job's points.
    private Dictionary<string, TimeSpan> Times()
    {
        var times = new Dictionary<string, TimeSpan>();
        var clock = Stopwatch.StartNew();
        H.JobRunner.TestPoint = point => times[point] = clock.Elapsed;
        return times;
    }

    private Movie Movie(string source, string name = "Film")
    {
        var model = RealTools.ProbeMp4(source);
        return H.AddMp4Movie(name, model, source, SyntheticMp4.Rows(model), Path.GetExtension(source));
    }

    /// <summary>
    /// The real programs; ffmpeg run by this runner itself, so a test can kill it (as another program would) once the
    /// copy has written some bytes.
    /// </summary>
    private sealed class KillingRunner : IProbeRunner
    {
        private readonly ProbeRunner _real = new();

        public long? KillAfterBytes { get; set; }

        public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
            => _real.RunAsync(program, arguments, timeout, cancellationToken);

        public async Task<ProbeRun> RunWatchedAsync(string program, IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
        {
            // Only the copy is killed (ffmpeg's reads write nothing: "-f null -").
            if (KillAfterBytes is not { } after || !Path.GetFileNameWithoutExtension(program).Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) || arguments[^1] == "-")
            {
                return await _real.RunWatchedAsync(program, arguments, watch, cancellationToken).ConfigureAwait(false);
            }

            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var target = arguments[^1];
            while (!process.HasExited)
            {
                if (File.Exists(target) && new FileInfo(target).Length >= after)
                {
                    process.Kill();
                    break;
                }

                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new ProbeRun(process.ExitCode, await output.ConfigureAwait(false), false, await error.ConfigureAwait(false));
        }
    }
}
