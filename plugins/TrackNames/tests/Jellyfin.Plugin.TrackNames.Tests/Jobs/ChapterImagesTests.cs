using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Jobs;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tests.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The chapter images following the item's new <c>DateModified</c>: Jellyfin 12.4 names them
/// <c>{DateModified ticks}_{chapter start ticks}.jpg</c> in the item's chapter folder, and keeps on its next refresh only
/// the ones named for the item's time.
/// </summary>
public sealed class ChapterImagesTests : IDisposable
{
    private static readonly DateTime Before = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime After = new(2026, 12, 8, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Extracted = new(2026, 10, 2, 3, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly Mock<IChapterManager> _manager = new();
    private readonly Mock<IPathManager> _paths = new();
    private readonly ListLogger _logger = new();
    private readonly List<IReadOnlyList<ChapterInfo>> _saved = [];
    private List<ChapterInfo> _chapters = [];

    public ChapterImagesTests()
    {
        Folder = _temp.Combine("metadata", "chapters");
        Directory.CreateDirectory(Folder);
        _paths.Setup(p => p.GetChapterImageFolderPath(It.IsAny<BaseItem>())).Returns(Folder);
        _paths.Setup(p => p.GetChapterImagePath(It.IsAny<BaseItem>(), It.IsAny<long>()))
            .Returns((BaseItem item, long ticks) => Named(item.DateModified, ticks));
        _manager.Setup(m => m.GetChapters(It.IsAny<Guid>())).Returns(() => _chapters.Select(Copy).ToList());
        _manager.Setup(m => m.SaveChapters(It.IsAny<BaseItem>(), It.IsAny<IReadOnlyList<ChapterInfo>>()))
            .Callback((BaseItem _, IReadOnlyList<ChapterInfo> chapters) =>
            {
                _saved.Add(chapters);
                _chapters = chapters.Select(Copy).ToList();
            });
    }

    private string Folder { get; }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void TheImagesTakeTheNamesForTheNewTimeAndKeepTheirPictureTimeAndTag()
    {
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "first")), Chapter(600_000_000, Image(Before, 600_000_000, "second")), new ChapterInfo { StartPositionTicks = 1_200_000_000 }];
        movie.DateModified = After;

        Assert.Equal(2, Images().Follow(movie));

