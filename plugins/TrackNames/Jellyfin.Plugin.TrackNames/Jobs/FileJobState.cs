namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Where a file job is. A job goes Queued, Checking, Writing (the backup is taken first), Verifying, (for an MP4,
/// Swapping,) then Recording, Refreshing and Done; a refusal ends it Failed from Checking with the file untouched; a write that doesn't check out
/// goes Restoring, then Failed (put back) or NeedsAttention (it couldn't be put back; the backup stays until it is put
/// back at a later try or an administrator discards it).
/// </summary>
internal enum FileJobState
{
    /// <summary>Waiting for the jobs before it.</summary>
    Queued,

    /// <summary>The guards, the tracks (<c>mkvmerge -J</c>, ffprobe) and the names are checked, and an MP4 is read through
    /// once (ffmpeg); nothing is written yet.</summary>
    Checking,

    /// <summary>The backup is taken and mkvpropedit runs; for an MP4, ffmpeg copies the file with the new names.</summary>
    Writing,

    /// <summary>The file is read again (<c>mkvmerge -J</c>, ffprobe) to check the write; for an MP4, the copy is
    /// checked against the original (its headers, then every packet read as the original's were).</summary>
    Verifying,

    /// <summary>An MP4's checked copy is swapped in: the original renamed to <c>.tnbak</c>, the copy to the file's name,
    /// checked there, then <c>.tnbak</c> deleted. A restart finishes or undoes it from what the three names hold.</summary>
    Swapping,

    /// <summary>The write didn't check out; the backup is written back.</summary>
    Restoring,

    /// <summary>The write checked out; the names kept in Jellyfin and the history are brought up to date.</summary>
    Recording,

    /// <summary>Jellyfin's records get the new names: the stored streams' titles and the item's file time and size (no
    /// refresh).</summary>
    Refreshing,

    /// <summary>Ended: the names are in the file (or nothing needed writing).</summary>
    Done,

    /// <summary>Ended: refused or failed; the file is as it was.</summary>
    Failed,

    /// <summary>Ended, but not settled: the write failed and the file couldn't be put back (the backup is kept in the
    /// job's folder, and no other write goes into the file meanwhile), or the names are in the file and recording them
    /// failed. Tried again once at each start; an administrator settles it from the History tab.</summary>
    NeedsAttention
}
