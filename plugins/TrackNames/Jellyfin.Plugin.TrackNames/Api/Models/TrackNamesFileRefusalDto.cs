namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// One reason a name can't be written into a file now.
/// </summary>
public sealed class TrackNamesFileRefusalDto
{
    /// <summary>
    /// Gets or sets the stable code: <c>UnsupportedContainer</c>, <c>Shortcut</c>, <c>DiscFolder</c>,
    /// <c>NotFullPath</c>, <c>DevicePath</c>, <c>NetworkPath</c>, <c>NotInLibraryFolder</c>, <c>LibraryFolderMissing</c>,
    /// <c>Link</c>, <c>FileMissing</c>, <c>ReadOnly</c>, <c>Playing</c>, <c>Transcoding</c>, <c>NoMkvToolNix</c>,
    /// <c>NotEnoughSpace</c>, <c>HardLinked</c>, <c>InUse</c>, <c>Checking</c>, <c>CheckFailed</c>; and from a file job:
    /// <c>JobRunning</c>, <c>ItemChanged</c>, <c>NotMatroska</c>, <c>TracksDiffer</c>, <c>TitleTag</c>, <c>Backup</c>,
    /// <c>ProbeFailed</c>, <c>TrackChanged</c>, <c>RenamedSince</c>; for an MP4 also <c>NoFfmpeg</c>,
    /// <c>LeftoverFiles</c>, <c>FileChanged</c>, <c>DataTrack</c>, <c>Mp4Layout</c> or <c>UnsupportedStream</c> (<c>Mp4NotYet</c> only on
    /// jobs before 0.12.15).
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the reason in words, for the dialog.
    /// </summary>
    public string Text { get; set; } = string.Empty;
}
