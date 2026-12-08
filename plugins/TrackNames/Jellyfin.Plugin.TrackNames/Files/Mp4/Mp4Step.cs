namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One step of the MP4 swap or of putting it right (<see cref="Mp4Swap.Next"/>). Each is one rename or one delete, so a
/// stop between two leaves the files in a state the next look at them reads again.
/// </summary>
internal enum Mp4Step
{
    /// <summary>The original moves to <c>.tnbak</c> and the copy to the file's name (Windows' <c>ReplaceFile</c>; on
    /// Linux a second link of the original as <c>.tnbak</c>, then the copy renamed over the name, so the name never goes
    /// missing).</summary>
    Swap,

    /// <summary>The copy (<c>.tntmp</c>) is renamed to the missing name.</summary>
    TempToName,

    /// <summary>The backup (<c>.tnbak</c>) is renamed to the missing name.</summary>
    BackupToName,

    /// <summary>The backup (the original) is renamed over the copy under the name, in one rename that replaces it, so the
    /// name is never without a file: a copy that didn't check out after the swap is undone.</summary>
    BackupOverName,

    /// <summary>The file under the name is deleted: only a copy that didn't check out after the swap, while the original
    /// is safe as <c>.tntmp</c> (a state no step of the swap leaves, only another program).</summary>
    DeleteName,

    /// <summary><c>.tntmp</c> is deleted: the original or the copy is safe under the name.</summary>
    DeleteTemp,

    /// <summary><c>.tnbak</c> is deleted: the original or the copy is safe under the name.</summary>
    DeleteBackup
}
