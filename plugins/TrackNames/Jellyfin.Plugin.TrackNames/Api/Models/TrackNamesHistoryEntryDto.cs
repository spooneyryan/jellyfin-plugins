using System;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One change in the history: a track's name, or an item's "Not a commentary".
/// </summary>
public sealed class TrackNamesHistoryEntryDto
{
    /// <summary>
    /// Gets or sets the entry's id, for <c>POST /TrackNames/History/{entryId}/Undo</c>.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets when the change was made.
    /// </summary>
    public DateTime ChangedUtc { get; set; }

    /// <summary>
    /// Gets or sets the administrator who made it; null for an API key or Track Names itself (<c>system</c>).
    /// </summary>
    public Guid? ChangedBy { get; set; }

    /// <summary>
    /// Gets or sets where it came from: <c>manual</c>, or <c>system</c> for Track Names' own (later also
    /// <c>ai-reviewed</c> and <c>ai-automatic</c>).
    /// </summary>
    public string? Source { get; set; }

    /// <summary>
    /// Gets or sets what changed: <c>rename</c>, <c>reset</c>, <c>stale</c> (a kept name no longer shown: the file
    /// changed), <c>dropped</c> (the file now has the name itself), <c>dismiss</c> or <c>undismiss</c>.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets where a name was changed: <c>jellyfin</c> (later also <c>file</c>); null for a dismissal.
    /// </summary>
    public string? Where { get; set; }

    /// <summary>
    /// Gets or sets the item's id (one version).
    /// </summary>
    public Guid ItemId { get; set; }

    /// <summary>
    /// Gets or sets the item's name then (an episode's with its series').
    /// </summary>
    public string? ItemName { get; set; }

    /// <summary>
    /// Gets or sets the version's name then, as Jellyfin words a movie's versions.
    /// </summary>
    public string? VersionName { get; set; }

    /// <summary>
    /// Gets or sets the file's path then.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets the track's position among the file's own audio tracks, from 1; null for a dismissal.
    /// </summary>
    public int? AudioPosition { get; set; }

    /// <summary>
    /// Gets or sets the name Jellyfin showed before.
    /// </summary>
    public string? OldName { get; set; }

    /// <summary>
    /// Gets or sets the name Jellyfin shows after.
    /// </summary>
    public string? NewName { get; set; }

    /// <summary>
    /// Gets or sets the kept name's kind after the change: <c>commentary</c>, <c>audio-description</c> or
    /// <c>isolated-score</c>.
    /// </summary>
    public string? NameKind { get; set; }

    /// <summary>
    /// Gets or sets more about the change: why a name went stale, say.
    /// </summary>
    public string? Detail { get; set; }

    /// <summary>
    /// Gets or sets the entry this one undid, for an undo.
    /// </summary>
    public Guid? UndoOf { get; set; }

    /// <summary>
    /// Gets or sets the entry that undid this one, once undone.
    /// </summary>
    public Guid? UndoneBy { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Undo can take this change back at all: a rename or reset by an
    /// administrator, or a dismissal, not undone yet. Whether the track still allows it is checked on Undo (a 409 says
    /// why not).
    /// </summary>
    public bool Undoable { get; set; }
}
