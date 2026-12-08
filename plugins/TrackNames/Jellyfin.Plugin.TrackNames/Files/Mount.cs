namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// A mount, as the list of mounts gives it.
/// </summary>
/// <param name="MountPoint">The folder it is mounted on.</param>
/// <param name="FileSystem">The file system's type, such as <c>ext4</c>, <c>nfs4</c> or <c>fuse.sshfs</c>.</param>
/// <param name="Source">What is mounted: a device, a share (<c>server:/export</c>, <c>//server/share</c>), or a name.</param>
internal sealed record Mount(string MountPoint, string FileSystem, string Source);
