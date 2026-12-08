using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Candidates;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// The flag probe: Jellyfin's ffprobe on candidate files only, read-only, with a timeout and at most two at once.
/// </summary>
public sealed class DispositionProbeTests : IDisposable
{
    private const string Output = """
        {
            "programs": [],
            "streams": [
                { "index": 1, "disposition": { "comment": 0, "visual_impaired": 0 } },
                { "index": 2, "disposition": { "comment": 1, "visual_impaired": 0 } },
                { "index": 3, "disposition": { "comment": 0, "visual_impaired": 1 } }
            ]
        }
        """;

    private readonly TempDirectory _temp = new();
    private readonly string _file;
    private readonly string _ffprobe;

    public DispositionProbeTests()
    {
        _file = _temp.CreateFile("Gladiator (2000).mkv");
        _ffprobe = _temp.CreateFile("ffprobe.exe");
    }

    [Fact]
    public void Arguments_ReadOnlyTheAudioDispositions_TheFileAsOneArgument()
    {
        const string path = @"C:mediaAmélie ""Director's"" (2001)Amélie.mkv";

        Assert.Equal(
            ["-v", "error", "-hide_banner", "-select_streams", "a", "-show_entries", "stream=index:stream_disposition=comment,visual_impaired", "-of", "json", "-i", path],
            DispositionProbe.Arguments(path));
    }

    [Fact]
    public void Parse_GivesTheFlags_ByAudioPosition()
    {
        var result = DispositionProbe.Parse(Output, 3);

        Assert.Equal(ProbeOutcomes.Ok, result.Outcome);
        Assert.Equal([2], result.Flags!.Commentary);
        Assert.Equal([3], result.Flags.VisualImpaired);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void Parse_AnotherTrackCountThanJellyfins_GivesNoFlags(int expected)
    {
        var result = DispositionProbe.Parse(Output, expected);

        Assert.Equal(ProbeOutcomes.Mismatch, result.Outcome);
        Assert.Null(result.Flags);
        Assert.Contains("3 audio tracks", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"streams\": [")]
    public void Parse_NotJson_Failed(string output)
    {
        Assert.Equal(ProbeOutcomes.Failed, DispositionProbe.Parse(output, 3).Outcome);
    }

    [Fact]
    public void Parse_NoStreams_OkOnlyForAFileWithoutAudio()
    {
        Assert.Equal(ProbeOutcomes.Ok, DispositionProbe.Parse("{}", 0).Outcome);
        Assert.Equal(ProbeOutcomes.Mismatch, DispositionProbe.Parse(string.Empty, 2).Outcome);
        Assert.Equal(ProbeOutcomes.Ok, DispositionProbe.Parse("{\"streams\":[{\"index\":1},{\"index\":2,\"disposition\":{\"comment\":\"1\"}}]}", 2).Outcome);
        Assert.Empty(DispositionProbe.Parse("{\"streams\":[{\"index\":1},{\"index\":2,\"disposition\":{\"comment\":\"1\"}}]}", 2).Flags!.Commentary);
    }

    // A full path on the system the tests run on: a drive letter's or a share's on Windows, one from / on Linux.
    [Theory]
    [InlineData(@"C:\media\movie.mkv", true, false)]
    [InlineData(@"\\server\share\movie.mkv", true, false)]
    [InlineData("C:/media/movie.mkv", true, false)]
    [InlineData("/media/movie.mkv", false, true)]
    [InlineData("//server/share/movie.mkv", true, true)]
    [InlineData(@"media\movie.mkv", false, false)]
    [InlineData("media/movie.mkv", false, false)]
    [InlineData(@"C:movie.mkv", false, false)]
    [InlineData(@"\\?\C:\media\movie.mkv", false, false)]
    [InlineData(@"\\.\C:\media\movie.mkv", false, false)]
    [InlineData(@"\??\C:\media\movie.mkv", false, false)]
    [InlineData("//?/C:/media/movie.mkv", false, false)]
    [InlineData("http://example.com/movie.mkv", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void IsProbeablePath_OnlyAFullLocalPath(string? path, bool onWindows, bool onLinux)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), "Windows' and Linux's paths.");
        Assert.Equal(OperatingSystem.IsWindows() ? onWindows : onLinux, DispositionProbe.IsProbeablePath(path));
    }

