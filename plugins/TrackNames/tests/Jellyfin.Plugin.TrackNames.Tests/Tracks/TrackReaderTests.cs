using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Moq;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Streams;

namespace Jellyfin.Plugin.TrackNames.Tests.Tracks;

/// <summary>
/// The track reader: the file's own audio tracks from the stored streams, numbered by audio position whatever Jellyfin
/// numbers before them, each version once, and the file's own title when the plugin keeps a name in Jellyfin.
/// </summary>
public sealed class TrackReaderTests
{
    [Fact]
    public void Read_NumbersTheFilesOwnAudioTracks_FromOne_InStreamOrder()
    {
        var movie = Movie("Gladiator");

        var tracks = Read(movie, Gladiator());

        Assert.Equal(movie.Id, tracks.ItemId);
        Assert.Equal([1, 2, 3], tracks.Tracks.Select(t => t.AudioPosition));
        Assert.Equal([1, 2, 3], tracks.Tracks.Select(t => t.StreamIndex));
        Assert.Equal(["truehd", "ac3", "ac3"], tracks.Tracks.Select(t => t.Codec));
        Assert.Equal([null, "ENG - DOLBY", "ENG - DOLBY"], tracks.Tracks.Select(t => t.StoredTitle));
        Assert.Equal(tracks.Tracks.Select(t => t.StoredTitle), tracks.Tracks.Select(t => t.FileTitle));
        Assert.All(tracks.Tracks, t => Assert.False(t.HasStoredName));
        Assert.True(tracks.Tracks[0].IsDefault);
        Assert.Equal(8, tracks.Tracks[0].Channels);
        Assert.Equal(9_300_000, tracks.DurationMs);
        Assert.Equal("mkv", tracks.Container);
    }

    [Fact]
    public void Read_KeepsTheAudioPositions_WhenExternalSubtitlesAndAudioComeFirst()
    {
        // 12.4 puts external subtitle and audio files at index 0.. and moves every file stream up (in a sandbox, one .srt
        // moved the remembered index 3 to another track). The audio positions don't move.
        var movie = Movie("Gladiator");
        MediaStream[] shifted =
        [
            ExternalSubtitle(0),
            ExternalSubtitle(1),
            ExternalAudio(2, "Commentary file"),
            Video(3),
            Audio(4, null, "truehd", 8, "eng", 4_000_000, isDefault: true),
            Audio(5, "ENG - DOLBY"),
            Audio(6, "ENG - DOLBY"),
        ];

        var plain = Read(movie, Gladiator());
        var tracks = Read(movie, shifted);

        Assert.Equal([1, 2, 3], tracks.Tracks.Select(t => t.AudioPosition));
        Assert.Equal([4, 5, 6], tracks.Tracks.Select(t => t.StreamIndex));
        Assert.DoesNotContain(tracks.Tracks, t => t.StoredTitle == "Commentary file");
        Assert.Equal(plain.Tracks.Select(t => TrackFingerprint.Of(plain, t)), tracks.Tracks.Select(t => TrackFingerprint.Of(tracks, t)));
    }

