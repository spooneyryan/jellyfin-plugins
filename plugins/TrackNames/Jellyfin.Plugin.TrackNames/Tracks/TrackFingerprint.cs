using System;
using System.Collections.Generic;
using System.Globalization;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// What tells one audio track from another, kept with a name so the name can be checked against the file later: the
/// track's position among the file's own audio tracks, how many such tracks the file has, the codec, channels,
/// language, the file's duration, the bit rate, sample rate, codec profile and channel layout, and the file's own title.
/// The file itself is told apart by its <see cref="FileIdentity"/>, kept beside the fingerprints.
/// </summary>
/// <remarks>
/// <para>Codec, profile, layout and language are compared trimmed and without case; a language of <c>und</c>,
/// <c>mis</c>, <c>zxx</c> or none is unknown. The duration is the file's (Jellyfin keeps no duration per audio track),
/// compared within <see cref="DurationToleranceMs"/>; the bit rate within <see cref="BitRateTolerance"/> (a remux or a
/// new probe can report a slightly different rate). The duration, bit rate, sample rate, profile and layout are ignored
/// when either side doesn't know them. The title is the file's own, never a name the plugin keeps in Jellyfin
/// (<see cref="IFileTitleSource"/>), and is compared on its own.</para>
/// <para>Two tracks of a file can have the same fingerprint but for their position: two stereo AC3 commentaries, say.
/// After the file changed, the position alone can't tell which is which, so <see cref="Check"/> answers
/// <see cref="TrackMatch.Ambiguous"/> for them.</para>
/// </remarks>
/// <param name="AudioPosition">The track's position among the file's own audio tracks, from 1.</param>
/// <param name="AudioTracks">How many audio tracks of its own the file has.</param>
/// <param name="Codec">The codec.</param>
/// <param name="Channels">The number of channels.</param>
/// <param name="Language">The language.</param>
/// <param name="DurationMs">The file's duration in milliseconds.</param>
/// <param name="FileTitle">The file's own title of the track.</param>
/// <param name="BitRate">The bit rate, in bits per second.</param>
/// <param name="SampleRate">The sample rate, in hertz.</param>
/// <param name="Profile">The codec profile, such as <c>DTS-HD MA</c> or <c>LC</c>.</param>
/// <param name="ChannelLayout">The channel layout, such as <c>5.1(side)</c>.</param>
internal sealed record TrackFingerprint(
    int AudioPosition,
    int AudioTracks,
    string? Codec,
    int? Channels,
    string? Language,
    long? DurationMs,
    string? FileTitle,
    int? BitRate = null,
    int? SampleRate = null,
    string? Profile = null,
    string? ChannelLayout = null)
{
    /// <summary>How far two durations may be apart and still be the same file's: 2 seconds (a remux of the same video can
    /// change the container's duration by a few frames).</summary>
    public const long DurationToleranceMs = 2000;

    /// <summary>How far two bit rates may be apart, as a share of the higher, and still be the same track's: 10 %.</summary>
    public const double BitRateTolerance = 0.10;

    /// <summary>
    /// Gets the fingerprint of a file's track.
    /// </summary>
    /// <param name="item">The file's tracks.</param>
    /// <param name="track">One of them.</param>
    /// <returns>The fingerprint.</returns>
    public static TrackFingerprint Of(ItemTracks item, AudioTrack track)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(track);
        return new TrackFingerprint(
            track.AudioPosition,
            item.Tracks.Count,
            track.Codec,
            track.Channels,
            track.Language,
            item.DurationMs,
            track.FileTitle,
            track.BitRate,
            track.SampleRate,
            track.Profile,
            track.ChannelLayout);
    }

    /// <summary>
    /// Compares a recorded fingerprint with the current one of the track at the same position, without looking at the
    /// file's other tracks (<see cref="Check"/> does).
    /// </summary>
    /// <param name="recorded">The fingerprint recorded with a name.</param>
    /// <param name="current">The track's fingerprint now.</param>
    /// <returns><see cref="TrackMatch.Same"/>, <see cref="TrackMatch.SameTrackNewTitle"/> when only the file's own title differs,
    /// or <see cref="TrackMatch.Different"/>.</returns>
    public static TrackMatch Match(TrackFingerprint recorded, TrackFingerprint? current)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        if (current is null || Differences(recorded, current).Count > 0)
        {
            return TrackMatch.Different;
        }

        return string.Equals(recorded.FileTitle ?? string.Empty, current.FileTitle ?? string.Empty, StringComparison.Ordinal)
            ? TrackMatch.Same
            : TrackMatch.SameTrackNewTitle;
    }

    /// <summary>
    /// Decides whether a name recorded for a track still belongs to the track at its position: the rule for putting a
    /// kept name back after Jellyfin read the file again.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>The track at the recorded position must match the recorded fingerprint (<see cref="Match"/>), or the answer
    /// is <see cref="TrackMatch.Different"/>.</item>
    /// <item>When the file is the one recorded (<see cref="FileIdentityMatch.Same"/>, or <see cref="FileIdentityMatch.Moved"/>:
    /// the same size and last-write time under another path), the positions are the file's own and that match stands.</item>
    /// <item>Otherwise (the file changed, or its identity is unknown), if another of its audio tracks matches the
    /// fingerprint as well, the position can't tell them apart: <see cref="TrackMatch.Ambiguous"/>, so the name is not
    /// put back by itself.</item>
    /// </list>
    /// </remarks>
    /// <param name="recordedFile">The file's identity recorded with the name.</param>
    /// <param name="recorded">The track's fingerprint recorded with the name.</param>
    /// <param name="current">The file's tracks now (<see cref="TrackReader"/>, with the file's own titles).</param>
    /// <returns>How the name's track compares.</returns>
    public static TrackMatch Check(FileIdentity recordedFile, TrackFingerprint recorded, ItemTracks current)
    {
        ArgumentNullException.ThrowIfNull(recordedFile);
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(current);
        var match = Match(recorded, current.Fingerprint(recorded.AudioPosition));
        if (match == TrackMatch.Different)
        {
            return match;
        }

        if (FileIdentity.Compare(recordedFile, current.File) is FileIdentityMatch.Same or FileIdentityMatch.Moved)
        {
            return match;
        }

        foreach (var track in current.Tracks)
        {
            if (track.AudioPosition != recorded.AudioPosition
                && Differences(recorded with { AudioPosition = track.AudioPosition }, Of(current, track)).Count == 0)
            {
                return TrackMatch.Ambiguous;
            }
        }

        return match;
    }

    /// <summary>
    /// Lists what makes two fingerprints different tracks, for the log and a stale record's reason: the names of the
    /// fields that differ (<c>AudioPosition</c>, <c>AudioTracks</c>, <c>Codec</c>, <c>Channels</c>, <c>Language</c>,
    /// <c>DurationMs</c>, <c>BitRate</c>, <c>SampleRate</c>, <c>Profile</c>, <c>ChannelLayout</c>). The title isn't one of
    /// them.
    /// </summary>
    /// <param name="recorded">The recorded fingerprint.</param>
    /// <param name="current">The current one.</param>
    /// <returns>The fields, empty when they are the same track.</returns>
    public static IReadOnlyList<string> Differences(TrackFingerprint recorded, TrackFingerprint current)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(current);
        var fields = new List<string>();
        if (recorded.AudioPosition != current.AudioPosition)
        {
            fields.Add(nameof(AudioPosition));
        }

        if (recorded.AudioTracks != current.AudioTracks)
        {
            fields.Add(nameof(AudioTracks));
        }

        if (!string.Equals(NormalizeCodec(recorded.Codec), NormalizeCodec(current.Codec), StringComparison.Ordinal))
        {
            fields.Add(nameof(Codec));
        }

        if (recorded.Channels != current.Channels)
        {
            fields.Add(nameof(Channels));
        }

        if (!string.Equals(NormalizeLanguage(recorded.Language), NormalizeLanguage(current.Language), StringComparison.Ordinal))
        {
            fields.Add(nameof(Language));
        }

        if (recorded.DurationMs is { } a && current.DurationMs is { } b && Math.Abs(a - b) > DurationToleranceMs)
        {
            fields.Add(nameof(DurationMs));
        }

        if (recorded.BitRate is { } r and > 0 && current.BitRate is { } c and > 0 && Math.Abs(r - c) > BitRateTolerance * Math.Max(r, c))
        {
            fields.Add(nameof(BitRate));
        }

        if (recorded.SampleRate is { } s and > 0 && current.SampleRate is { } t and > 0 && s != t)
        {
            fields.Add(nameof(SampleRate));
        }

        if (Differ(recorded.Profile, current.Profile))
        {
            fields.Add(nameof(Profile));
        }

        if (Differ(recorded.ChannelLayout, current.ChannelLayout))
        {
            fields.Add(nameof(ChannelLayout));
        }

        return fields;
    }

    /// <summary>
    /// Gets a codec as compared: trimmed, lower case; empty is null.
    /// </summary>
    /// <param name="codec">The codec.</param>
    /// <returns>The normalized codec.</returns>
    public static string? NormalizeCodec(string? codec)
        => string.IsNullOrWhiteSpace(codec) ? null : codec.Trim().ToLowerInvariant();

    /// <summary>
    /// Gets a language as compared: trimmed, lower case; empty, <c>und</c> (undetermined) and <c>mis</c>/<c>zxx</c> are
    /// unknown (null).
    /// </summary>
    /// <param name="language">The language.</param>
    /// <returns>The normalized language.</returns>
    public static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        var value = language.Trim().ToLowerInvariant();
        return value is "und" or "mis" or "zxx" ? null : value;
    }

    /// <inheritdoc />
    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"a{AudioPosition}/{AudioTracks} {Codec} {Profile} {Channels}ch {ChannelLayout} {Language} {BitRate}b/s {SampleRate}Hz {DurationMs}ms");

    // Two optional texts differ only when both are known.
    private static bool Differ(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
            && !string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
