using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// What writing a name into the item's file (the <c>file</c> target, Part 2) could do now, for the rename dialog: read
/// only, nothing is written. The writers check everything again when they run.
/// </summary>
public sealed class TrackNamesFileWriteDto
{
    /// <summary>
    /// Gets or sets the file's container: <c>mkv</c>, <c>mp4</c>, <c>m4v</c>, or <c>other</c> (no name can be written).
    /// </summary>
    public string Container { get; set; } = "other";

    /// <summary>
    /// Gets or sets a value indicating whether nothing rules a write out now (no <see cref="Refusals"/>).
    /// </summary>
    public bool Available { get; set; }

    /// <summary>
    /// Gets or sets MKVToolNix as found, for an MKV file.
    /// </summary>
    public TrackNamesMkvToolNixDto? MkvToolNix { get; set; }

    /// <summary>
    /// Gets or sets the file's size in bytes, for an MP4 or M4V file: a write copies the whole file beside it.
    /// </summary>
    public long? SizeBytes { get; set; }

    /// <summary>
    /// Gets or sets the free space of the file's drive in bytes, for an MP4 or M4V file.
    /// </summary>
    public long? FreeBytes { get; set; }

    /// <summary>
    /// Gets or sets the free space a write needs on the file's drive in bytes, for an MP4 or M4V file: the file's size,
    /// 1 % more and 1 GiB to spare.
    /// </summary>
    public long? NeededBytes { get; set; }

    /// <summary>
    /// Gets or sets how long a write into the MP4 or M4V file should take at least, in seconds (the file read through,
    /// the copy and its read, at 200 MB/s).
    /// </summary>
    public long? EstimateLowSeconds { get; set; }

    /// <summary>
    /// Gets or sets how long a write into the MP4 or M4V file should take at most, in seconds (at 100 MB/s; a slower
    /// drive takes longer).
    /// </summary>
    public long? EstimateHighSeconds { get; set; }

    /// <summary>
    /// Gets or sets the MP4 or M4V file's encoder tag (<c>©too</c>; empty when it has none; null when not read): a copy
    /// made with ffmpeg says <c>Lavf…</c> there instead, the one change a write makes besides the names.
    /// </summary>
    public string? EncoderTag { get; set; }

    /// <summary>
    /// Gets or sets why a write is ruled out now, the most basic first (the library folder missing before all else).
    /// </summary>
    public IReadOnlyList<TrackNamesFileRefusalDto> Refusals { get; set; } = [];
}