    [Fact]
    public void Read_AsksOnlyForTheItemsAudioRows()
    {
        var movie = Movie("Gladiator");
        var repository = Repository(new Dictionary<Guid, MediaStream[]> { [movie.Id] = Gladiator() });

        new TrackReader(repository.Object, NoStoredNames.Instance).Read(movie);

        repository.Verify(r => r.GetMediaStreams(It.Is<MediaStreamQuery>(q => q.ItemId == movie.Id && q.Type == MediaStreamType.Audio && q.Index == null)), Times.Once);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public void Read_OrdersByIndex_WhateverOrderTheRowsComeIn()
    {
        var movie = Movie("Unordered");
        var rows = new[] { Audio(3, "C"), Audio(1, "A"), Video(0), Audio(2, "B") };
        var repository = new Mock<IMediaStreamRepository>();
        repository.Setup(r => r.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(rows);

        var tracks = new TrackReader(repository.Object, NoStoredNames.Instance).Read(movie);

        Assert.Equal(["A", "B", "C"], tracks.Tracks.Select(t => t.StoredTitle));
        Assert.Equal([1, 2, 3], tracks.Tracks.Select(t => t.AudioPosition));
    }

    [Fact]
    public void Read_AnItemWithoutAudio_HasNoTracks()
    {
        var movie = Movie("Silent");

        var tracks = Read(movie, Video(0), Subtitle(1));
        var none = Read(movie);

        Assert.Empty(tracks.Tracks);
        Assert.Empty(none.Tracks);
        Assert.Null(tracks.Fingerprint(1));
        Assert.Null(tracks.Fingerprint(0));
    }

    [Fact]
    public void Read_GivesTheFilesOwnTitle_WhenThePluginKeepsANameInJellyfin()
    {
        // With a name kept in Jellyfin the stored row holds that name; the title source has the file's.
        var movie = Movie("Gladiator");
        var titles = new Mock<IFileTitleSource>();
        string? original = "ENG - DOLBY";
        titles.Setup(t => t.TryGetFileTitle(movie.Id, 2, "Commentary with Ridley Scott", out original)).Returns(true);
        var rows = Gladiator();
        rows[2].Title = "Commentary with Ridley Scott";

        var tracks = new TrackReader(Repository(new Dictionary<Guid, MediaStream[]> { [movie.Id] = rows }).Object, titles.Object).Read(movie);

        Assert.Equal("Commentary with Ridley Scott", tracks.Tracks[1].StoredTitle);
        Assert.Equal("ENG - DOLBY", tracks.Tracks[1].FileTitle);
        Assert.True(tracks.Tracks[1].HasStoredName);
        Assert.Equal("ENG - DOLBY", tracks.Fingerprint(2)!.FileTitle);
        Assert.False(tracks.Tracks[2].HasStoredName);
        Assert.Equal("ENG - DOLBY", tracks.Tracks[2].FileTitle);
    }

    [Fact]
    public void FromStreams_ReadsAProbesList_WithTheFilesTitles()
    {
        // The list Jellyfin's probe hands to SaveMediaStreams carries the file's own titles: the same positions, no
        // title source needed.
        var movie = Movie("Gladiator");
        var file = FileIdentity.FromItem(movie);
        MediaStream?[] probed = [ExternalSubtitle(0), null, .. Gladiator()];

        var tracks = TrackReader.FromStreams(movie.Id, file, movie.RunTimeTicks, movie.Container, probed, NoStoredNames.Instance);

        Assert.Equal(Read(movie, Gladiator()).Tracks.Select(t => t with { StreamIndex = 0 }), tracks.Tracks.Select(t => t with { StreamIndex = 0 }));
    }

    [Fact]
    public void ReadVersions_ReadsEachFileOnce_TheItemFirst()
    {
        var primary = Movie("Gladiator");
        var extended = Movie("Gladiator - Extended");
        var other = Movie("Gladiator - 720p");
        var rows = new Dictionary<Guid, MediaStream[]>
        {
            [primary.Id] = Gladiator(),
            [extended.Id] = [Video(0), Audio(1, null, "dts", 6), Audio(2, "Commentary")],
            [other.Id] = [Video(0), Audio(1, null, "aac", 2)],
        };
        var reader = new TrackReader(Repository(rows).Object, NoStoredNames.Instance, _ => [extended, primary, other, extended]);

        var versions = reader.ReadVersions(primary);

        Assert.Equal([primary.Id, extended.Id, other.Id], versions.Select(v => v.ItemId));
        Assert.Equal([3, 2, 1], versions.Select(v => v.Tracks.Count));
        Assert.Equal(extended.Path, versions[1].File.Path);
        Assert.Equal("Commentary", versions[1].Tracks[1].StoredTitle);
    }

    [Fact]
    public void ReadVersions_WithoutOtherVersions_IsTheItemAlone()
    {
        var movie = Movie("Alone");
        var reader = new TrackReader(Repository(new Dictionary<Guid, MediaStream[]> { [movie.Id] = Gladiator() }).Object, NoStoredNames.Instance, _ => []);

        Assert.Equal([movie.Id], reader.ReadVersions(movie).Select(v => v.ItemId));
    }

    [Fact]
    public void FileIdentity_FromItem_IsWhatJellyfinStored_UnknownsNull()
    {
        var movie = Movie("Gladiator", size: 1234);
        var bare = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Size = 0, DateModified = DateTime.MinValue };

        Assert.Equal(new FileIdentity(movie.Path, 1234, Written), FileIdentity.FromItem(movie));
        Assert.Equal(DateTimeKind.Utc, FileIdentity.FromItem(movie).LastWriteUtc!.Value.Kind);
        Assert.Equal(new FileIdentity(null, null, null), FileIdentity.FromItem(bare));
    }

    [Fact]
    public void Read_AnItemWithoutRunTime_HasNoDuration()
    {
        var movie = Movie("Gladiator", runTimeTicks: 0);

        Assert.Null(Read(movie, Gladiator()).DurationMs);
        Assert.Null(Read(movie, Gladiator()).Fingerprint(2)!.DurationMs);
    }

    [Fact]
    public void Read_IsVideoAgnostic_EpisodesAndMusicVideosToo()
    {
        Video[] videos = [new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid() }, new MusicVideo { Id = Guid.NewGuid() }];
        foreach (var video in videos)
        {
            var reader = new TrackReader(Repository(new Dictionary<Guid, MediaStream[]> { [video.Id] = Gladiator() }).Object, NoStoredNames.Instance);
            Assert.Equal(3, reader.Read(video).Tracks.Count);
        }
    }
}
