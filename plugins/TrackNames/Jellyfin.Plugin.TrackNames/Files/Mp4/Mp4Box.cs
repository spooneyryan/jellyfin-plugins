namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// One top-level box.
/// </summary>
/// <param name="Type">Its four-character type.</param>
/// <param name="Offset">Where it starts.</param>
/// <param name="Size">Its size, with its header.</param>
/// <param name="HeaderSize">Its header's size (8, or 16 for a 64-bit size).</param>
internal sealed record Mp4Box(string Type, long Offset, long Size, int HeaderSize);
