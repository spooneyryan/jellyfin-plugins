using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.TrackNames;

/// <summary>
/// Keeps the MP4 writer's own files out of Jellyfin's library: the copy (<c>&lt;stem&gt;.tntmp-&lt;job&gt;.mp4</c>, a video by
/// its extension) and the original kept beside it while the copy is checked (<c>&lt;stem&gt;.mp4.tnbak-&lt;job&gt;</c>),
/// and the names before 0.12.16 (<c>&lt;stem&gt;.tntmp.mp4</c>, <c>&lt;stem&gt;.tnbak</c>). A library scan
/// or the library watcher that runs while a copy is made, or in the moment of the swap, never adds them as items.
/// Jellyfin finds this rule itself (<c>IResolverIgnoreRule</c>) in the plugin's assembly.
/// </summary>
public sealed class TrackNamesIgnoreRule : IResolverIgnoreRule
{
    /// <inheritdoc />
    public bool ShouldIgnore(FileSystemMetadata fileInfo, BaseItem? parent)
        => fileInfo is not null && !fileInfo.IsDirectory && Files.Mp4.Mp4Swap.IsOwnName(fileInfo.FullName ?? fileInfo.Name);
}
