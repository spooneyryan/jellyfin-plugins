namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// What the MP4 swap's three names hold at one moment.
/// </summary>
/// <param name="Name">The file's own name (the item's path).</param>
/// <param name="Backup">The backup's name, <c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>.</param>
/// <param name="Temp">The copy's name, <c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>.</param>
internal sealed record Mp4Scene(Mp4FileState Name, Mp4FileState Backup, Mp4FileState Temp)
{
    /// <inheritdoc />
    public override string ToString() => "name " + Name + ", .tnbak " + Backup + ", .tntmp " + Temp;
}
