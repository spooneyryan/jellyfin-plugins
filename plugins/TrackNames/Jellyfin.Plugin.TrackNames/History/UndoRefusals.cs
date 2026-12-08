using System;
using System.Globalization;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// Why an undo is refused: a 409 whose <c>code</c> is one of these, and whose message says what changed.
/// </summary>
internal static class UndoRefusals
{
    /// <summary>The entry is not one Undo takes back: Track Names' own change, or a "Not a commentary" taken back.</summary>
    public const string NotUndoable = "NotUndoable";

    /// <summary>The entry was undone already.</summary>
    public const string AlreadyUndone = "AlreadyUndone";

    /// <summary>The change was written into the file, which can't be undone yet.</summary>
    public const string FileNotAvailable = "FileNotAvailable";

    /// <summary>The item isn't in the library any more.</summary>
    public const string NotInLibrary = "NotInLibrary";

    /// <summary>The track was given another name since.</summary>
    public const string RenamedSince = "RenamedSince";

    /// <summary>The track's kept name was reset since.</summary>
    public const string ResetSince = "ResetSince";

    /// <summary>The track's kept name went stale since: the file changed.</summary>
    public const string Stale = "Stale";

    /// <summary>The track at the position isn't the track that was named: the file was replaced or remuxed.</summary>
    public const string TrackChanged = "TrackChanged";

    /// <summary>The file gives the track another name of its own now.</summary>
    public const string FileTitleChanged = "FileTitleChanged";

    /// <summary>The item's "Not a commentary" was taken back, or given again, since.</summary>
    public const string DismissalChanged = "DismissalChanged";

    /// <summary>
    /// Gets the 409 of a refusal.
    /// </summary>
    /// <param name="code">One of the codes.</param>
    /// <param name="message">What changed, for the user.</param>
    /// <returns>The exception.</returns>
    public static PluginException Refuse(string code, string message) => new(PluginErrorKind.Conflict, message) { Code = code };

    /// <summary>
    /// Checks that a track's kept name is still the one a change left (<see cref="HistoryEntry.After"/>): no rename or
    /// reset since, and not gone stale.
    /// </summary>
    /// <param name="entry">The change.</param>
    /// <param name="kept">The track's kept name now; null for none.</param>
    /// <returns>Null, or the refusal.</returns>
    public static PluginException? Check(HistoryEntry entry, OverrideTrackRecord? kept)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var position = entry.AudioPosition ?? 0;
        var after = entry.After;
        if (after is null)
        {
            return kept is null
                ? null
                : Refuse(RenamedSince, Say($"Track {position} was named again since: Jellyfin keeps \"{kept.Name}\" for it now. Undo that change first."));
        }

        if (kept is null)
        {
            return Refuse(ResetSince, Say($"Track {position}'s name was reset since, so there is no change to take back."));
        }

        if (!kept.SameNaming(after))
        {
            return Refuse(RenamedSince, Say($"Track {position} was named again since: Jellyfin keeps \"{kept.Name}\" for it now. Undo that change first."));
        }

        if (kept.State == OverrideState.Stale && after.State != OverrideState.Stale)
        {
            return Refuse(Stale, Say($"Track {position}'s name is no longer shown: the file changed since ({kept.StaleReason}{(string.IsNullOrEmpty(kept.StaleDetail) ? string.Empty : ": " + kept.StaleDetail)}). Rename or reset the track instead."));
        }

        return null;
    }

    /// <summary>
    /// Checks that the track at the change's position is the track that was changed: the same fingerprint, and the same
    /// name in the file.
    /// </summary>
    /// <param name="entry">The change.</param>
    /// <param name="current">The track's fingerprint now.</param>
    /// <returns>Null, or the refusal.</returns>
    public static PluginException? CheckTrack(HistoryEntry entry, TrackFingerprint current)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(current);
        if (entry.Fingerprint is not { } then)
        {
            return null;
        }

        var position = entry.AudioPosition ?? 0;
        return TrackFingerprint.Match(then, current) switch
        {
            TrackMatch.Same => null,
            TrackMatch.SameTrackNewTitle => Refuse(
                FileTitleChanged,
                Say($"The file names track {position} \"{current.FileTitle}\" now, not \"{then.FileTitle}\": it was changed since. Nothing was changed.")),
            _ => Refuse(
                TrackChanged,
                Say($"Track {position} isn't the track that was named any more (it differs in {string.Join(", ", TrackFingerprint.Differences(then, current))}): the file was replaced or remuxed since. Nothing was changed."))
        };
    }

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
