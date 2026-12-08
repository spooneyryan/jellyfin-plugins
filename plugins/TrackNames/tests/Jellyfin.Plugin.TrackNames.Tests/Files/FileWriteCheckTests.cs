using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// What writing a name into an item's file could do now: the container, MKVToolNix for an MKV file, the size
/// and free space for an MP4, and each reason a write is ruled out, in the writers' order.
/// </summary>
public sealed class FileWriteCheckTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly PluginConfiguration _settings = new();
    private readonly FakeVersionRunner _runner = new();
    private readonly List<string> _locations = [];
    private readonly List<SessionInfo> _sessions = [];
    private readonly string _tools;
    private DriveType _drive = DriveType.Fixed;
    private long? _free = 1L << 40;
    private readonly ListLogger _logger = new();
    private bool _foldersFail;

    public FileWriteCheckTests()
    {
        _tools = FakeVersionRunner.Install(_temp.Combine("tools"));
        _settings.MkvToolNixFolder = _tools;
        _locations.Add(_temp.Combine("media"));
    }

    [Fact]
    public async Task AnMkvFile_InALibraryFolder_CanBeWritten_WithMkvToolNix()
    {
        var movie = Movie("a.mkv");

        var check = await CheckAsync(movie);

        Assert.Equal((FileContainers.Mkv, true), (check.Container, check.Available));
        Assert.Empty(check.Refusals);
        Assert.Equal((true, _tools, MkvToolNixInfo.FromSetting, "96.0"), (check.MkvToolNix!.Found, check.MkvToolNix.Folder, check.MkvToolNix.FoundIn, check.MkvToolNix.Version));
        Assert.Null(check.SizeBytes);
        Assert.Null(check.FreeBytes);
    }

    [Fact]
    public async Task WithoutMkvToolNix_AnMkvFile_IsRefused_AndSaysWhy()
    {
        _settings.MkvToolNixFolder = _temp.Combine("no-tools");

        var check = await CheckAsync(Movie("a.mkv"));

        Assert.False(check.Available);
        Assert.False(check.MkvToolNix!.Found);
        Assert.Equal([FileRefusals.NoMkvToolNix], Codes(check));
        Assert.Contains("folder set in Settings", check.Refusals[0].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.mp4", "mp4")]
    [InlineData("a.m4v", "m4v")]
    public async Task AnMp4File_HasItsSizeAndTheFreeSpace_AndNoMkvToolNix(string name, string container)
    {
        _settings.MkvToolNixFolder = _temp.Combine("no-tools");
        var movie = Movie(name, size: 5000);
        var needed = 5050 + (1L << 30);
        Assert.Equal(needed, FileWriteCheck.SpaceNeeded(5000));
        _free = needed;

        var check = await CheckAsync(movie);

        Assert.Equal((container, true, 5000L, needed), (check.Container, check.Available, check.SizeBytes, check.FreeBytes));
        Assert.Null(check.MkvToolNix);
        Assert.Empty(_runner.Runs);

        _free = needed - 1;
        var tight = await CheckAsync(movie);
        Assert.Equal([FileRefusals.NotEnoughSpace], Codes(tight));
        Assert.Contains("needs 1.0 GB free", tight.Refusals[0].Text, StringComparison.Ordinal);

        _free = null;
        var unknown = await CheckAsync(movie);
        Assert.Equal((true, 5000L, (long?)null), (unknown.Available, unknown.SizeBytes, unknown.FreeBytes));
    }

    [Fact]
    public async Task AMissingLibraryFolder_IsRefused_BeforeAnythingBelowItIsLookedAt()
    {
        var movie = Movie("a.mp4");
        _locations[0] = _temp.Combine("unmounted");
        movie.Path = Path.Combine(_locations[0], "a.mp4");

        var check = await CheckAsync(movie);

        Assert.Equal([FileRefusals.LibraryFolderMissing], Codes(check));
        Assert.Contains("isn't there", check.Refusals[0].Text, StringComparison.Ordinal);
        Assert.Null(check.SizeBytes);
    }

    [Fact]
    public async Task AFileOutsideTheLibraries_OrGone_OrAFolder_IsRefused()
    {
        var outside = Movie("a.mkv");
        _locations[0] = _temp.Combine("other");
        Directory.CreateDirectory(_locations[0]);
        Assert.Equal([FileRefusals.NotInLibraryFolder], Codes(await CheckAsync(outside)));

        _locations[0] = _temp.Combine("media");
        var gone = Movie("gone.mkv");
        File.Delete(gone.Path);
        Assert.Equal([FileRefusals.FileMissing], Codes(await CheckAsync(gone)));

        var folder = Movie("folder.mkv");
        File.Delete(folder.Path);
        Directory.CreateDirectory(folder.Path);
        Assert.Equal([FileRefusals.DiscFolder], Codes(await CheckAsync(folder)));
    }

    [Fact]
    public async Task AReadOnlyFile_IsRefused()
    {
        var movie = Movie("a.mp4");
        File.SetAttributes(movie.Path, FileAttributes.ReadOnly);
        try
        {
            var check = await CheckAsync(movie);
            Assert.Equal([FileRefusals.ReadOnly], Codes(check));
            Assert.Equal(movie.Size, check.SizeBytes);
        }
        finally
        {
            File.SetAttributes(movie.Path, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task ANetworkOrDevicePath_IsRefused_WithoutTheDisk()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        var movie = Movie("a.mp4");
        _drive = DriveType.Network;
        Assert.Equal([FileRefusals.NetworkPath], Codes(await CheckAsync(movie)));

        _drive = DriveType.Fixed;
        movie.Path = @"\\?\" + movie.Path;
        Assert.Equal([FileRefusals.DevicePath], Codes(await CheckAsync(movie)));

        movie.Path = @"\\server\share\a.mp4";
        Assert.Equal([FileRefusals.NetworkPath], Codes(await CheckAsync(movie)));
    }

    // On Linux a file in a network mount (NFS, SMB) is refused as a share is, before its folder or the file is looked at;
    // so is one whose mount can't be told (the list of mounts unreadable).
    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Unknown)]
    public async Task OnLinux_AFileInANetworkMount_IsRefused_WithoutTheDisk(DriveType type)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux's mounts.");
        var movie = Movie("a.mp4");
        _drive = type;
        var check = await CheckAsync(movie);
        Assert.Equal([FileRefusals.NetworkPath], Codes(check));
        Assert.Contains("network share or mount", check.Refusals[0].Text, StringComparison.Ordinal);
        Assert.Null(check.SizeBytes);

        _drive = DriveType.Fixed;
        movie.Path = "//server/share/a.mp4";
        Assert.Equal([FileRefusals.NetworkPath], Codes(await CheckAsync(movie)));
    }

    [Fact]
    public async Task PlayingAndTranscoding_AreRefused_WithTheOtherReasons()
    {
        var movie = Movie("a.mkv");
        _settings.MkvToolNixFolder = _temp.Combine("no-tools");
        _sessions.Add(Session(movie.Id, PlayMethod.DirectPlay));
        _sessions.Add(Session(movie.Id, PlayMethod.Transcode));
        _sessions.Add(Session(Guid.NewGuid(), PlayMethod.Transcode));

        var check = await CheckAsync(movie);

        Assert.Equal([FileRefusals.Playing, FileRefusals.Transcoding, FileRefusals.NoMkvToolNix], Codes(check));
        Assert.Contains("playing in 2 sessions", check.Refusals[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATranscodeWithoutAPlayingItem_IsRefused_ItCantBeToldToBeAnotherFile()
    {
        var movie = Movie("a.mp4");
        var session = new SessionInfo(Mock.Of<ISessionManager>(), NullLogger.Instance) { TranscodingInfo = new TranscodingInfo(), LastActivityDate = DateTime.UtcNow };
        _sessions.Add(session);

        var check = await CheckAsync(movie);

        Assert.Equal([FileRefusals.Transcoding], Codes(check));
        Assert.Contains("can't tell which file", check.Refusals[0].Text, StringComparison.Ordinal);

        // Jellyfin keeps the transcoding info after the transcode ends: a session idle for over 2 minutes doesn't count.
        session.LastActivityDate = DateTime.UtcNow - PlaybackUse.RecentActivity - TimeSpan.FromSeconds(5);
        Assert.True((await CheckAsync(movie)).Available);
    }

    [Fact]
    public async Task AFileAnotherProgramHasOpen_IsInUse_AndFreeOnceItIsClosed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows' sharing modes (Linux's locks are advisory).");
        var movie = Movie("a.mkv");

        // As ffmpeg opens a file it reads: reading, sharing reads.
        using (var reader = new FileStream(movie.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var busy = await CheckAsync(movie);
            Assert.Equal([FileRefusals.InUse], Codes(busy));
            Assert.Contains("Another program has the file open", busy.Refusals[0].Text, StringComparison.Ordinal);
        }

        Assert.True((await CheckAsync(movie)).Available);
    }

    [Fact]
    public async Task AFileWithAnotherHardLink_IsRefused_AndOnceTheLinkIsGone_ItIsnt()
    {
        var movie = Movie("a.mp4");
        var seeding = _temp.Combine("seeding", "a.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(seeding)!);
        Links.Hard(seeding, movie.Path);

        var check = await CheckAsync(movie);

        Assert.Equal([FileRefusals.HardLinked], Codes(check));
        Assert.Contains("2 hard links", check.Refusals[0].Text, StringComparison.Ordinal);
        Assert.Contains("seeding copy", check.Refusals[0].Text, StringComparison.Ordinal);

        File.Delete(seeding);
        Assert.True((await CheckAsync(movie)).Available);
    }

    [Fact]
    public async Task ALibraryFolderThatIsItselfALink_IsRefused()
    {
        var real = _temp.Combine("real");
        Directory.CreateDirectory(real);
        await File.WriteAllBytesAsync(Path.Combine(real, "a.mp4"), new byte[100], TestContext.Current.CancellationToken);
        var linked = _temp.Combine("linked");
        Links.Junction(linked, real);
        _locations[0] = linked;
        var movie = Movie("a.mp4");
        movie.Path = Path.Combine(linked, "a.mp4");

        var check = await CheckAsync(movie);

        Assert.Equal([FileRefusals.Link], Codes(check));
        Assert.Contains(linked, check.Refusals[0].Text, StringComparison.Ordinal);
        Directory.Delete(linked);
    }

    [Fact]
    public async Task MkvToolNixsVersionStillComing_IsChecking_NotMissing()
    {
        _runner.Hold = new TaskCompletionSource<ProbeRun>(TaskCreationOptions.RunContinuationsAsynchronously);

        var check = await CheckAsync(Movie("a.mkv"), TimeSpan.FromMilliseconds(50));

        Assert.Equal([FileRefusals.Checking], Codes(check));
        Assert.True(check.MkvToolNix!.Checking);
        _runner.Hold.SetResult(new ProbeRun(0, FakeVersionRunner.Answer, false, null));
    }

    [Fact]
    public async Task AFailingCheck_GivesCheckFailed_NotAnError_AndIsLoggedOnce()
    {
        var movie = Movie("a.mkv");
        _foldersFail = true;

        var check = NewCheck();
        var first = await check.CheckSafelyAsync(movie, TestContext.Current.CancellationToken);
        var second = await check.CheckSafelyAsync(movie, TestContext.Current.CancellationToken);

        Assert.Equal((FileContainers.Mkv, false), (first.Container, first.Available));
        Assert.Equal([FileRefusals.CheckFailed], Codes(first));
        Assert.Equal([FileRefusals.CheckFailed], Codes(second));
        Assert.Single(_logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckAsync(movie));
    }

    [Fact]
    public async Task AShortcut_ADisc_OrAnotherContainer_IsRefusedAlone()
    {
        var strm = Movie("a.strm");
        Assert.Equal([FileRefusals.Shortcut], Codes(await CheckAsync(strm)));

        var disc = Movie("a.mkv");
        disc.VideoType = VideoType.BluRay;
        Assert.Equal([FileRefusals.DiscFolder], Codes(await CheckAsync(disc)));

        var avi = Movie("a.avi");
        _sessions.Add(Session(avi.Id, PlayMethod.DirectPlay));
        var check = await CheckAsync(avi);
        Assert.Equal((FileContainers.Other, false), (check.Container, check.Available));
        Assert.Equal([FileRefusals.UnsupportedContainer], Codes(check));
        Assert.Null(check.MkvToolNix);
        Assert.Empty(_runner.Runs);
    }

    public void Dispose() => _temp.Dispose();

    private static string[] Codes(TrackNamesFileWriteDto check) => check.Refusals.Select(r => r.Code).ToArray();

    private static SessionInfo Session(Guid playing, PlayMethod method) => new(Mock.Of<ISessionManager>(), NullLogger.Instance)
    {
        NowPlayingItem = new BaseItemDto { Id = playing },
        PlayState = new PlayerStateInfo { PlayMethod = method },
    };

    private Movie Movie(string name, long size = 100)
    {
        var path = _temp.Combine("media", "Film", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return new Movie { Id = Guid.NewGuid(), Name = "Film", Path = path, Size = size, Container = Path.GetExtension(name).TrimStart('.') };
    }

    private Task<TrackNamesFileWriteDto> CheckAsync(Movie movie, TimeSpan? versionWait = null)
        => NewCheck(versionWait).CheckAsync(movie, TestContext.Current.CancellationToken);

    private FileWriteCheck NewCheck(TimeSpan? versionWait = null)
    {
        var configuration = new Mock<IPluginConfigurationProvider>();
        configuration.Setup(c => c.GetConfiguration()).Returns(_settings);
        var locator = new MkvToolNixLocator(configuration.Object, _runner, new ListLogger(), [_temp.Combine("no-default")], versionWait);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetVirtualFolders()).Returns(() => _foldersFail
            ? throw new InvalidOperationException("The library is being changed.")
            : [new VirtualFolderInfo { Locations = [.. _locations] }]);
        var sessions = new Mock<ISessionManager>();
        sessions.SetupGet(s => s.Sessions).Returns(() => _sessions);
        return new FileWriteCheck(locator, () => library.Object, () => sessions.Object, _logger, _ => _drive, _ => _free);
    }
}