    [Fact]
    public async Task ProbeAsync_RunsFfprobe_AndReadsItsOutput()
    {
        var runner = new FakeRunner((_, _) => new ProbeRun(0, Output, false, null));
        using var probe = Probe(runner);

        var result = await probe.ProbeAsync(_file, 3, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcomes.Ok, result.Outcome);
        var call = Assert.Single(runner.Calls);
        Assert.Equal(_ffprobe, call.Program);
        Assert.Equal(_file, call.Arguments[^1]);
        Assert.Equal(TimeSpan.FromSeconds(30), call.Timeout);
    }

    [Fact]
    public async Task ProbeAsync_AMissingFile_IsNotProbed()
    {
        var runner = new FakeRunner((_, _) => new ProbeRun(0, Output, false, null));
        using var probe = Probe(runner);

        var missing = await probe.ProbeAsync(_temp.Combine("gone.mkv"), 3, TestContext.Current.CancellationToken);
        var url = await probe.ProbeAsync("http://example.com/movie.mkv", 3, TestContext.Current.CancellationToken);
        var none = await probe.ProbeAsync(null, 3, TestContext.Current.CancellationToken);

        Assert.All([missing, url, none], r => Assert.Equal(ProbeOutcomes.NotAFile, r.Outcome));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData(@"\\server\share\movie.mkv", DriveType.Fixed, true)]
    [InlineData(@"\\server\share\movie.mkv", DriveType.Network, true)]
    [InlineData("//server/share/movie.mkv", DriveType.Fixed, true)]
    [InlineData(@"\/server\share\movie.mkv", DriveType.Fixed, true)]
    [InlineData(@"C:\media\movie.mkv", DriveType.Fixed, false)]
    [InlineData(@"C:\media\movie.mkv", DriveType.Removable, false)]
    [InlineData(@"C:\media\movie.mkv", DriveType.Unknown, false)]
    public void IsNetworkPath_SharesAlways_ADriveByItsType(string path, DriveType type, bool network)
    {
        Assert.Equal(network, DispositionProbe.IsNetworkPath(path, _ => type));
    }

