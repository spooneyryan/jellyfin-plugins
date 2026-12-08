namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// One of a file's own audio tracks, as Jellyfin stored it.
/// </summary>
internal sealed record AudioTrack
{
    /// <summary>
    /// Gets the track's position among the file's own audio tracks, from 1: mkvpropedit's <c>track:aN</c> and ffmpeg's
    /// <c>a:N-1</c>. Unlike <see cref="StreamIndex"/> it doesn't move when an external subtitle or audio file is added.
    /// </summary>
    public required int AudioPosition { get; init; }

    /// <summary>
    /// Gets Jellyfin's stream index: external subtitle and audio files are numbered before the file's own streams, so it
    /// shifts when one is added or removed.
    /// </summary>
    public required int StreamIndex { get; init; }

    /// <summary>Gets the codec, as ffprobe names it (<c>ac3</c>, <c>truehd</c>, ...).</summary>
    public string? Codec { get; init; }

    /// <summary>Gets the codec's profile (<c>DTS-HD MA</c>, ...).</summary>
    public string? Profile { get; init; }

    /// <summary>Gets the number of channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets the channel layout (<c>5.1(side)</c>, <c>stereo</c>, ...).</summary>
    public string? ChannelLayout { get; init; }

    /// <summary>Gets the language as stored (an ISO 639-2 code such as <c>eng</c>, or null).</summary>
    public string? Language { get; init; }

    /// <summary>Gets the bit rate in bits per second.</summary>
    public int? BitRate { get; init; }

    /// <summary>Gets the sample rate in Hz.</summary>
    public int? SampleRate { get; init; }

    /// <summary>Gets a value indicating whether the file marks the track as its default.</summary>
    public bool IsDefault { get; init; }

    /// <summary>Gets the title Jellyfin stores and shows now: the file's own, or the name the plugin keeps in Jellyfin.</summary>
    public string? StoredTitle { get; init; }

    /// <summary>Gets the file's own title, whatever Jellyfin shows (null when the file has none).</summary>
    public string? FileTitle { get; init; }

    /// <summary>Gets a value indicating whether <see cref="StoredTitle"/> is the plugin's name rather than the file's.</summary>
    public bool HasStoredName { get; init; }
}
