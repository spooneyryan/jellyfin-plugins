using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// Reads a video's own audio tracks from Jellyfin's stored streams (<see cref="IMediaStreamRepository"/>), one file at a
/// time: each version of an item is an item of its own with its own streams. It never reads the file.
/// </summary>
/// <remarks>
/// <para>The file's own tracks are the audio streams that aren't external (an external audio file beside the video is
/// a stream of the item too). They are numbered by stream index, from 1: Jellyfin keeps the file's streams in the file's
/// order and numbers external subtitle and audio files before them, so the n-th of them is the file's n-th audio track,
/// mkvpropedit's <c>track:aN</c> and ffmpeg's <c>a:N-1</c>, whatever is beside the file.</para>
/// <para>The stored title is the file's own until the plugin keeps a name in Jellyfin; then the stored title is that
/// name, and <see cref="IFileTitleSource"/> gives the file's own (<see cref="AudioTrack.FileTitle"/>).</para>
/// </remarks>
internal sealed class TrackReader
{
    private readonly IMediaStreamRepository _streams;
    private readonly IFileTitleSource _titles;
    private readonly Func<Video, IReadOnlyList<Video>> _versions;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackReader"/> class.
    /// </summary>
    /// <param name="streams">Jellyfin's stored streams.</param>
    /// <param name="titles">The file's own titles of tracks the plugin names in Jellyfin.</param>
    /// <param name="versions">An item's versions; by default <c>Video.GetAllVersions()</c>. Tests give their own.</param>
    public TrackReader(IMediaStreamRepository streams, IFileTitleSource titles, Func<Video, IReadOnlyList<Video>>? versions = null)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(titles);
        _streams = streams;
        _titles = titles;
        _versions = versions ?? (static video => video.GetAllVersions());
    }

    /// <summary>
    /// Gets a list of streams as a file's own audio tracks: the audio streams that aren't external, in stream index order,
    /// numbered from 1. Works on any list: the stored one, or the one Jellyfin's probe is about to save.
    /// </summary>
    /// <param name="itemId">The item (version) the streams are of.</param>
    /// <param name="file">The file.</param>
    /// <param name="runTimeTicks">The item's run time.</param>
    /// <param name="container">The item's container.</param>
    /// <param name="streams">The streams, of any type.</param>
    /// <param name="titles">Where the file's own titles of named tracks come from; <see cref="NoStoredNames"/> when
    /// <paramref name="streams"/> carry the file's own titles (a probe's).</param>
    /// <returns>The tracks.</returns>
    public static ItemTracks FromStreams(Guid itemId, FileIdentity file, long? runTimeTicks, string? container, IEnumerable<MediaStream?> streams, IFileTitleSource titles)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(titles);
        var own = OwnAudio(streams);
        var tracks = new List<AudioTrack>(own.Count);
        for (var i = 0; i < own.Count; i++)
        {
            var stream = own[i];
            var position = i + 1;
            var named = titles.TryGetFileTitle(itemId, position, stream.Title, out var fileTitle);
            tracks.Add(new AudioTrack
            {
                AudioPosition = position,
                StreamIndex = stream.Index,
                Codec = stream.Codec,
                Profile = stream.Profile,
                Channels = stream.Channels,
                ChannelLayout = stream.ChannelLayout,
                Language = stream.Language,
                BitRate = stream.BitRate,
                SampleRate = stream.SampleRate,
                IsDefault = stream.IsDefault,
                StoredTitle = stream.Title,
                FileTitle = named ? fileTitle : stream.Title,
                HasStoredName = named
            });
        }

        return new ItemTracks
        {
            ItemId = itemId,
            File = file,
            DurationMs = runTimeTicks is > 0 ? runTimeTicks.Value / TimeSpan.TicksPerMillisecond : null,
            Container = container,
            Tracks = tracks
        };
    }

    /// <summary>
    /// Gets a list's own audio streams, in the file's order: the audio streams that aren't external, by stream index. The
    /// n-th is the track at audio position n.
    /// </summary>
    /// <param name="streams">The streams, of any type.</param>
    /// <returns>The file's own audio streams.</returns>
    public static IReadOnlyList<MediaStream> OwnAudio(IEnumerable<MediaStream?> streams)
    {
        ArgumentNullException.ThrowIfNull(streams);
        return streams
            .Where(s => s is { Type: MediaStreamType.Audio, IsExternal: false })
            .Select(s => s!)
            .OrderBy(s => s.Index)
            .ToList();
    }

    /// <summary>
    /// Reads one file's own audio tracks: the video's.
    /// </summary>
    /// <param name="video">The video (one version).</param>
    /// <returns>The tracks; none for a video without audio.</returns>
    public ItemTracks Read(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var streams = _streams.GetMediaStreams(new MediaStreamQuery { ItemId = video.Id, Type = MediaStreamType.Audio }) ?? [];
        return FromStreams(video.Id, FileIdentity.FromItem(video), video.RunTimeTicks, video.Container, streams, _titles);
    }

    /// <summary>
    /// Reads every version of an item, each file once: the item itself first, then its other versions (local and
    /// linked, and the primary when the item is itself an alternate) in Jellyfin's order.
    /// </summary>
    /// <param name="video">The item.</param>
    /// <returns>One entry per file.</returns>
    public IReadOnlyList<ItemTracks> ReadVersions(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var seen = new HashSet<Guid> { video.Id };
        var result = new List<ItemTracks> { Read(video) };
        foreach (var version in _versions(video) ?? [])
        {
            if (version is not null && seen.Add(version.Id))
            {
                result.Add(Read(version));
            }
        }

        return result;
    }
}
