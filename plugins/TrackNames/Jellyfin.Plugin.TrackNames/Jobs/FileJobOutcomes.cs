namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// How a file job ended, as stored and sent (its <c>Outcome</c>).
/// </summary>
internal static class FileJobOutcomes
{
    /// <summary>The names are in the file, and Jellyfin shows them.</summary>
    public const string Written = "Written";

    /// <summary>The names are in the file; Jellyfin's records couldn't be updated, so it shows them after its next refresh
    /// of the item.</summary>
    public const string WrittenNotShownYet = "WrittenNotShownYet";

    /// <summary>The file already had the names: nothing was written.</summary>
    public const string NoChange = "NoChange";

    /// <summary>A guard or a check refused the write (<c>Refusals</c>); the file wasn't touched.</summary>
    public const string Refused = "Refused";

    /// <summary>The write failed or didn't check out, and the file was put back as it was.</summary>
    public const string Restored = "Restored";

    /// <summary>The write failed and the file couldn't be put back; the backup is kept.</summary>
    public const string RestoreFailed = "RestoreFailed";

    /// <summary>Jellyfin stopped before the job started; nothing was written.</summary>
    public const string Interrupted = "Interrupted";

    /// <summary>The job failed unexpectedly: before mkvpropedit ran, the file wasn't written (an error once the backup is
    /// taken goes through the restore instead, ending <see cref="Restored"/> or <see cref="RestoreFailed"/>); after the
    /// write checked out, the names are in the file and the job needs attention until the write is recorded.</summary>
    public const string Error = "Error";

    /// <summary>An administrator kept the file as it was after a write that couldn't be put back, and the backup was
    /// discarded.</summary>
    public const string BackupDiscarded = "BackupDiscarded";

    /// <summary>The names were written into the file and checked, but by the time the write was recorded (at a later
    /// start) the file had changed again, by a later write or another program: the write is in the history, and
    /// Jellyfin's records were left as they are.</summary>
    public const string Superseded = "Superseded";
}
