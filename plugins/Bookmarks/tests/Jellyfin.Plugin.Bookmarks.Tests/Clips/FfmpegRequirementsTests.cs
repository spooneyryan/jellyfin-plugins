using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Bookmarks.Clips;
using MediaBrowser.Controller.MediaEncoding;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Clips;

/// <summary>
/// What the clips need from Jellyfin's ffmpeg: Accurate clips and exports encode with libx264 and aac, and an export needs
/// ffmpeg 7; a distribution's smaller or older ffmpeg gets a plain sentence. An encoder list Jellyfin couldn't read, and an
/// unknown version, refuse nothing.
/// </summary>
public sealed class FfmpegRequirementsTests
{
    [Fact]
    public void JellyfinsOwnFfmpeg_CanDoEverything()
    {
        var encoder = Encoder(new Version(7, 1, 1), "libx264", "aac", "libx265");

        Assert.Null(FfmpegRequirements.AccurateClipProblem(encoder));
        Assert.Null(FfmpegRequirements.ExportProblem(encoder));
        var described = FfmpegRequirements.Describe(encoder);
        Assert.Equal((true, "7.1.1"), ((bool)described["Configured"]!, (string?)described["Version"]));
        Assert.Empty((List<string>)described["Problems"]!);
    }

    [Fact]
    public void AnFfmpegWithoutLibx264_CantMakeAccurateClipsOrExports_AndSaysSo()
    {
        var encoder = Encoder(new Version(7, 0), "aac", "mpeg4");

        Assert.Equal("This server's ffmpeg can't make Accurate clips (it has no libx264 encoder). Make a Fast clip instead, or ask your server admin to use Jellyfin's own ffmpeg.", FfmpegRequirements.AccurateClipProblem(encoder));
        Assert.Equal("This server's ffmpeg can't make playlist exports (it has no libx264 encoder). Ask your server admin to use Jellyfin's own ffmpeg.", FfmpegRequirements.ExportProblem(encoder));
        var described = FfmpegRequirements.Describe(encoder);
        Assert.Equal(2, ((List<string>)described["Problems"]!).Count);
        Assert.False(((Dictionary<string, bool>)described["Encoders"]!)["libx264"]);
    }

    [Theory]
    [InlineData(5, 1)] // Debian 12
    [InlineData(6, 1)] // Ubuntu 24.04
    public void AnFfmpegOlderThan7_CantMakeExports_ButMakesClips(int major, int minor)
    {
        var encoder = Encoder(new Version(major, minor), "libx264", "aac");

        Assert.Equal($"Playlist exports need ffmpeg 7.0 or later, and this server has ffmpeg {major}.{minor}. Ask your server admin to use Jellyfin's own ffmpeg.", FfmpegRequirements.ExportProblem(encoder));
        Assert.Null(FfmpegRequirements.AccurateClipProblem(encoder));
    }

    [Fact]
    public void AnFfmpeg7OrLater_MakesExports()
    {
        Assert.Null(FfmpegRequirements.ExportProblem(Encoder(new Version(7, 0), "libx264", "aac")));
        Assert.Null(FfmpegRequirements.ExportProblem(Encoder(new Version(8, 0, 1), "libx264", "aac")));
    }

    [Fact]
    public void TheVersionJellyfinReportsForAVersionLineItCouldntRead_IsUnknown_AndRefusesNothing()
    {
        // EncoderValidator.MinVersion, Jellyfin's answer for a git or nightly build's version line: 4.4 on Jellyfin 10.11
        // and on Jellyfin 12 (this test runs on both lines).
        var fallback = new Version(4, 4);
        Assert.Equal(fallback, FfmpegRequirements.JellyfinFallbackVersion);
        var encoder = Encoder(fallback, "libx264", "aac");

        Assert.Null(FfmpegRequirements.ExportProblem(encoder));
        Assert.Null(FfmpegRequirements.AccurateClipProblem(encoder));
        var described = FfmpegRequirements.Describe(encoder);
        Assert.Null(described["Version"]);
        Assert.Empty((List<string>)described["Problems"]!);

        // A parsed 4.4 release with its patch number is a known version, and too old.
        Assert.NotNull(FfmpegRequirements.ExportProblem(Encoder(new Version(4, 4, 2), "libx264", "aac")));
    }

    [Fact]
    public void AnExportRunThatShowsAnFfmpegOlderThan7_GetsThePlainSentence()
    {
        Assert.Equal(
            FfmpegRequirements.ExportNeedsNewerFfmpegMessage,
            FfmpegRequirements.ExportRunProblem("ffmpeg failed with exit code 8: Unrecognized option '/filter_complex'.\nError splitting the argument list: Option not found"));
        Assert.Null(FfmpegRequirements.ExportRunProblem("ffmpeg failed with exit code 1: Invalid data found when processing input"));
        Assert.Null(FfmpegRequirements.ExportRunProblem(null));
    }

    [Fact]
    public void AnEncoderListOrVersionJellyfinCouldntRead_RefusesNothing()
    {
        var encoder = Encoder(null);

        Assert.Null(FfmpegRequirements.AccurateClipProblem(encoder));
        Assert.Null(FfmpegRequirements.ExportProblem(encoder));
        Assert.Null(FfmpegRequirements.Describe(encoder)["Encoders"]);
    }

    [Fact]
    public void NoFfmpegAtAll_IsTheOneProblem()
    {
        var encoder = Encoder(null);
        Mock.Get(encoder).SetupGet(e => e.EncoderPath).Returns(string.Empty);

        var described = FfmpegRequirements.Describe(encoder);

        Assert.False((bool)described["Configured"]!);
        Assert.Equal("ffmpeg isn't configured on this server, so no clip can be made.", Assert.Single((List<string>)described["Problems"]!));
    }

    internal static IMediaEncoder Encoder(Version? version, params string[] encoders)
    {
        var encoder = new Mock<IMediaEncoder>();
        encoder.SetupGet(e => e.EncoderPath).Returns("/usr/lib/jellyfin-ffmpeg/ffmpeg");
        encoder.SetupGet(e => e.EncoderVersion).Returns(version!);
        encoder.Setup(e => e.SupportsEncoder(It.IsAny<string>())).Returns<string>(name => encoders.Contains(name, StringComparer.OrdinalIgnoreCase));
        return encoder.Object;
    }
}
