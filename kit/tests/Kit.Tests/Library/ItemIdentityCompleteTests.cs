using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Kit.Library;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Library;

/// <summary>
/// <see cref="ItemIdentity.Complete"/>: a record's stored snapshot filled in from the one captured when its item was
/// removed, the capture's fields winning and nothing the record has being lost.
/// </summary>
public sealed class ItemIdentityCompleteTests
{
    private static readonly IdentitySnapshot Stored = new()
    {
        ItemId = Guid.Parse("8fb8a4d6-a3e2-4d14-bd3e-1b02f6e7a0c1"),
        Kind = "Movie",
        Name = "Heat",
        Year = 1995,
        ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "949" },
        RunTimeTicks = 100
    };

    [Fact]
    public void WithoutACapture_OrWithOneOfAnotherItem_TheStoredSnapshotComesBackItself()
    {
        Assert.Same(Stored, ItemIdentity.Complete(Stored, null));
        Assert.Same(Stored, ItemIdentity.Complete(Stored, Stored with { ItemId = Guid.NewGuid(), Year = 2000, Path = @"C:\other.mkv" }));
    }

    [Fact]
    public void ACaptureThatAddsNothing_GivesTheStoredSnapshotItself_SoNothingIsWritten()
    {
        Assert.Same(Stored, ItemIdentity.Complete(Stored, new IdentitySnapshot { ItemId = Stored.ItemId }));
        Assert.Same(Stored, ItemIdentity.Complete(Stored, Stored with { }));
    }

    [Fact]
    public void EachFieldTheCaptureHas_Wins_AndTheOthersAreKept()
    {
        var series = Guid.NewGuid();
        var season = Guid.NewGuid();
        var album = Guid.NewGuid();
        var captured = new IdentitySnapshot
        {
            ItemId = Stored.ItemId,
            Kind = "Episode",
            Year = 1996,
            SeriesProviderIds = new Dictionary<string, string> { ["Tvdb"] = "7" },
            SeriesName = "A Series",
            Season = 2,
            Episode = 5,
            SeriesId = series,
            SeasonId = season,
            AlbumId = album,
            RunTimeTicks = 250,
            Path = @"C:\media\heat.mkv"
        };

        var completed = ItemIdentity.Complete(Stored, captured);

        Assert.Equal(("Episode", "Heat", 1996, "949"), (completed.Kind, completed.Name, completed.Year, completed.ProviderIds["Tmdb"]));
        Assert.Equal(("7", "A Series", 2, 5), (completed.SeriesProviderIds!["Tvdb"], completed.SeriesName, completed.Season, completed.Episode));
        Assert.Equal((series, season, album), (completed.SeriesId, completed.SeasonId, completed.AlbumId));
        Assert.Equal((250, @"C:\media\heat.mkv"), (completed.RunTimeTicks, completed.Path));
        Assert.Equal(Stored.ItemId, completed.ItemId);
    }

    [Fact]
    public void TheCapturesProviderIds_ReplaceTheStoredOnes_OnlyWhenItHasAny()
    {
        var withIds = ItemIdentity.Complete(Stored, new IdentitySnapshot { ItemId = Stored.ItemId, ProviderIds = new Dictionary<string, string> { ["Imdb"] = "tt0113277" } });
        var withName = ItemIdentity.Complete(Stored, new IdentitySnapshot { ItemId = Stored.ItemId, Name = "Heat (restored)" });

        Assert.Equal(["Imdb"], withIds.ProviderIds.Keys);
        Assert.Equal(("Heat (restored)", "949", 100), (withName.Name, withName.ProviderIds["Tmdb"], withName.RunTimeTicks));
    }
}
