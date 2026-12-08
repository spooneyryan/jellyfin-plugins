using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Files.Mkv;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One audio track's change in an MP4 file's copy: the track by its audio position, its new name (null removes the
/// name: an undo of a track that had none), and what to do with its commentary disposition.
/// </summary>
/// <param name="AudioPosition">The track's position among the file's audio tracks, from 1.</param>
/// <param name="Name">The new name; null removes it.</param>
/// <param name="Flag">The commentary disposition: <see cref="FlagChange.Set"/> adds it, <see cref="FlagChange.Clear"/>
/// and <see cref="FlagChange.Remove"/> take it away (an MP4 has no "off" flag, only the <c>kind</c> box or none).</param>
internal sealed record Mp4Edit(int AudioPosition, string? Name, FlagChange Flag)
{
    /// <summary>
    /// Gets ffmpeg's arguments for the copy (spike TR-S4's corrected command), each passed as is through
    /// <c>ProcessStartInfo.ArgumentList</c>: every stream but the data streams copied as they are (the chapter text
    /// track is written again from the chapters, and a timecode track is refused before), the global tags and the
    /// chapters kept; every other named stream's name written again (ffmpeg reads an MP4 track's name as <c>name</c> but
    /// writes only <c>title</c>, so a copy loses them otherwise); the changes; the original's major brand; the index in
    /// front only when the original had it there; Dolby Vision's configuration box kept (<c>-strict unofficial</c>); and
    /// never over an existing file (<c>-n</c>).
    /// </summary>
    /// <param name="input">The original.</param>
    /// <param name="output">The copy (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>).</param>
    /// <param name="original">The original as ffprobe read it.</param>
    /// <param name="edits">The changes, one per track.</param>
    /// <param name="fastStart">Whether the original's index comes before its media data.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string input, string output, Mp4Probe original, IReadOnlyList<Mp4Edit> edits, bool fastStart)
    {
        ArgumentException.ThrowIfNullOrEmpty(input);
        ArgumentException.ThrowIfNullOrEmpty(output);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0)
        {
            throw new ArgumentException("No track to change.", nameof(edits));
        }

        var audio = original.Audio;
        if (edits.Any(e => e.AudioPosition < 1 || e.AudioPosition > audio.Count) || edits.Select(e => e.AudioPosition).Distinct().Count() != edits.Count)
        {
            throw new ArgumentException("Each change names one of the file's audio tracks, once.", nameof(edits));
        }

        var arguments = new List<string>
        {
            "-hide_banner", "-nostdin", "-v", "error",
            "-i", input,
            "-map", "0", "-map", "-0:d",
            "-c", "copy",
            "-map_metadata", "0", "-map_chapters", "0"
        };

        // Output stream specifiers: the kept streams of each type, in the input's order (data streams aren't mapped).
        foreach (var (letter, type) in new[] { ("v", "video"), ("a", "audio"), ("s", "subtitle") })
        {
            var streams = original.Kept.Where(s => s.CodecType == type).ToList();
            for (var i = 0; i < streams.Count; i++)
            {
                var edit = type == "audio" ? edits.FirstOrDefault(e => e.AudioPosition == i + 1) : null;
                var specifier = Say($"{letter}:{i}");
                if (edit is not null)
                {
                    arguments.Add("-metadata:s:" + specifier);
                    arguments.Add("title=" + (edit.Name ?? string.Empty));
                    switch (edit.Flag)
                    {
                        case FlagChange.Set:
                            arguments.Add("-disposition:" + specifier);
                            arguments.Add("+comment");
                            break;
                        case FlagChange.Clear:
                        case FlagChange.Remove:
                            arguments.Add("-disposition:" + specifier);
                            arguments.Add("-comment");
                            break;
                    }
                }
                else if (streams[i].FileName is { } name)
                {
                    arguments.Add("-metadata:s:" + specifier);
                    arguments.Add("title=" + name);
                }
            }
        }

        if (fastStart)
        {
            arguments.Add("-movflags");
            arguments.Add("+faststart");
        }

        if (original.Tags.TryGetValue("major_brand", out var brand) && brand.Length == 4)
        {
            arguments.Add("-brand");
            arguments.Add(brand);
        }

        // ffmpeg 8.1 writes Dolby Vision's configuration (dvcC, dvvC) only at this level; without it the copy loses it.
        arguments.AddRange(["-strict", "unofficial", "-f", "mp4", "-n", output]);
        return arguments;
    }

    /// <summary>
    /// Gets the commentary disposition a change leaves on a track that had it or not.
    /// </summary>
    /// <param name="before">Whether the track had it.</param>
    /// <param name="change">The change.</param>
    /// <returns>Whether it has it after.</returns>
    public static bool After(bool before, FlagChange change) => MkvEdit.After(before, change) ?? false;

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
