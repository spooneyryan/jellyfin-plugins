using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Jobs;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// An MP4 write across a real kill of the process, run only by an outside script that sets <c>TR_KILLHOST_DIR</c> (with
/// <c>source.mp4</c> in it, the test's own file) and kills the test host alone, as a crash would, a random moment into
/// the job: through the copy, its check, the swap or the clean-up. The ffmpeg it runs must end with it (on Windows its
/// job object; the script looks for one still running). Phase 2 is the next start: the file's name must hold the
/// original byte for byte or the checked copy, with no <c>.tntmp</c> or <c>.tnbak</c> left.
/// </summary>
public sealed class Mp4KillHostTests
{
    private const string NewName = "Commentary with Ridley Scott";
    private readonly ITestOutputHelper _output;

    public Mp4KillHostTests(ITestOutputHelper output) => _output = output;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Dir => Environment.GetEnvironmentVariable("TR_KILLHOST_DIR") ?? string.Empty;

    [Fact]
    public async Task KillHostMp4_Phase1_TheWriteRuns_UntilKilled()
    {
        Assert.SkipWhen(Dir.Length == 0 || !File.Exists(Path.Combine(Dir, "source.mp4")), "Run by the kill script only.");
        RealTools.SkipUnlessFfmpeg();

        // Not disposed: phase 2 reads the files it holds; the script removes them.
        var harness = new JobHarness(new ProbeRunner(), null, RealTools.Ffprobe, new ProbeRunner(), RealTools.Ffmpeg);
        var source = Path.Combine(Dir, "source.mp4");
        var model = RealTools.ProbeMp4(source);
        var movie = harness.AddMp4Movie("KillHost", model, source, SyntheticMp4.Rows(model));
        await File.WriteAllTextAsync(Path.Combine(Dir, "path.txt"), movie.Path, Ct);
        await File.WriteAllTextAsync(Path.Combine(Dir, "original.sha"), Sha(movie.Path), Ct);
        await File.WriteAllTextAsync(Path.Combine(Dir, "original.json"), model.ToJsonString(), Ct);
        var store = new FileJobStore(Path.Combine(Dir, "jobs"), new ListLogger());
        using var runner = harness.NewRunner(store);
        var points = new List<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        runner.TestPoint = point =>
        {
            lock (points)
            {
                points.Add(point + "@" + clock.ElapsedMilliseconds);
                File.WriteAllText(Path.Combine(Dir, "points.txt"), string.Join(" ", points));
            }
        };
        await File.WriteAllTextAsync(Path.Combine(Dir, "ready.txt"), "ready", Ct);
        for (var w = 0; w < 3000 && !File.Exists(Path.Combine(Dir, "go.txt")); w++)
        {
            await Task.Delay(10, Ct);
        }

        clock.Restart();
        var job = runner.Enqueue(new FileJob
        {
            Id = Guid.NewGuid(),
            ItemId = movie.Id,
            ItemName = movie.Name,
            Path = movie.Path,
            Container = "mp4",
            CreatedUtc = DateTime.UtcNow,
            Tracks = [new FileJobTrack { AudioPosition = 2, Name = NewName, Flag = FlagChange.Set, Kind = "commentary" }]
        });
        var ended = await runner.WaitAsync(job.Id, j => j.IsFinished, Ct).WaitAsync(TimeSpan.FromMinutes(10), Ct);
        await File.WriteAllTextAsync(Path.Combine(Dir, "notkilled.txt"), ended.State + "/" + ended.Outcome + " in " + clock.ElapsedMilliseconds + " ms", Ct);
    }

    [Fact]
    public async Task KillHostMp4_Phase2_TheNextStart_LeavesTheOriginalOrTheCheckedCopy()
    {
        Assert.SkipWhen(Dir.Length == 0 || !File.Exists(Path.Combine(Dir, "ready.txt")), "Run by the kill script only.");
        RealTools.SkipUnlessFfmpeg();
        using var harness = new JobHarness(new ProbeRunner(), null, RealTools.Ffprobe, new ProbeRunner(), RealTools.Ffmpeg);
        var store = new FileJobStore(Path.Combine(Dir, "jobs"), new ListLogger());
        var path = await File.ReadAllTextAsync(Path.Combine(Dir, "path.txt"), Ct);
        var original = await File.ReadAllTextAsync(Path.Combine(Dir, "original.sha"), Ct);
        var before = Mp4Probe.Parse(await File.ReadAllTextAsync(Path.Combine(Dir, "original.json"), Ct))!;
        var job = store.All().SingleOrDefault();
        var atKill = Scene(path);
        string result;
        if (job is null)
        {
            // Killed before the job was saved: nothing was started.
            result = $"no job saved; at kill {atKill}";
            Assert.Equal(original, Sha(path));
        }
        else
        {
            using var runner = harness.NewRunner(store);
            runner.Start();
            await runner.Recovered.WaitAsync(TimeSpan.FromMinutes(10), Ct);
            var done = runner.Find(job.Id)!;
            var holds = Sha(path) == original ? "original" : Checked(path, before, done) ? "checked copy" : "SOMETHING ELSE";
            result = $"state at kill {job.State}; at kill {atKill}; after: {done.State}/{done.Outcome}; name holds the {holds}; after {Scene(path)}";
            Assert.NotEqual("SOMETHING ELSE", holds);
            Assert.NotEqual(FileJobState.NeedsAttention, done.State);
            Assert.True(done.IsFinished);
        }

        await File.WriteAllTextAsync(Path.Combine(Dir, "result.txt"), result, Ct);
        _output.WriteLine(result);
        Assert.True(Mp4Names.NoneBeside(path), ".tntmp or .tnbak left: " + string.Join(", ", Mp4Swap.LeftoversOf(path)));
    }

    // The file under the name is the job's checked copy: its fingerprint, and ffprobe reads the original with the new
    // name and the commentary disposition.
    private static bool Checked(string path, Mp4Probe before, FileJob done)
    {
        var now = Mp4Probe.Parse(RealTools.ProbeMp4(path).ToJsonString())!;
        return done.Mp4?.CopyFingerprint is { } fingerprint
            && fingerprint == Mp4Layout.Fingerprint(path)
            && Mp4Check.CompareCopy(before, now, new Dictionary<int, (string?, bool)> { [2] = (NewName, true) }) is null;
    }

    private static string Scene(string path)
        => string.Join(",", new[] { ("name", path), ("tnbak", Mp4Names.Backup(path)), ("tntmp", Mp4Names.Temp(path)) }.Select(f => f.Item1 + "=" + (File.Exists(f.Item2) ? new FileInfo(f.Item2).Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-")));

    private static string Sha(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
