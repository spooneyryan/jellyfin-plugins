namespace Jellyfin.Plugin.TrackNames.History;

/// <summary>
/// What an audit-log entry records, as stored and sent.
/// </summary>
internal static class HistoryKinds
{
    /// <summary>A track was given a name (or a kept name was put back by an undo).</summary>
    public const string Rename = "rename";

    /// <summary>A track's kept name was taken away: the file's own name shows again.</summary>
    public const string Reset = "reset";

    /// <summary>Track Names stopped putting a kept name back: the file changed so that it may no longer fit its track.</summary>
    public const string Stale = "stale";

    /// <summary>Track Names let a kept name go: the file now gives the track that very name itself.</summary>
    public const string Dropped = "dropped";

    /// <summary>An item was marked "Not a commentary".</summary>
    public const string Dismiss = "dismiss";

    /// <summary>An item's "Not a commentary" was taken back.</summary>
    public const string Undismiss = "undismiss";

    /// <summary>A write into a file failed or was cut off, and Track Names put the file back as it was.</summary>
    public const string Restored = "restored";

    /// <summary>A write into a file failed and its backup couldn't be put back: the backup is kept (the job needs
    /// attention).</summary>
    public const string RestoreFailed = "restore-failed";

    /// <summary>An administrator kept a file as it was after a write that couldn't be put back: its backup was
    /// discarded.</summary>
    public const string BackupDiscarded = "backup-discarded";
}
