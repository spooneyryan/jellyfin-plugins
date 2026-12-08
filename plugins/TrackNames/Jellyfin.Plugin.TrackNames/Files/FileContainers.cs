using System;
using System.IO;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// The containers a name can be written into (Part 2): MKV (by mkvpropedit) and MP4 or M4V (by a copy through ffmpeg).
/// </summary>
internal static class FileContainers
{
    /// <summary>Matroska.</summary>
    public const string Mkv = "mkv";

    /// <summary>MP4.</summary>
    public const string Mp4 = "mp4";

    /// <summary>M4V: MP4 under Apple's extension.</summary>
    public const string M4V = "m4v";

    /// <summary>Any other: no name can be written into it.</summary>
    public const string Other = "other";

    /// <summary>
    /// Gets a file's container by its extension, when Jellyfin's own reading of the file (<c>Container</c>, as ffprobe
    /// names the format) agrees or is unknown: an <c>.mkv</c> that Jellyfin read as Matroska, an <c>.mp4</c> or
    /// <c>.m4v</c> it read as MP4. Anything else, a <c>.webm</c>, <c>.mov</c> or a misnamed file, is <see cref="Other"/>.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="container">Jellyfin's container (<c>mkv</c>, <c>matroska,webm</c>, <c>mov,mp4,m4a,3gp,3g2,mj2</c>,
    /// <c>mp4</c>, ...), or null.</param>
    /// <returns><see cref="Mkv"/>, <see cref="Mp4"/>, <see cref="M4V"/> or <see cref="Other"/>.</returns>
    public static string Classify(string? path, string? container)
    {
        var extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        var known = string.IsNullOrWhiteSpace(container) ? null : container.Trim().ToLowerInvariant();
        return extension switch
        {
            ".mkv" when known is null || Has(known, "mkv") || Has(known, "matroska") => Mkv,
            ".mp4" when known is null || Has(known, "mp4") => Mp4,
            ".m4v" when known is null || Has(known, "m4v") || Has(known, "mp4") => M4V,
            _ => Other
        };
    }

    /// <summary>
    /// Gets why a file isn't one a name can be written into, for the refusal: a file whose extension says MKV, MP4 or
    /// M4V but that Jellyfin read as something else (an MPEG transport stream named <c>.mp4</c>, say) is told apart.
    /// </summary>
    /// <param name="path">The file's path.</param>
    /// <param name="container">Jellyfin's container, or null.</param>
    /// <returns>The refusal's text.</returns>
    public static string WhyNot(string? path, string? container)
    {
        var extension = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        if (extension is ".mkv" or ".mp4" or ".m4v" && !string.IsNullOrWhiteSpace(container) && Classify(path, container) == Other)
        {
            return "The file is named " + extension + " but Jellyfin reads it as " + container.Trim() + ", not as " + (extension == ".mkv" ? "Matroska" : "MP4") + "; a name is written into a file only when its name and Jellyfin agree on what it is. Names can be kept in Jellyfin.";
        }

        return "Names can be written into MKV and MP4 files only; this one's can be kept in Jellyfin.";
    }

    // Whether ffprobe's comma-separated format names hold one.
    private static bool Has(string formats, string format) => Array.IndexOf(formats.Split(','), format) >= 0;
}
