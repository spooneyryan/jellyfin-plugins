using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One stream of a file as Jellyfin's ffmpeg reads it whole (<c>-map 0 -c copy -f null -</c>): its packets and their
/// bytes, from ffmpeg's statistics. The original and the copy are read the same way, so their counts compare like with
/// like: what ffmpeg reads of the original is what a copy can hold, and a copy that holds it all reads the same.
/// </summary>
/// <param name="Index">The stream's index in the file.</param>
/// <param name="Kind">ffmpeg's word for it: <c>video</c>, <c>audio</c>, <c>subtitle</c>, <c>data</c> and so on.</param>
/// <param name="Packets">The packets read.</param>
/// <param name="Bytes">Their bytes.</param>
internal sealed partial record Mp4PacketRead(int Index, string Kind, long Packets, long Bytes)
{
    /// <summary>
    /// Gets ffmpeg's arguments for the read: every stream, nothing decoded, nothing written.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string path)
        => ["-hide_banner", "-nostdin", "-v", "verbose", "-i", path, "-map", "0", "-c", "copy", "-f", "null", "-"];

    /// <summary>
    /// Reads ffmpeg's statistics of its input (<c>Input stream #0:1 (audio): 938 packets read (1440768 bytes);</c>).
    /// </summary>
    /// <param name="log">The end of ffmpeg's error output.</param>
    /// <returns>Every input stream, by index; null when the statistics aren't there (the read didn't end).</returns>
    public static IReadOnlyList<Mp4PacketRead>? Parse(string? log)
    {
        if (string.IsNullOrEmpty(log) || !TotalLine().IsMatch(log))
        {
            return null;
        }

        var streams = new SortedDictionary<int, Mp4PacketRead>();
        foreach (Match match in StreamLine().Matches(log))
        {
            var index = int.Parse(match.Groups["index"].Value, CultureInfo.InvariantCulture);
            streams[index] = new Mp4PacketRead(
                index,
                match.Groups["kind"].Value,
                long.Parse(match.Groups["packets"].Value, CultureInfo.InvariantCulture),
                long.Parse(match.Groups["bytes"].Value, CultureInfo.InvariantCulture));
        }

        return streams.Count > 0 ? [.. streams.Values] : null;
    }

    [GeneratedRegex(@"Input stream #0:(?<index>\d+) \((?<kind>[a-z]+)\): (?<packets>\d+) packets read \((?<bytes>\d+) bytes\)", RegexOptions.CultureInvariant)]
    private static partial Regex StreamLine();

    [GeneratedRegex(@"Total: \d+ packets \(\d+ bytes\) demuxed", RegexOptions.CultureInvariant)]
    private static partial Regex TotalLine();
}