        Assert.Single(_saved);
        Assert.Equal([Named(After, 0), Named(After, 600_000_000), null], _chapters.Select(c => c.ImagePath));
        Assert.All(_chapters.Take(2), c => Assert.Equal(Extracted, c.ImageDateModified));
        Assert.Equal("first", File.ReadAllText(Named(After, 0)));
        Assert.Equal("second", File.ReadAllText(Named(After, 600_000_000)));
        Assert.Equal(Extracted, File.GetLastWriteTimeUtc(Named(After, 0)));
        Assert.Equal([Named(After, 0), Named(After, 600_000_000)], Directory.GetFiles(Folder).Order(StringComparer.Ordinal));
        Assert.Empty(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public void ImagesAlreadyNamedForTheTimeMissingOrElsewhereAreLeftAndNothingIsSaved()
    {
        var movie = Movie(After);
        var elsewhere = _temp.CreateFile(Path.Combine("other", Before.Ticks.ToString(CultureInfo.InvariantCulture) + "_0.jpg"));
        _chapters =
        [
            Chapter(0, elsewhere),
            Chapter(600_000_000, Image(After, 600_000_000, "kept")),
            Chapter(1_200_000_000, Named(Before, 1_200_000_000)),
        ];

        Assert.Equal(0, Images().Follow(movie));

        Assert.Empty(_saved);
        Assert.True(File.Exists(elsewhere));
        Assert.Equal("kept", File.ReadAllText(Named(After, 600_000_000)));
    }

    [Fact]
    public void AnImageAlreadyThereUnderTheNewNameIsUsedAndTheOldOneGoes()
    {
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "old"))];
        Image(After, 0, "made again");
        movie.DateModified = After;

        Assert.Equal(1, Images().Follow(movie));

        Assert.Equal(Named(After, 0), _chapters[0].ImagePath);
        Assert.Equal("made again", File.ReadAllText(Named(After, 0)));
        Assert.False(File.Exists(Named(Before, 0)));
    }

    [Fact]
    public void AnImageThatCantBeCopiedKeepsItsNameAndTheOthersMove()
    {
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "first")), Chapter(600_000_000, Image(Before, 600_000_000, "second"))];
        movie.DateModified = After;
        Directory.CreateDirectory(Named(After, 0));

        Assert.Equal(1, Images().Follow(movie));

        Assert.Equal([Named(Before, 0), Named(After, 600_000_000)], _chapters.Select(c => c.ImagePath));
        Assert.Equal("first", File.ReadAllText(Named(Before, 0)));
        Assert.True(Directory.Exists(Named(After, 0)));
        Assert.False(File.Exists(Named(Before, 600_000_000)));
        Assert.Single(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public void NoChapterServiceOrAFailingOneChangesNothingAndNeverThrows()
    {
        var movie = Movie(After);
        _chapters = [Chapter(0, Image(Before, 0, "first"))];
        Assert.Equal(0, new ChapterImages(() => null, () => _paths.Object, _logger).Follow(movie));
        Assert.Equal(0, new ChapterImages(() => _manager.Object, () => null, _logger).Follow(movie));

        _manager.Setup(m => m.GetChapters(It.IsAny<Guid>())).Throws(new InvalidOperationException("The database is gone."));
        Assert.Equal(0, Images().Follow(movie));

        Assert.True(File.Exists(Named(Before, 0)));
        Assert.Single(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public void ChaptersThatCantBeSavedKeepTheirOldImagesAndNoImageIsLost()
    {
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "first")), Chapter(600_000_000, Image(Before, 600_000_000, "second"))];
        _manager.Setup(m => m.SaveChapters(It.IsAny<BaseItem>(), It.IsAny<IReadOnlyList<ChapterInfo>>()))
            .Throws(new InvalidOperationException("The database is locked."));
        movie.DateModified = After;

        Assert.Equal(0, Images().Follow(movie));

        // The stored chapters still point at the old files, and those are all still there.
        Assert.Equal([Named(Before, 0), Named(Before, 600_000_000)], _chapters.Select(c => c.ImagePath));
        Assert.Equal("first", File.ReadAllText(Named(Before, 0)));
        Assert.Equal("second", File.ReadAllText(Named(Before, 600_000_000)));
        Assert.Single(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public void ChapterNamesStartsAndPictureTimesAreSavedAsTheyWere()
    {
        var movie = Movie(Before);
        _chapters =
        [
            new ChapterInfo { StartPositionTicks = 0, Name = "Opening", ImagePath = Image(Before, 0, "first"), ImageDateModified = Extracted },
            new ChapterInfo { StartPositionTicks = 600_000_000, Name = "The arena", ImagePath = Image(Before, 600_000_000, "second"), ImageDateModified = Extracted.AddMinutes(5) },
            new ChapterInfo { StartPositionTicks = 1_200_000_000, Name = "Elysium" },
        ];
        movie.DateModified = After;

        Assert.Equal(2, Images().Follow(movie));

        var saved = Assert.Single(_saved);
        Assert.Equal(["Opening", "The arena", "Elysium"], saved.Select(c => c.Name));
        Assert.Equal([0L, 600_000_000L, 1_200_000_000L], saved.Select(c => c.StartPositionTicks));
        Assert.Equal([Extracted, Extracted.AddMinutes(5), default], saved.Select(c => c.ImageDateModified));
        Assert.Equal([Named(After, 0), Named(After, 600_000_000), null], saved.Select(c => c.ImagePath));
    }

    [Fact]
    public void ANewNameOutsideTheItemsChapterFolderIsRefused()
    {
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "first"))];
        var elsewhere = _temp.Combine("elsewhere");
        _paths.Setup(p => p.GetChapterImagePath(It.IsAny<BaseItem>(), It.IsAny<long>()))
            .Returns((BaseItem item, long ticks) => Path.Combine(elsewhere, item.DateModified.Ticks.ToString(CultureInfo.InvariantCulture) + "_" + ticks.ToString(CultureInfo.InvariantCulture) + ".jpg"));
        movie.DateModified = After;

        Assert.Equal(0, Images().Follow(movie));

        Assert.Empty(_saved);
        Assert.Equal(Named(Before, 0), _chapters[0].ImagePath);
        Assert.True(File.Exists(Named(Before, 0)));
        Assert.False(Directory.Exists(elsewhere));
    }

    [Fact]
    public void TwoWritesBackToBackMoveTheNamesOnFromTheFirstWithNothingLeftOver()
    {
        var later = After.AddMinutes(3);
        var movie = Movie(Before);
        _chapters = [Chapter(0, Image(Before, 0, "first")), Chapter(600_000_000, Image(Before, 600_000_000, "second"))];

        movie.DateModified = After;
        Assert.Equal(2, Images().Follow(movie));
        movie.DateModified = later;
        Assert.Equal(2, Images().Follow(movie));

        Assert.Equal(2, _saved.Count);
        Assert.Equal([Named(later, 0), Named(later, 600_000_000)], _chapters.Select(c => c.ImagePath));
        Assert.Equal([Named(later, 0), Named(later, 600_000_000)], Directory.GetFiles(Folder).Order(StringComparer.Ordinal));
        Assert.Equal("first", File.ReadAllText(Named(later, 0)));
        Assert.Equal("second", File.ReadAllText(Named(later, 600_000_000)));
        Assert.All(_chapters, c => Assert.Equal(Extracted, c.ImageDateModified));
        Assert.Empty(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public async Task TheUpdaterRenamesThemOnceTheNewTimeIsSaved()
    {
        using var fixture = new OverrideFixture();
        var movie = fixture.AddMovie("Gladiator (2000)", written: Before);
        _chapters = [Chapter(0, Image(Before, 0, "first"))];
        var saved = DateTime.MinValue;
        fixture.Library.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Callback((BaseItem item, BaseItem _, ItemUpdateType _, CancellationToken _) => saved = item.DateModified)
            .Returns(Task.CompletedTask);
        var updater = new ItemUpdater(new StreamRows(fixture.Repository), fixture.Locks, () => fixture.Library.Object, Images());

        await updater.ShowAsync(movie, new Dictionary<int, string?>(), new FileIdentity(movie.Path, 4096, After), CancellationToken.None);

        Assert.Equal(After, saved);
        Assert.Equal(Named(After, 0), _chapters[0].ImagePath);
        Assert.False(File.Exists(Named(Before, 0)));

        // No new time (a write whose file couldn't be read again): the images stay as they are.
        await updater.ShowAsync(movie, new Dictionary<int, string?>(), null, CancellationToken.None);
        Assert.Single(_saved);
    }

    private static Movie Movie(DateTime modified) => new() { Id = Guid.NewGuid(), Name = "Chaptered", Path = "C:\\media\\Chaptered.mkv", DateModified = modified, RunTimeTicks = 3_000_000_000 };

    private static ChapterInfo Chapter(long start, string? image) => new() { StartPositionTicks = start, ImagePath = image, ImageDateModified = Extracted };

    private static ChapterInfo Copy(ChapterInfo c) => new() { StartPositionTicks = c.StartPositionTicks, Name = c.Name, ImagePath = c.ImagePath, ImageDateModified = c.ImageDateModified };

    private ChapterImages Images() => new(() => _manager.Object, () => _paths.Object, _logger);

    private string Named(DateTime modified, long ticks) => Path.Combine(Folder, modified.Ticks.ToString(CultureInfo.InvariantCulture) + "_" + ticks.ToString(CultureInfo.InvariantCulture) + ".jpg");

    private string Image(DateTime modified, long ticks, string content)
    {
        var path = Named(modified, ticks);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, Extracted);
        return path;
    }
}
