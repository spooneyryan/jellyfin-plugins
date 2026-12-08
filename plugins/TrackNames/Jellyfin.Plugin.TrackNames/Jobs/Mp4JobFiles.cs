using System.Collections.Generic;
using Jellyfin.Plugin.TrackNames.Files.Mp4;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// An MP4 job's files and what the swap and its recovery go by, saved with the job before the copy starts (its
/// <see cref="FileJobState.Writing"/> state) and again before the swap (<see cref="FileJobState.Swapping"/>, with the
/// checked copy's fingerprint).
/// </summary>
internal sealed record Mp4JobFiles
{
    /// <summary>Gets the copy's path (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>; <c>&lt;stem&gt;.tntmp.mp4</c> for a job
    /// saved before 0.12.16).</summary>
    public string TempPath { get; init; } = string.Empty;

    /// <summary>Gets the backup's path (<c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>; <c>&lt;stem&gt;.tnbak</c> for a job
    /// saved before 0.12.16).</summary>
    public string BackupPath { get; init; } = string.Empty;

    /// <summary>Gets the original's size.</summary>
    public long Size { get; init; }

    /// <summary>Gets a value indicating whether the original's index came before its media data, so the copy's does
    /// too (<c>-movflags +faststart</c>).</summary>
    public bool FastStart { get; init; }

    /// <summary>Gets the original's fingerprint (<see cref="Mp4Layout.Fingerprint"/>).</summary>
    public string OriginalFingerprint { get; init; } = string.Empty;

    /// <summary>Gets the checked copy's fingerprint, once it checked out (saved with the Swapping state).</summary>
    public string? CopyFingerprint { get; init; }

    /// <summary>Gets the checked copy's size.</summary>
    public long? CopySize { get; init; }

    /// <summary>Gets the original as ffprobe read it before the copy: the check after the swap (also at a restart)
    /// compares the file under the name with it.</summary>
    public Mp4Probe? Original { get; init; }

    /// <summary>Gets the original's boxes (<see cref="Mp4Inventory"/>): the copy must have them all, before the swap and
    /// at the check after it (also at a restart). Empty for a job saved before 0.12.16.</summary>
    public IReadOnlyList<string> OriginalBoxes { get; init; } = [];

    /// <summary>Gets the original's attributes, which the copy takes.</summary>
    public Mp4Attributes? Attributes { get; init; }

    /// <summary>Gets what of the original's attributes the copy couldn't take, in words.</summary>
    public IReadOnlyList<string> NotKept { get; init; } = [];

    /// <summary>Gets the original's encoder tag (<c>©too</c>; null when it had none).</summary>
    public string? EncoderBefore { get; init; }

    /// <summary>Gets the checked copy's encoder tag: ffmpeg's muxer writes its own (<c>Lavf…</c>), the one known change
    /// besides the names (null before the copy checked out, and for a job saved before 0.12.17).</summary>
    public string? EncoderAfter { get; init; }

    /// <summary>
    /// Gets the swap over these files.
    /// </summary>
    /// <param name="path">The file's own path.</param>
    /// <returns>The swap.</returns>
    public Mp4Swap SwapFor(string path)
        => new(path, OriginalFingerprint, CopyFingerprint, Size, CopySize, TempPath, BackupPath) { Attributes = Attributes };
}
