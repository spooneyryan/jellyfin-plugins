using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// What the clips and the playlist exports need from Jellyfin's ffmpeg, checked before a job is queued so a distribution's
/// older or smaller ffmpeg gives a plain sentence instead of ffmpeg's own error. Fast clips copy the streams and need
/// nothing more than ffmpeg; Accurate clips encode with <c>libx264</c> and <c>aac</c>; a playlist export encodes with
/// both too and reads its filter from a file (<c>-/filter_complex</c>), which ffmpeg 7 brought.
/// </summary>
/// <remarks>Jellyfin lists only the encoders it looks for (its <c>EncoderValidator</c>), and that list is empty when it
/// couldn't run ffmpeg to read it; an empty list says nothing, so a missing encoder is only reported when another one of
/// that list is there. An unknown version is not refused either: the export runs, and an ffmpeg that turns out to lack
/// <c>-/filter_complex</c> gets the same plain sentence when it fails (<see cref="ExportRunProblem"/>).</remarks>
internal static class FfmpegRequirements
{
    /// <summary>The sentence for an export that needs a newer ffmpeg than this server's, when only the run showed it.</summary>
    public const string ExportNeedsNewerFfmpegMessage = "Playlist exports need ffmpeg 7.0 or later, and this server's ffmpeg is older. Ask your server admin to use Jellyfin's own ffmpeg.";

    /// <summary>The ffmpeg version a playlist export needs (its <c>-/filter_complex</c> option).</summary>
    public static readonly Version ExportMinVersion = new(7, 0);

    /// <summary>
    /// The version Jellyfin reports for an ffmpeg whose <c>-version</c> line it couldn't read but whose libraries are new
    /// enough: its <c>EncoderValidator.MinVersion</c>, 4.4 on both Jellyfin 10.11 and Jellyfin 12. Git and nightly builds
    /// (<c>ffmpeg version N-118000-g...</c>, <c>ffmpeg version 2025-01-20-git-...</c>) get it, so it says nothing about the real
    /// version and is treated as unknown.
    /// </summary>
    public static readonly Version JellyfinFallbackVersion = new(4, 4);

    /// <summary>The encoders an Accurate clip and a playlist export use.</summary>
    public static readonly IReadOnlyList<string> EncodingEncoders = ["libx264", "aac"];

    // Encoders Jellyfin looks for: one of them there means Jellyfin read ffmpeg's list.
    private static readonly string[] _listedByJellyfin = ["libx264", "aac", "libx265", "mpeg4", "libmp3lame", "libopus", "libvpx-vp9", "srt"];

    /// <summary>
    /// Says why this server's ffmpeg can't make an Accurate clip.
    /// </summary>
    /// <param name="encoder">Jellyfin's ffmpeg.</param>
    /// <returns>The user's sentence; <c>null</c> when nothing is known to be missing.</returns>
    public static string? AccurateClipProblem(IMediaEncoder encoder)
        => MissingEncoder(encoder) is { } missing
            ? string.Format(CultureInfo.InvariantCulture, "This server's ffmpeg can't make Accurate clips (it has no {0} encoder). Make a Fast clip instead, or ask your server admin to use Jellyfin's own ffmpeg.", missing)
            : null;

    /// <summary>
    /// Says why this server's ffmpeg can't make a playlist export.
    /// </summary>
    /// <param name="encoder">Jellyfin's ffmpeg.</param>
    /// <returns>The user's sentence; <c>null</c> when nothing is known to be missing.</returns>
    public static string? ExportProblem(IMediaEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        if (Version(encoder) is { } version && version < ExportMinVersion)
        {
            return string.Format(CultureInfo.InvariantCulture, "Playlist exports need ffmpeg {0} or later, and this server has ffmpeg {1}. Ask your server admin to use Jellyfin's own ffmpeg.", ExportMinVersion.ToString(2), version.ToString(2));
        }

        return MissingEncoder(encoder) is { } missing
            ? string.Format(CultureInfo.InvariantCulture, "This server's ffmpeg can't make playlist exports (it has no {0} encoder). Ask your server admin to use Jellyfin's own ffmpeg.", missing)
            : null;
    }

    /// <summary>
    /// Says why a playlist export failed when ffmpeg's error shows it is older than 7 (it doesn't know
    /// <c>-/filter_complex</c>): the case of a version Jellyfin couldn't read, which isn't refused up front.
    /// </summary>
    /// <param name="ffmpegError">The failure's message, with ffmpeg's last error lines.</param>
    /// <returns>The user's sentence; <c>null</c> when the failure is something else.</returns>
    public static string? ExportRunProblem(string? ffmpegError)
        => ffmpegError is not null && ffmpegError.Contains("Unrecognized option '/filter_complex'", StringComparison.Ordinal)
            ? ExportNeedsNewerFfmpegMessage
            : null;

    /// <summary>
    /// Describes this server's ffmpeg for Diagnostics: whether it is set, its version (<c>null</c> when unknown), the encoders the clips need, and what
    /// it can't do.
    /// </summary>
    /// <param name="encoder">Jellyfin's ffmpeg.</param>
    /// <returns>The entry.</returns>
    public static IDictionary<string, object?> Describe(IMediaEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        var configured = !string.IsNullOrEmpty(encoder.EncoderPath);
        var problems = new List<string>();
        if (!configured)
        {
            problems.Add("ffmpeg isn't configured on this server, so no clip can be made.");
        }
        else
        {
            if (AccurateClipProblem(encoder) is { } accurate)
            {
                problems.Add(accurate);
            }

            if (ExportProblem(encoder) is { } export && !problems.Contains(export, StringComparer.Ordinal))
            {
                problems.Add(export);
            }
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Configured"] = configured,
            ["Version"] = Version(encoder)?.ToString(),
            ["Encoders"] = KnowsEncoders(encoder) ? EncodingEncoders.ToDictionary(e => e, encoder.SupportsEncoder, StringComparer.Ordinal) : null,
            ["Problems"] = problems
        };
    }

    private static string? MissingEncoder(IMediaEncoder encoder)
    {
        ArgumentNullException.ThrowIfNull(encoder);
        return KnowsEncoders(encoder) ? EncodingEncoders.FirstOrDefault(e => !encoder.SupportsEncoder(e)) : null;
    }

    private static bool KnowsEncoders(IMediaEncoder encoder)
        => _listedByJellyfin.Any(encoder.SupportsEncoder);

    // Null when Jellyfin couldn't read it, including its fallback value for a version line it couldn't parse.
    private static Version? Version(IMediaEncoder encoder)
        => encoder.EncoderVersion is { } version && !version.Equals(JellyfinFallbackVersion) ? version : null;
}
