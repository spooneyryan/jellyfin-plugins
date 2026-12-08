namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// What a byte backup holds (<see cref="MkvBackup"/>): the file's length, the head (bytes 0 to <see cref="Head"/>) and the
/// tail (from <see cref="TailStart"/> to the end), with their SHA-256 hashes, and the hashes of the two samples of the
/// clusters a restore checks first.
/// </summary>
internal sealed record MkvBackupInfo
{
    /// <summary>Gets the file's length when backed up.</summary>
    public long Length { get; init; }

    /// <summary>Gets the head's length: the first Cluster's offset.</summary>
    public long Head { get; init; }

    /// <summary>Gets where the tail starts.</summary>
    public long TailStart { get; init; }

    /// <summary>Gets the head's SHA-256, in lower-case hex.</summary>
    public string HeadSha256 { get; init; } = string.Empty;

    /// <summary>Gets the tail's SHA-256, in lower-case hex.</summary>
    public string TailSha256 { get; init; } = string.Empty;

    /// <summary>Gets the SHA-256 of the 64 KiB right after the head; null when there are no clusters between.</summary>
    public string? GuardStartSha256 { get; init; }

    /// <summary>Gets the SHA-256 of the 64 KiB right before the tail; null when there are no clusters between.</summary>
    public string? GuardEndSha256 { get; init; }
}