    [Fact]
    public void IsNetworkPath_AMappedNetworkDrive_OnWindows()
    {
        var asked = new List<string>();
        DriveType Type(string root)
        {
            asked.Add(root);
            return root == @"N:\" ? DriveType.Network : DriveType.Fixed;
        }

        Assert.Equal(OperatingSystem.IsWindows(), DispositionProbe.IsNetworkPath(@"n:\movies\movie.mkv", Type));
        Assert.False(DispositionProbe.IsNetworkPath(@"C:\movies\movie.mkv", Type));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal([@"N:\", @"C:\"], asked);
        }
    }

    // On Linux the mount's type is asked with the whole path; a mount whose type can't be told counts as the network (the
    // list of mounts couldn't be read). Windows' answers stay Windows' (above), on any system the tests run on.
    [Theory]
    [InlineData("/mnt/nas/movie.mkv", DriveType.Network, true)]
    [InlineData("/mnt/nas/movie.mkv", DriveType.Unknown, true)]
    [InlineData("/srv/media/movie.mkv", DriveType.Fixed, false)]
    [InlineData("/srv/media/movie.mkv", DriveType.Removable, false)]
    [InlineData("/srv/media/movie.mkv", DriveType.Ram, false)]
    [InlineData("//server/share/movie.mkv", DriveType.Fixed, true)]
    [InlineData(@"C:\media\movie.mkv", DriveType.Network, false)]
    public void IsNetworkPath_OnLinux_TheMountsType_AndAnUnknownOneFailsSafe(string path, DriveType type, bool network)
    {
        var asked = new List<string>();
        DriveType Type(string pathOrRoot)
        {
            asked.Add(pathOrRoot);
            return type;
        }

        Assert.Equal(network, DispositionProbe.IsNetworkPath(path, Type, windows: false, linux: true));
        string[] mountAsked = path.StartsWith("/m", StringComparison.Ordinal) || path.StartsWith("/s", StringComparison.Ordinal) ? [path] : [];
        Assert.Equal(mountAsked, asked);

        // On Windows the same path's drive answers, and an unknown drive isn't a share; elsewhere only //server/share counts.
        Assert.Equal(path.StartsWith("//", StringComparison.Ordinal), DispositionProbe.IsNetworkPath(path, _ => DriveType.Unknown, windows: true, linux: false));
        Assert.Equal(path.StartsWith("//", StringComparison.Ordinal), DispositionProbe.IsNetworkPath(path, Type, windows: false, linux: false));
    }

    [Fact]
    public async Task ProbeAsync_OnTheNetwork_IsNotProbed_AndTheFileIsNotLookedAt()
    {
        var runner = new FakeRunner((_, _) => new ProbeRun(0, Output, false, null));
        using var probe = new DispositionProbe(() => _ffprobe, runner, new ListLogger(), _ => DriveType.Network);

        // The share doesn't exist: a look at it would say NotAFile (or hang on a real one); NotLocal comes first.
        var share = await probe.ProbeAsync(OperatingSystem.IsWindows() ? @"\\nowhere.invalid\share\movie.mkv" : "//nowhere.invalid/share/movie.mkv", 3, TestContext.Current.CancellationToken);

        // A file on a mapped network drive (Windows) or in a network mount (Linux), as the drive's or mount's type says.
        var mapped = await probe.ProbeAsync(_file, 3, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcomes.NotLocal, share.Outcome);
        Assert.Null(share.Flags);
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? ProbeOutcomes.NotLocal : ProbeOutcomes.Ok, mapped.Outcome);
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? 0 : 1, runner.Calls.Count);
    }

    [Fact]
    public void ProbeRunner_Outcome_ANormalExit_RacingTheTimer_IsOk()
    {
        var raced = ProbeRunner.Outcome(0, killedByTimer: true, "{}", " ");
        var killed = ProbeRunner.Outcome(-1, killedByTimer: true, "partial", "x");
        var failed = ProbeRunner.Outcome(1, killedByTimer: false, string.Empty, " bad input \n");
        var ok = ProbeRunner.Outcome(0, killedByTimer: false, "{}", string.Empty);

        Assert.Equal(new ProbeRun(0, "{}", false, string.Empty), raced);
        Assert.Equal(new ProbeRun(-1, string.Empty, true, null), killed);
        Assert.Equal(new ProbeRun(1, string.Empty, false, "bad input"), failed);
        Assert.Equal(new ProbeRun(0, "{}", false, string.Empty), ok);
    }

    [Fact]
    public async Task ProbeAsync_WithoutJellyfinsFfprobe_IsNotProbed()
    {
        var runner = new FakeRunner((_, _) => new ProbeRun(0, Output, false, null));
        using var empty = new DispositionProbe(() => null, runner, new ListLogger(), Local);
        using var gone = new DispositionProbe(() => _temp.Combine("nothing.exe"), runner, new ListLogger(), Local);

        Assert.Equal(ProbeOutcomes.NoProbe, (await empty.ProbeAsync(_file, 3, TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(ProbeOutcomes.NoProbe, (await gone.ProbeAsync(_file, 3, TestContext.Current.CancellationToken)).Outcome);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ProbeAsync_TimedOut_OrFailed_GivesNoFlags()
    {
        var logger = new ListLogger();
        using var slow = new DispositionProbe(() => _ffprobe, new FakeRunner((_, _) => new ProbeRun(-1, string.Empty, true, null)), logger, Local);
        using var failing = new DispositionProbe(() => _ffprobe, new FakeRunner((_, _) => new ProbeRun(1, string.Empty, false, "Invalid data found when processing input")), new ListLogger(), Local);

        var timedOut = await slow.ProbeAsync(_file, 3, TestContext.Current.CancellationToken);
        var failed = await failing.ProbeAsync(_file, 3, TestContext.Current.CancellationToken);

        Assert.Equal(ProbeOutcomes.TimedOut, timedOut.Outcome);
        Assert.Null(timedOut.Flags);
        Assert.Equal(ProbeOutcomes.Failed, failed.Outcome);
        Assert.Null(failed.Flags);
        var warning = Assert.Single(logger.At(Microsoft.Extensions.Logging.LogLevel.Warning));
        Assert.DoesNotContain(_file, warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProbeAsync_RunsAtMostTwoAtOnce()
    {
        var running = 0;
        var most = 0;
        var gate = new TaskCompletionSource();
        var runner = new FakeRunner(async (_, token) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref most, now);
            await gate.Task.WaitAsync(token);
            Interlocked.Decrement(ref running);
            return new ProbeRun(0, Output, false, null);
        });
        using var probe = Probe(runner);

        var probes = Enumerable.Range(0, 6).Select(_ => probe.ProbeAsync(_file, 3, TestContext.Current.CancellationToken)).ToList();
        await WaitUntil(() => Volatile.Read(ref running) == DispositionProbe.MaxConcurrent);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(DispositionProbe.MaxConcurrent, Volatile.Read(ref running));
        gate.SetResult();
        var results = await Task.WhenAll(probes);

        Assert.Equal(2, most);
        Assert.All(results, r => Assert.Equal(ProbeOutcomes.Ok, r.Outcome));
        Assert.Equal(6, runner.Calls.Count);
    }

    [Fact]
    public async Task ProbeAsync_Cancelled_WhileWaitingForASlot_Throws()
    {
        var gate = new TaskCompletionSource();
        using var probe = Probe(new FakeRunner(async (_, token) =>
        {
            await gate.Task.WaitAsync(token);
            return new ProbeRun(0, Output, false, null);
        }));
        using var cancel = new CancellationTokenSource();

        var busy = Enumerable.Range(0, 2).Select(_ => probe.ProbeAsync(_file, 3, CancellationToken.None)).ToList();
        var waiting = probe.ProbeAsync(_file, 3, cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        gate.SetResult();
        await Task.WhenAll(busy);
    }

    [Fact]
    public async Task ProbeRunner_RunsAProgram_WithItsArgumentsAsGiven()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses cmd.exe.");
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        var run = await new ProbeRunner().RunAsync(cmd, ["/d", "/c", "echo {\"streams\":[]}& exit 3"], TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(run.TimedOut);
        Assert.Equal(3, run.ExitCode);
        Assert.Contains("streams", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeRunner_KillsAProgramThatRunsTooLong()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses ping.exe.");
        var ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var started = System.Diagnostics.Stopwatch.StartNew();

        var run = await new ProbeRunner().RunAsync(ping, ["-n", "30", "127.0.0.1"], TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        Assert.True(run.TimedOut);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), started.Elapsed.ToString());
    }

    [Fact]
    public async Task ProbeRunner_AProgramThatDoesntStart_IsAFailedRun()
    {
        var run = await new ProbeRunner().RunAsync(_temp.Combine("missing.exe"), [], TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(-1, run.ExitCode);
        Assert.False(run.TimedOut);
    }

    public void Dispose() => _temp.Dispose();

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }

    // A local disk, whatever the test machine's temporary folder is on.
    private static DriveType Local(string pathOrRoot) => DriveType.Fixed;

    private DispositionProbe Probe(IProbeRunner runner) => new(() => _ffprobe, runner, new ListLogger(), Local);

    private sealed class FakeRunner : IProbeRunner
    {
        private readonly Func<string, CancellationToken, Task<ProbeRun>> _run;
        private readonly List<(string Program, IReadOnlyList<string> Arguments, TimeSpan Timeout)> _calls = [];

        public FakeRunner(Func<string, CancellationToken, ProbeRun> run)
            : this((p, t) => Task.FromResult(run(p, t)))
        {
        }

        public FakeRunner(Func<string, CancellationToken, Task<ProbeRun>> run) => _run = run;

        public IReadOnlyList<(string Program, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls.Add((program, arguments, timeout));
            }

            return _run(program, cancellationToken);
        }
    }
}
