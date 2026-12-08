using System;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using Jellyfin.Plugin.TrackNames.Tests.Jobs;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files.Mp4;

/// <summary>
/// The copy's ffmpeg arguments: everything mapped but the data tracks, copied as it is with the global and chapter
/// metadata, the changed track's title (and commentary disposition when asked), every other named stream's title set
/// again, the index first only when the original has it first, the original's brand, and never over a file.
/// </summary>
public sealed class Mp4EditTests
{
    private static Mp4Probe Gladiator(Action<JsonObject>? change = null)
    {
        var model = SyntheticMp4.Gladiator();
        change?.Invoke(model);
        return Mp4Probe.Parse(model.ToJsonString())!;
    }

    [Fact]
    public void TheArguments_CopyEverything_WithTheNewName_AndSetTheOtherNamesAgain()
    {
        var arguments = Mp4Edit.Arguments(@"C:\m\a.mp4", @"C:\m\a.tntmp.mp4", Gladiator(), [new Mp4Edit(2, "Commentary", FlagChange.Keep)], fastStart: false);

        Assert.Equal(
            [
                "-hide_banner", "-nostdin", "-v", "error", "-i", @"C:\m\a.mp4",
                "-map", "0", "-map", "-0:d", "-c", "copy", "-map_metadata", "0", "-map_chapters", "0",
                "-metadata:s:a:1", "title=Commentary",
                "-metadata:s:a:2", "title=ENG - DOLBY",
                "-metadata:s:s:0", "title=English",
                "-brand", "isom",
                "-strict", "unofficial", "-f", "mp4", "-n", @"C:\m\a.tntmp.mp4"
            ],
            arguments);
    }

    [Theory]
    [InlineData("Set", "+comment")]
    [InlineData("Clear", "-comment")]
    [InlineData("Remove", "-comment")]
    [InlineData("Keep", null)]
    public void TheCommentaryDisposition_IsSetOrCleared_OnlyWhenAsked(string change, string? disposition)
    {
        var flag = Enum.Parse<FlagChange>(change);
        var arguments = Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(1, "Director", flag)], fastStart: false).ToList();

        var at = arguments.IndexOf("-disposition:a:0");
        Assert.Equal(disposition, at < 0 ? null : arguments[at + 1]);
        Assert.DoesNotContain(arguments, a => a.StartsWith("-disposition:", StringComparison.Ordinal) && a != "-disposition:a:0");
        Assert.Equal("title=Director", arguments[arguments.IndexOf("-metadata:s:a:0") + 1]);
    }

    [Fact]
    public void AClearedName_IsAnEmptyTitle_WhichRemovesIt()
    {
        var arguments = Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(3, null, FlagChange.Keep)], fastStart: false).ToList();

        Assert.Equal("title=", arguments[arguments.IndexOf("-metadata:s:a:2") + 1]);
    }

    [Fact]
    public void TheIndexComesFirst_OnlyWhenAsked()
    {
        Assert.DoesNotContain("-movflags", Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(1, "A", FlagChange.Keep)], fastStart: false));
        var first = Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(1, "A", FlagChange.Keep)], fastStart: true).ToList();
        Assert.Equal("+faststart", first[first.IndexOf("-movflags") + 1]);
    }

    [Fact]
    public void ACover_IsAVideoStream_WhoseOrdinalCounts_AndANameOnlyInTheNameTag_IsSetAgainAsTheTitle()
    {
        var probe = Gladiator(m =>
        {
            var streams = m["streams"]!.AsArray();
            streams.Add(SyntheticMp4.Stream(6, "video", "mjpeg", "jpeg", new JsonObject { ["title"] = "Cover" }, 1, picture: true));
            streams[2]!["tags"]!.AsObject().Remove("title");
            streams[2]!["tags"]!["name"] = "Stereo";
            m["format"]!["tags"]!["major_brand"] = "M4V ";
        });

        var arguments = Mp4Edit.Arguments("in.m4v", "out.m4v", probe, [new Mp4Edit(1, "A", FlagChange.Keep)], fastStart: false).ToList();

        Assert.Equal("title=Cover", arguments[arguments.IndexOf("-metadata:s:v:1") + 1]);
        Assert.Equal("title=Stereo", arguments[arguments.IndexOf("-metadata:s:a:1") + 1]);
        Assert.Equal("M4V ", arguments[arguments.IndexOf("-brand") + 1]);
    }

    [Fact]
    public void ChangesThatNameNoTrack_OrOneTwice_AreRefused()
    {
        Assert.Throws<ArgumentException>(() => Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [], false));
        Assert.Throws<ArgumentException>(() => Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(4, "A", FlagChange.Keep)], false));
        Assert.Throws<ArgumentException>(() => Mp4Edit.Arguments("in.mp4", "out.mp4", Gladiator(), [new Mp4Edit(1, "A", FlagChange.Keep), new Mp4Edit(1, "B", FlagChange.Keep)], false));
    }

    [Theory]
    [InlineData(false, "Set", true)]
    [InlineData(true, "Clear", false)]
    [InlineData(true, "Remove", false)]
    [InlineData(true, "Keep", true)]
    [InlineData(false, "Keep", false)]
    public void TheFlagAfter_IsTheOneAsked(bool before, string change, bool after)
        => Assert.Equal(after, Mp4Edit.After(before, Enum.Parse<FlagChange>(change)));
}
