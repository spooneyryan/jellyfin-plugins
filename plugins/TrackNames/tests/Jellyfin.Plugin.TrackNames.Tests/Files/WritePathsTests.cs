using System;
using System.IO;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// The pieces of the file check: the container by extension, agreeing with Jellyfin's; the path's form; the library
/// folder holding a file; links on the way down; and who plays an item.
/// </summary>
public sealed class WritePathsTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _temp = new();

    [Theory]
    [InlineData(@"C:\m\a.mkv", "mkv", "mkv")]
    [InlineData(@"C:\m\a.MKV", "matroska,webm", "mkv")]
    [InlineData(@"C:\m\a.mkv", null, "mkv")]
    [InlineData(@"C:\m\a.mkv", "mov,mp4,m4a", "other")]
    [InlineData(@"C:\m\a.mp4", "mov,mp4,m4a,3gp", "mp4")]
    [InlineData(@"C:\m\a.mp4", "mkv", "other")]
    [InlineData(@"C:\m\a.mp4", "ts", "other")]
    [InlineData(@"C:\m\a.mp4", "mpegts", "other")]
    [InlineData(@"C:\m\a.m4v", "ts", "other")]
    [InlineData(@"C:\m\a.mkv", "ts", "other")]
    [InlineData(@"C:\m\a.m4v", "mp4", "m4v")]
    [InlineData(@"C:\m\a.m4v", "m4v", "m4v")]
    [InlineData(@"C:\m\a.avi", "avi", "other")]
    [InlineData(@"C:\m\a.webm", "webm", "other")]
    [InlineData(null, null, "other")]
    public void Classify_GoesByTheExtension_WhenJellyfinsContainerAgrees(string? path, string? container, string expected)
    {
        Assert.Equal(expected, FileContainers.Classify(path, container));
    }

    [Theory]
    [InlineData(@"C:\m\a.mp4", "ts", "The file is named .mp4 but Jellyfin reads it as ts, not as MP4;")]
    [InlineData(@"C:\m\a.M4V", "mpegts", "The file is named .m4v but Jellyfin reads it as mpegts, not as MP4;")]
    [InlineData(@"C:\m\a.mkv", "mov,mp4,m4a", "The file is named .mkv but Jellyfin reads it as mov,mp4,m4a, not as Matroska;")]
    [InlineData(@"C:\m\a.avi", "avi", "Names can be written into MKV and MP4 files only;")]
    [InlineData(@"C:\m\a.mp4", null, "Names can be written into MKV and MP4 files only;")]
    [InlineData(@"C:\m\a.mp4", "mov,mp4,m4a", "Names can be written into MKV and MP4 files only;")]
    public void WhyNot_TellsAMisnamedFileApart(string path, string? container, string expected)
    {
        Assert.StartsWith(expected, FileContainers.WhyNot(path, container), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\media\a.mkv", null)]
    [InlineData("C:/media/a.mkv", null)]
    [InlineData(@"N:\media\a.mkv", FileRefusals.NetworkPath)]
    [InlineData(@"\\server\share\a.mkv", FileRefusals.NetworkPath)]
    [InlineData(@"\\?\C:\media\a.mkv", FileRefusals.DevicePath)]
    [InlineData(@"\\.\C:\media\a.mkv", FileRefusals.DevicePath)]
    [InlineData(@"\??\C:\media\a.mkv", FileRefusals.DevicePath)]
    [InlineData(@"C:media\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"media\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\a.mkv:stream", FileRefusals.NotFullPath)]
    [InlineData("http://host/a.mkv", FileRefusals.NotFullPath)]
    [InlineData("", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\..\other\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\.\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\Film.\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\Film \a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\a.mkv.", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\\a.mkv", FileRefusals.NotFullPath)]
    [InlineData(@"C:\media\Film (2000)\a b.mkv", null)]
    public void CheckForm_TellsTheFormWithoutTheDisk(string path, string? expected)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        Assert.Equal(expected, WritePaths.CheckForm(path, root => root == @"N:\" ? DriveType.Network : DriveType.Fixed));
    }

    [Theory]
    [InlineData("/srv/media/a.mkv", null)]
    [InlineData("/srv/media/Film (2000)/a b.mkv", null)]
    [InlineData("/srv/media/Film./a.mkv", null)]
    [InlineData("/mnt/nas/media/a.mkv", FileRefusals.NetworkPath)]
    [InlineData("/mnt/nasty/media/a.mkv", null)]
    [InlineData("/mnt/unknown/a.mkv", FileRefusals.NetworkPath)]
    [InlineData("//server/share/a.mkv", FileRefusals.NetworkPath)]
    [InlineData("/srv/media/../other/a.mkv", FileRefusals.NotFullPath)]
    [InlineData("/srv/media/./a.mkv", FileRefusals.NotFullPath)]
    [InlineData("/srv/media//a.mkv", FileRefusals.NotFullPath)]
    [InlineData("srv/media/a.mkv", FileRefusals.NotFullPath)]
    [InlineData("http://host/a.mkv", FileRefusals.NotFullPath)]
    public void CheckForm_OnLinux_ANetworkMount_ByTheMountHoldingThePath(string path, string? expected)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux paths.");
        Assert.Equal(expected, WritePaths.CheckForm(path, Mount));

        static DriveType Mount(string path)
            => path.StartsWith("/mnt/nas/", StringComparison.Ordinal) ? DriveType.Network
                : path.StartsWith("/mnt/unknown/", StringComparison.Ordinal) ? DriveType.Unknown
                : DriveType.Fixed;
    }

    [Fact]
    public void LocationOf_OnLinux_ComparesTheCase()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux paths.");
        string?[] locations = ["/media", "/media/movies/", null, " ", "/med", "/MEDIA/movies/4k"];

        Assert.Equal("/media/movies/", WritePaths.LocationOf("/media/movies/4k/a.mkv", locations));
        Assert.Equal("/MEDIA/movies/4k", WritePaths.LocationOf("/MEDIA/movies/4k/a.mkv", locations));
        Assert.Equal("/media", WritePaths.LocationOf("/media/Movies/a.mkv", locations));
        Assert.Null(WritePaths.LocationOf("/mediaX/a.mkv", locations));
        Assert.Null(WritePaths.LocationOf("/media", locations));
    }

    [Fact]
    public void LocationOf_IsTheDeepestLibraryFolderHoldingTheFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        string?[] locations = [@"C:\media", @"C:\media\movies\", null, " ", @"C:\med", "c:/MEDIA/movies/4k"];

        Assert.Equal(@"C:\media\movies\", WritePaths.LocationOf(@"C:\Media\Movies\A\a.mkv", locations));
        Assert.Equal("c:/MEDIA/movies/4k", WritePaths.LocationOf(@"C:\media\movies\4k\a.mkv", locations));
        Assert.Equal(@"C:\media", WritePaths.LocationOf(@"C:\media\a.mkv", locations));
        Assert.Null(WritePaths.LocationOf(@"C:\mediaX\a.mkv", locations));
        Assert.Null(WritePaths.LocationOf(@"C:\media", locations));
    }

    [Fact]
    public void FindLink_FindsAJunctionOnTheWay_AndNothingWhenThereIsNone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses cmd.exe for a junction.");
        var library = _temp.Combine("library");
        var real = _temp.Combine("elsewhere");
        Directory.CreateDirectory(Path.Combine(library, "plain"));
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(library, "plain", "a.mkv"), "x");
        File.WriteAllText(Path.Combine(real, "b.mkv"), "x");
        var junction = Path.Combine(library, "linked");
        Links.Junction(junction, real);

        Assert.Null(WritePaths.FindLink(library, Path.Combine(library, "plain", "a.mkv")));
        Assert.Equal(junction, WritePaths.FindLink(library, Path.Combine(library, "linked", "b.mkv")));
        Assert.Equal(junction, WritePaths.FindLink(library + "\\", Path.Combine(library, "linked", "b.mkv")));
        Assert.Null(WritePaths.FindLink(library, Path.Combine(library, "gone", "c.mkv")));
        Assert.Null(WritePaths.FindLink(Path.Combine(library, "plain"), Path.Combine(library, "linked", "b.mkv")));

        // The library folder itself a link: it is the first part looked at.
        Assert.Equal(junction, WritePaths.FindLink(junction, Path.Combine(junction, "b.mkv")));
        Directory.Delete(junction);
    }

    [Fact]
    public void PlaybackUse_CountsTheSessionsPlayingTheItem_AndThoseTranscodingIt()
    {
        var item = Guid.NewGuid();
        var other = Guid.NewGuid();
        var sessions = new[]
        {
            Session(item, null, PlayMethod.DirectPlay),
            Session(other, item.ToString("N"), PlayMethod.DirectStream),
            Session(item, other.ToString("N"), PlayMethod.Transcode),
            Session(item, null, PlayMethod.Transcode),
            Session(other, null, PlayMethod.Transcode),
            new SessionInfo(Mock.Of<ISessionManager>(), NullLogger.Instance),
        };

        Assert.Equal((3, 1, 0), PlaybackUse.Of(sessions, item, Now));
        Assert.Equal((0, 0, 0), PlaybackUse.Of(null, item, Now));
    }

    [Fact]
    public void PlaybackUse_ATranscodeWithoutAPlayingItem_CountsAsUnknown_WhileItsSessionWasActiveInTheLast2Minutes()
    {
        var item = Guid.NewGuid();
        var other = Session(Guid.NewGuid(), null, PlayMethod.Transcode);
        other.TranscodingInfo = new TranscodingInfo();
        other.LastActivityDate = Now;
        SessionInfo Started(TimeSpan idle) => new(Mock.Of<ISessionManager>(), NullLogger.Instance)
        {
            TranscodingInfo = new TranscodingInfo(),
            LastActivityDate = Now - idle,
        };

        Assert.Equal((0, 0, 1), PlaybackUse.Of([other, Started(TimeSpan.Zero)], item, Now));
        Assert.Equal((0, 0, 1), PlaybackUse.Of([Started(PlaybackUse.RecentActivity)], item, Now));
        Assert.Equal((0, 0, 0), PlaybackUse.Of([Started(PlaybackUse.RecentActivity + TimeSpan.FromSeconds(1))], item, Now));
        Assert.Equal((0, 0, 0), PlaybackUse.Of([other], item, Now));
    }

    public void Dispose() => _temp.Dispose();

    private static SessionInfo Session(Guid playing, string? source, PlayMethod method) => new(Mock.Of<ISessionManager>(), NullLogger.Instance)
    {
        NowPlayingItem = new BaseItemDto { Id = playing },
        PlayState = new PlayerStateInfo { MediaSourceId = source, PlayMethod = method },
    };
}
