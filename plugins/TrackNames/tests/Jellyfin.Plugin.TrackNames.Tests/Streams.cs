using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Moq;

namespace Jellyfin.Plugin.TrackNames.Tests;

/// <summary>
/// Stream rows and items as Jellyfin 12.4 stores them, for the reader, scorer and scan tests.
/// </summary>
internal static class Streams
{
    /// <summary>A file's last-write time in the tests.</summary>
    public static readonly DateTime Written = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Gets an audio stream of the file.
    /// </summary>
    public static MediaStream Audio(int index, string? title, string codec = "ac3", int channels = 2, string? language = "eng", int? bitRate = 192_000, bool isDefault = false)
        => new() { Type = MediaStreamType.Audio, Index = index, Title = title, Codec = codec, Channels = channels, Language = language, BitRate = bitRate, IsDefault = isDefault, SampleRate = 48_000 };

    /// <summary>Gets a video stream.</summary>
    public static MediaStream Video(int index) => new() { Type = MediaStreamType.Video, Index = index, Codec = "h264", Width = 1920, Height = 1080 };

    /// <summary>Gets an external subtitle (Jellyfin numbers these before the file's streams).</summary>
    public static MediaStream ExternalSubtitle(int index) => new() { Type = MediaStreamType.Subtitle, Index = index, Codec = "srt", Language = "eng", IsExternal = true, Path = @"C:\media\movie.en.srt" };

    /// <summary>Gets an external audio file beside the video.</summary>
    public static MediaStream ExternalAudio(int index, string? title) => new() { Type = MediaStreamType.Audio, Index = index, Codec = "aac", Channels = 2, Language = "eng", Title = title, IsExternal = true, Path = @"C:\media\movie.en.commentary.mka" };

    /// <summary>Gets an embedded subtitle.</summary>
    public static MediaStream Subtitle(int index) => new() { Type = MediaStreamType.Subtitle, Index = index, Codec = "subrip", Language = "eng" };

    /// <summary>
    /// Gets the classic case: 1080p, a 7.1 TrueHD main track and two stereo AC3 tracks named "ENG - DOLBY".
    /// </summary>
    public static MediaStream[] Gladiator() =>
    [
        Video(0),
        Audio(1, null, "truehd", 8, "eng", 4_000_000, isDefault: true),
        Audio(2, "ENG - DOLBY", "ac3", 2, "eng", 192_000),
        Audio(3, "ENG - DOLBY", "ac3", 2, "eng", 192_000),
        Subtitle(4),
    ];

    /// <summary>Gets a movie with a file.</summary>
    public static Movie Movie(string name, Guid? id = null, long size = 31_457_280_000, DateTime? written = null, long runTimeTicks = 93_000_000_000, DateTime? added = null)
        => new()
        {
            Id = id ?? Guid.NewGuid(),
            Name = name,
            ProductionYear = 2000,
            Path = @"C:\media\" + name + @"\" + name + ".mkv",
            Size = size,
            DateModified = written ?? Written,
            DateCreated = added ?? Written,
            RunTimeTicks = runTimeTicks,
            Container = "mkv"
        };

    /// <summary>
    /// Gets a stream repository that answers each item's rows, filtered and ordered as 12.4's does.
    /// </summary>
    public static Mock<IMediaStreamRepository> Repository(IDictionary<Guid, MediaStream[]> rows)
    {
        var repository = new Mock<IMediaStreamRepository>();
        repository
            .Setup(r => r.GetMediaStreams(It.IsAny<MediaStreamQuery>()))
            .Returns((MediaStreamQuery q) => (rows.TryGetValue(q.ItemId, out var all) ? all : [])
                .Where(s => q.Type is null || s.Type == q.Type)
                .Where(s => q.Index is null || s.Index == q.Index)
                .OrderBy(s => s.Index)
                .ToArray());
        return repository;
    }

    /// <summary>Reads a movie's tracks with the given rows.</summary>
    public static ItemTracks Read(Movie movie, params MediaStream[] rows)
        => new TrackReader(Repository(new Dictionary<Guid, MediaStream[]> { [movie.Id] = rows }).Object, NoStoredNames.Instance).Read(movie);
}
