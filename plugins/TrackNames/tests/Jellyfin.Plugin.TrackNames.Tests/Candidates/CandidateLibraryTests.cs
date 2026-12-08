using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.TrackNames.Candidates;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// Which items the scan reads: the library's own video files, movies, episodes, music videos and plain videos (a split
/// movie's further parts), without extras, shortcuts, virtual or channel items, or a library that is turned off.
/// </summary>
public sealed class CandidateLibraryTests
{
    /// <summary>A file Live TV is recording now.</summary>
    private const string Recording = "C:/recordings/News.ts";

    static CandidateLibraryTests()
    {
        // A video asks Live TV whether it is being recorded; nothing is, but the one file.
        var recordings = new Mock<IRecordingsManager>();
        recordings.Setup(r => r.GetActiveRecordingInfo(Recording)).Returns(new ActiveRecordingInfo { Path = Recording });
        Video.RecordingsManager = recordings.Object;
    }

    public static TheoryData<int> Read => new(Enumerable.Range(0, ReadCases.Length));

    public static TheoryData<int> NotRead => new(Enumerable.Range(0, NotReadCases.Length));

    private static BaseItem[] ReadCases =>
    [
        new Movie { Path = @"C:\media\Gladiator\Gladiator.mkv" },
        new Episode { Path = @"C:\tv\Show\S01E01.mkv" },
        new MusicVideo { Path = @"C:\mv\Song.mkv" },
        new Video { Path = @"C:\media\Gladiator\Gladiator cd2.mkv", OwnerId = Guid.NewGuid() },
        new Video { Path = @"C:\home\Birthday.mp4" },
        new Movie { Path = @"C:\media\Gladiator\Gladiator - Extended.mkv", OwnerId = Guid.NewGuid(), PrimaryVersionId = Guid.NewGuid() },
    ];

    private static BaseItem?[] NotReadCases =>
    [
        null,
        new Video { Path = @"C:\media\Gladiator\trailers\Trailer.mkv", ExtraType = ExtraType.Trailer },
        new Video { Path = @"C:\media\Gladiator\Gladiator-featurette.mkv", ExtraType = ExtraType.Featurette },
        new Movie { Path = @"C:\media\Gladiator\extras\Making of.mkv", ExtraType = ExtraType.BehindTheScenes },
        new Episode { Path = @"C:\tv\Show\S01E02.mkv", IsVirtualItem = true },
        new Movie { Path = @"C:\media\Stream\Stream.strm" },
        new Movie { Path = @"C:\media\Stream\Stream.STRM" },
        new Video { Path = @"C:\media\Link\Link.mkv", IsShortcut = true, ShortcutPath = "http://example.com/a.mkv" },
        new Movie { Path = @"C:\media\Channel.mkv", ChannelId = Guid.NewGuid() },
        new Video { Path = Recording },
        new Movie { Path = null },
        new Folder { Path = @"C:\media" },
    ];

    [Theory]
    [MemberData(nameof(Read))]
    public void IsLibraryVideo_TheLibrarysOwnVideoFiles(int number)
    {
        Assert.True(CandidateLibrary.IsLibraryVideo(ReadCases[number]));
    }

    [Theory]
    [MemberData(nameof(NotRead))]
    public void IsLibraryVideo_NotExtrasShortcutsOrOtherSources(int number)
    {
        Assert.False(CandidateLibrary.IsLibraryVideo(NotReadCases[number]));
    }

    [Fact]
    public void VideoIds_AsksForEveryVideoKind_WithOwnedItems()
    {
        var library = Library([], []);
        InternalItemsQuery? asked = null;
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Callback((InternalItemsQuery q) => asked = q).Returns([]);

        new CandidateLibrary(library.Object).VideoIds(TestContext.Current.CancellationToken);

        Assert.NotNull(asked);
        Assert.Equal([BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.MusicVideo, BaseItemKind.Video], asked.IncludeItemTypes);
        Assert.False(asked.IsVirtualItem);
        Assert.True(asked.Recursive);
    }

