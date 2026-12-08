namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Why a name can't be written into a file now, as stored and sent: a refusal's <c>Code</c>.
/// </summary>
internal static class FileRefusals
{
    /// <summary>Not an MKV, MP4 or M4V file.</summary>
    public const string UnsupportedContainer = "UnsupportedContainer";

    /// <summary>A <c>.strm</c> file or another shortcut.</summary>
    public const string Shortcut = "Shortcut";

    /// <summary>A Blu-ray or DVD folder, or a disc image: not one file.</summary>
    public const string DiscFolder = "DiscFolder";

    /// <summary>The path isn't a full local path.</summary>
    public const string NotFullPath = "NotFullPath";

    /// <summary>A device or NT path (<c>\?\</c>, <c>\.\</c>, <c>\??\</c>).</summary>
    public const string DevicePath = "DevicePath";

    /// <summary>A network share or a mapped network drive.</summary>
    public const string NetworkPath = "NetworkPath";

    /// <summary>The file is under no library folder.</summary>
    public const string NotInLibraryFolder = "NotInLibraryFolder";

    /// <summary>The library folder isn't there: its drive isn't mounted, say.</summary>
    public const string LibraryFolderMissing = "LibraryFolderMissing";

    /// <summary>The file, or a folder from the library folder down to it, is a link (a junction or symbolic link).</summary>
    public const string Link = "Link";

    /// <summary>The file isn't there.</summary>
    public const string FileMissing = "FileMissing";

    /// <summary>The file is read-only.</summary>
    public const string ReadOnly = "ReadOnly";

    /// <summary>A playback session is playing the item.</summary>
    public const string Playing = "Playing";

    /// <summary>Jellyfin is transcoding the item for a playback session.</summary>
    public const string Transcoding = "Transcoding";

    /// <summary>An MKV file, and MKVToolNix wasn't found.</summary>
    public const string NoMkvToolNix = "NoMkvToolNix";

    /// <summary>An MP4 file, and its drive hasn't the free space for a copy of it.</summary>
    public const string NotEnoughSpace = "NotEnoughSpace";

    /// <summary>The file has more than one hard link: writing it would change the other names' file too.</summary>
    public const string HardLinked = "HardLinked";

    /// <summary>Another program has the file open (it can't be opened alone).</summary>
    public const string InUse = "InUse";

    /// <summary>MKVToolNix's version is still being asked.</summary>
    public const string Checking = "Checking";

    /// <summary>The check itself failed unexpectedly.</summary>
    public const string CheckFailed = "CheckFailed";

    /// <summary>An MP4 or M4V file: writing into one came in a later version (0.12.15). Kept for jobs an earlier version
    /// refused.</summary>
    public const string Mp4NotYet = "Mp4NotYet";

    /// <summary>A copy or backup of an MP4 file is beside it already, under any job's name
    /// (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>, <c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>) or the names before 0.12.16
    /// (<c>&lt;stem&gt;.tntmp.mp4</c>, <c>&lt;stem&gt;.tnbak</c>).</summary>
    public const string LeftoverFiles = "LeftoverFiles";

    /// <summary>An MP4 file, and Jellyfin's ffmpeg or ffprobe isn't known.</summary>
    public const string NoFfmpeg = "NoFfmpeg";

    /// <summary>A write into the item's file is queued or running already.</summary>
    public const string JobRunning = "JobRunning";

    /// <summary>An earlier write into the file failed and its backup is kept until an administrator settles the job
    /// (or a later start puts it back).</summary>
    public const string NeedsAttention = "NeedsAttention";

    /// <summary>The item is no longer in the library, or its file moved since the job was asked for.</summary>
    public const string ItemChanged = "ItemChanged";

    /// <summary>The file's layout isn't one Track Names backs up (or the backup couldn't be written).</summary>
    public const string Backup = "Backup";

    /// <summary>Jellyfin's ffprobe couldn't read the file before the write.</summary>
    public const string ProbeFailed = "ProbeFailed";

    /// <summary>An undo: the track the write named isn't in the file any more (its UID).</summary>
    public const string TrackChanged = "TrackChanged";

    /// <summary>The file changed while Track Names was reading or copying it (another program wrote to it).</summary>
    public const string FileChanged = "FileChanged";

    /// <summary>An undo: the track was renamed since (in the file or in Jellyfin).</summary>
    public const string RenamedSince = "RenamedSince";
}
