using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// One track's change in an MKV file: the track by its UID, its new name (null removes the name), and what to do with
/// its commentary flag.
/// </summary>
/// <param name="Uid">The track's UID (<c>mkvmerge -J</c>), in decimal.</param>
/// <param name="Name">The new name; null removes the name (an undo of a track that had none).</param>
/// <param name="Flag">The commentary flag.</param>
internal sealed record MkvEdit(string Uid, string? Name, FlagChange Flag)
{
    /// <summary>
    /// Gets mkvpropedit's arguments for some tracks' changes, each passed as is through
    /// <c>ProcessStartInfo.ArgumentList</c> (quotes, backslashes and Unicode arrive exactly): the file
    /// first, English messages marked for a program (<c>--ui-language en --gui-mode</c>; without <c>--ui-language</c>
    /// outside Windows, where the C locale makes them English), the file flushed when closed, then
    /// <c>--edit track:=&lt;uid&gt;</c> and its <c>--set</c> and <c>--delete</c> for each track.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="edits">The changes.</param>
    /// <param name="uiLanguage">Whether <c>--ui-language en</c> is passed (Windows).</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string path, IReadOnlyList<MkvEdit> edits, bool uiLanguage = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0)
        {
            throw new ArgumentException("No track to change.", nameof(edits));
        }

        var arguments = uiLanguage
            ? new List<string> { path, "--ui-language", "en", "--gui-mode", "--flush-on-close" }
            : new List<string> { path, "--gui-mode", "--flush-on-close" };
        foreach (var edit in edits)
        {
            if (string.IsNullOrEmpty(edit.Uid) || !ulong.TryParse(edit.Uid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            {
                throw new ArgumentException("A track's UID is a decimal number.", nameof(edits));
            }

            arguments.Add("--edit");
            arguments.Add("track:=" + edit.Uid);
            if (edit.Name is null)
            {
                arguments.Add("--delete");
                arguments.Add("name");
            }
            else
            {
                arguments.Add("--set");
                arguments.Add("name=" + edit.Name);
            }

            switch (edit.Flag)
            {
                case FlagChange.Set:
                    arguments.Add("--set");
                    arguments.Add("flag-commentary=1");
                    break;
                case FlagChange.Clear:
                    arguments.Add("--set");
                    arguments.Add("flag-commentary=0");
                    break;
                case FlagChange.Remove:
                    arguments.Add("--delete");
                    arguments.Add("flag-commentary");
                    break;
            }
        }

        return arguments;
    }

    /// <summary>
    /// Gets the change that takes a commentary flag from one state to another: nothing when they are the same;
    /// <see cref="FlagChange.Remove"/> to a flag that isn't there (an undo of a write into a file that had no such element:
    /// writing 0 would add one); otherwise the value.
    /// </summary>
    /// <param name="from">The flag now: null when the element isn't there.</param>
    /// <param name="to">The flag wanted: null for no element.</param>
    /// <returns>The change.</returns>
    public static FlagChange Between(bool? from, bool? to)
        => from == to ? FlagChange.Keep : to switch
        {
            null => FlagChange.Remove,
            true => FlagChange.Set,
            false => FlagChange.Clear
        };

    /// <summary>
    /// Gets the flag a change leaves, from the flag before it.
    /// </summary>
    /// <param name="before">The flag before: null when the element isn't there.</param>
    /// <param name="change">The change.</param>
    /// <returns>The flag after.</returns>
    public static bool? After(bool? before, FlagChange change)
        => change switch
        {
            FlagChange.Set => true,
            FlagChange.Clear => false,
            FlagChange.Remove => null,
            _ => before
        };
}
