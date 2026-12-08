using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mkv;

/// <summary>
/// MKVToolNix outside Windows: no <c>--ui-language</c> (it wants a locale installed by its full name there), the C
/// locale in UTF-8 instead; and <c>mkvmerge -J</c>'s JSON read after a line some systems print before it.
/// </summary>
public sealed class MkvToolsPlatformTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutsideWindows_MkvToolNixRunsInTheCLocale_WithoutUiLanguage()
    {
        var runner = new RecordingRunner();
        var linux = new MkvTools(runner, () => "ffprobe", windows: false);
        var windows = new MkvTools(runner, () => "ffprobe", windows: true);

        await linux.IdentifyAsync("tools", "/media/a.mkv", Ct);
        await linux.EditAsync("tools", "/media/a.mkv", [new MkvEdit("4004", "Name", FlagChange.Keep)]);
        await windows.IdentifyAsync("tools", "C:\\media\\a.mkv", Ct);

        Assert.Equal(["-J", "/media/a.mkv"], runner.Runs[0].Arguments);
        Assert.Equal("C.UTF-8", runner.Runs[0].Environment!["LC_ALL"]);
        Assert.Equal("C.UTF-8", runner.Runs[0].Environment!["LANG"]);
        Assert.Equal(["/media/a.mkv", "--gui-mode", "--flush-on-close", "--edit", "track:=4004", "--set", "name=Name"], runner.Runs[1].Arguments);
        Assert.NotNull(runner.Runs[1].Environment);
        Assert.Equal(["--ui-language", "en", "-J", "C:\\media\\a.mkv"], runner.Runs[2].Arguments);
        Assert.Null(runner.Runs[2].Environment);
    }

    [Fact]
    public void MkvmergesJson_IsRead_AfterALineBeforeIt()
    {
        const string Json = "{\"container\":{\"recognized\":true,\"supported\":true,\"type\":\"Matroska\"},\"errors\":[],\"tracks\":[{\"id\":0,\"type\":\"audio\",\"codec\":\"AC-3\",\"properties\":{\"uid\":4004,\"track_name\":\"Main\"}}]}";

        var list = MkvTrackList.Parse("Warning: The locale could not be set properly.\n" + Json);

        Assert.True(list!.ReadsCleanly);
        Assert.Equal("Main", list.AudioTracks.Single().Name);
        Assert.Null(MkvTrackList.Parse("no json here"));
    }

    private sealed class RecordingRunner : IProbeRunner
    {
        public List<(IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment)> Runs { get; } = [];

        public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
            => RunAsync(program, arguments, null, timeout, cancellationToken);

        public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Runs.Add((arguments, environment));
            return Task.FromResult(new ProbeRun(0, string.Empty, false, null));
        }
    }
}