    [Fact]
    public void Videos_LeaveOutExtras_AndALibraryThatIsTurnedOff()
    {
        var windows = OperatingSystem.IsWindows();
        var movie = new Movie { Id = Guid.NewGuid(), Path = windows ? @"C:\media\Gladiator\Gladiator.mkv" : "/media/Gladiator/Gladiator.mkv" };
        var part = new Video { Id = Guid.NewGuid(), Path = windows ? @"C:\media\Gladiator\Gladiator cd2.mkv" : "/media/Gladiator/Gladiator cd2.mkv", OwnerId = movie.Id };
        var trailer = new Video { Id = Guid.NewGuid(), Path = windows ? @"C:\media\Gladiator\trailers\Trailer.mkv" : "/media/Gladiator/trailers/Trailer.mkv", ExtraType = ExtraType.Trailer };
        var off = new Movie { Id = Guid.NewGuid(), Path = windows ? @"C:\old\Alien\Alien.mkv" : "/old/Alien/Alien.mkv" };

        // On Windows the part's path, in another case and with the other slash, is still in the turned-off library's folder.
        var offPart = new Video { Id = Guid.NewGuid(), Path = windows ? "c:/OLD/Alien/Alien cd2.mkv" : "/old/Alien/Alien cd2.mkv", OwnerId = off.Id };
        var library = Library(
            [LibraryFolder("Movies", true, windows ? @"C:\media" : "/media"), LibraryFolder("Old", false, windows ? @"C:\old\" : "/old/")],
            [movie, part, trailer, off, offPart]);
        var candidates = new CandidateLibrary(library.Object);

        var ids = candidates.VideoIds(TestContext.Current.CancellationToken);
        var videos = candidates.Videos(ids);

        Assert.Equal([movie.Id, part.Id], videos.Select(v => v.Id));
    }

    [Fact]
    public void Videos_WithoutLibraryFolders_ReadEverything()
    {
        var movie = new Movie { Id = Guid.NewGuid(), Path = @"C:\media\Gladiator\Gladiator.mkv" };
        var library = Library(null, [movie]);
        var candidates = new CandidateLibrary(library.Object);

        var videos = candidates.Videos(candidates.VideoIds(TestContext.Current.CancellationToken));

        Assert.Equal([movie.Id], videos.Select(v => v.Id));
    }

    [Theory]
    [InlineData(@"C:\old\Alien\Alien.mkv", true)]
    [InlineData(@"c:/OLD/alien/alien.mkv", true)]
    [InlineData(@"C:\older\Alien.mkv", false)]
    [InlineData(@"C:\old\shared\Both.mkv", false)]
    [InlineData(@"C:\media\Gladiator.mkv", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void LibraryFolders_ATurnedOffLibrary_ByFolder_UnlessAnotherLibraryHasIt(string? path, bool turnedOff)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths.");
        var folders = new LibraryFolders([@"C:\media", @"C:\old\shared\", null], [@"C:\old", " "]);

        Assert.Equal(turnedOff, folders.IsTurnedOff(path));
        Assert.False(LibraryFolders.None.IsTurnedOff(path));
    }

    // Linux compares the case: /OLD isn't /old.
    [Theory]
    [InlineData("/old/Alien/Alien.mkv", true)]
    [InlineData("/OLD/alien/alien.mkv", false)]
    [InlineData("/older/Alien.mkv", false)]
    [InlineData("/old/shared/Both.mkv", false)]
    [InlineData("/media/Gladiator.mkv", false)]
    [InlineData("/old", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void LibraryFolders_OnLinux_ATurnedOffLibrary_ByFolder_InItsCase(string? path, bool turnedOff)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Linux paths.");
        var folders = new LibraryFolders(["/media", "/old/shared/", null], ["/old", " "]);

        Assert.Equal(turnedOff, folders.IsTurnedOff(path));
        Assert.False(LibraryFolders.None.IsTurnedOff(path));
    }

    private static VirtualFolderInfo LibraryFolder(string name, bool enabled, params string[] locations)
        => new() { Name = name, Locations = locations, LibraryOptions = new LibraryOptions { Enabled = enabled } };

    private static Mock<ILibraryManager> Library(List<VirtualFolderInfo>? folders, BaseItem[] items)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetVirtualFolders()).Returns(folders!);
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(items.Select(i => i.Id).ToList());
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => items.Where(i => q.ItemIds.Contains(i.Id)).ToList());
        return library;
    }
}
