namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One chapter of an MP4 file.
/// </summary>
/// <param name="Start">Its start, in seconds.</param>
/// <param name="Title">Its title.</param>
internal sealed record Mp4Chapter(double Start, string? Title);
