using System;
using System.IO;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.TrackNames.Files;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// Linux's list of mounts, read from <c>/proc/self/mountinfo</c>'s text: the mount that holds a path (the longest folder,
/// whole names only, the later of two on one folder), which file systems are the network's, and the kernel's escapes.
/// Synthetic tables, so they run on every system; one test reads the real list on Linux.
/// </summary>
public sealed class MountsTests
{
    // A home server: the system disk, a NAS over NFS and SMB, a folder whose name starts like the NAS's, a mergerfs pool,
    // sshfs and rclone, a USB disk through FUSE, two bind mounts (one of a local folder, one of the NAS's), an automount
    // point mounted (a local disk on top of it) and one not mounted yet, a plain FUSE mount of a WebDAV server and one of a
    // local thing, and a folder with a space in its name. Optional fields: none, one or two.
    private const string Server = """
        22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw,errors=remount-ro
        25 22 0:22 / /proc rw,nosuid,nodev,noexec,relatime shared:12 - proc proc rw
        30 22 0:26 / /tmp rw,nosuid,nodev shared:14 - tmpfs tmpfs rw
        40 22 0:35 / /mnt/nas rw,relatime shared:20 - nfs4 nas.local:/volume1/media rw,vers=4.2,addr=192.168.1.10
        41 22 8:17 / /mnt/nasty rw,relatime shared:21 - ext4 /dev/sdb1 rw
        42 22 0:36 / /mnt/smb rw,relatime shared:22 master:3 - cifs //nas/media rw,vers=3.1.1
        43 22 0:37 / /mnt/my\040films rw,relatime shared:23 - nfs nas:/films rw
        44 22 0:38 / /mnt/pool rw,relatime shared:24 - fuse.mergerfs disk1:disk2 rw,user_id=0,group_id=0
        45 22 0:39 / /mnt/remote rw,nosuid,nodev,relatime shared:25 - fuse.sshfs me@host:/media rw,user_id=1000
        46 22 0:40 / /mnt/usb rw,relatime shared:26 - fuseblk /dev/sdc1 rw,user_id=0
        47 22 8:1 /srv/media /media/bound rw,relatime shared:1 - ext4 /dev/sda1 rw
        48 22 0:35 /volume1/media/movies /media/movies rw,relatime shared:20 - nfs4 nas.local:/volume1/media rw
        49 22 0:41 / /mnt/auto rw,relatime shared:27 - autofs systemd-1 rw,fd=50,pgrp=1,timeout=0
        50 49 8:49 / /mnt/auto rw,relatime shared:28 - ext4 /dev/sdd1 rw
        51 22 0:42 / /mnt/later rw,relatime shared:29 - autofs systemd-1 rw,fd=51
        52 22 0:43 / /mnt/rc rw,relatime - fuse.rclone gdrive: rw,user_id=1000
        53 22 0:44 / /mnt/dav rw,nosuid,nodev,relatime - fuse https://dav.example.com/files rw
        54 22 0:45 / /mnt/plainfuse rw,relatime - fuse somefs rw
        55 22 0:46 / /mnt/smb3 rw,relatime - smb3 //nas/backup rw
        """;

    // Jellyfin in Docker: the overlay root, a volume bound in from the host's NFS mount, and the config from its disk.
    private const string Container = """
        600 550 0:50 / / rw,relatime master:300 - overlay overlay rw,lowerdir=/var/lib/docker/overlay2/l/A:/var/lib/docker/overlay2/l/B
        601 600 0:51 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw
        610 600 0:35 /volume1/media /media rw,relatime master:20 - nfs4 nas:/volume1/media rw
        611 600 8:1 /srv/jellyfin/config /config rw,relatime - ext4 /dev/sda1 rw
        """;

    [Theory]
    [InlineData("/mnt/nas/Movies/Gladiator (2000)/Gladiator (2000).mkv", DriveType.Network)]
    [InlineData("/mnt/nas", DriveType.Network)]
    [InlineData("/mnt/nas/", DriveType.Network)]
    [InlineData("/mnt/nasty/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/na/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/MNT/NAS/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/home/me/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/", DriveType.Fixed)]
    [InlineData("/tmp/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/smb/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/smb3/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/my films/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/my/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/pool/Movies/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/remote/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/usb/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/media/bound/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/media/movies/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/auto/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/later/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/rc/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/dav/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/plainfuse/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt/nasty/../nas/Gladiator.mkv", DriveType.Network)]
    [InlineData("/mnt/nas/../nasty/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/mnt//nas/./Gladiator.mkv", DriveType.Network)]
    [InlineData("/../mnt/nas/Gladiator.mkv", DriveType.Network)]
    [InlineData("mnt/nas/Gladiator.mkv", DriveType.Unknown)]
    [InlineData(@"C:\mnt\nas\Gladiator.mkv", DriveType.Unknown)]
    public void TypeOf_IsTheTypeOfTheMountHoldingThePath(string path, DriveType type)
    {
        Assert.Equal(type, Mounts.TypeOf(path, Mounts.Parse(Server)));
    }

    [Theory]
    [InlineData("/media/Movies/Gladiator.mkv", DriveType.Network)]
    [InlineData("/config/data/tracknames/history.json", DriveType.Fixed)]
    [InlineData("/mediax/Gladiator.mkv", DriveType.Fixed)]
    [InlineData("/tmp/Gladiator.mkv", DriveType.Fixed)]
    public void TypeOf_InDocker_AVolumeIsTheTypeItIsBoundFrom(string path, DriveType type)
    {
        Assert.Equal(type, Mounts.TypeOf(path, Mounts.Parse(Container)));
    }

    [Fact]
    public void TypeOf_WithoutAList_OrOutsideEveryMount_IsUnknown()
    {
        Assert.Equal(DriveType.Unknown, Mounts.TypeOf("/mnt/nas/a.mkv", null));
        Assert.Equal(DriveType.Unknown, Mounts.TypeOf("/mnt/nas/a.mkv", []));

        // No root in the list (a list cut short): a path no mount holds can't be told.
        var withoutRoot = Mounts.Parse("40 22 0:35 / /mnt/nas rw - nfs4 nas:/media rw\n41 22 8:17 / /srv rw - ext4 /dev/sdb1 rw");
        Assert.Equal(DriveType.Network, Mounts.TypeOf("/mnt/nas/a.mkv", withoutRoot));
        Assert.Equal(DriveType.Fixed, Mounts.TypeOf("/srv/a.mkv", withoutRoot));
        Assert.Equal(DriveType.Unknown, Mounts.TypeOf("/home/a.mkv", withoutRoot));
    }

    [Fact]
    public void Containing_TheLaterOfTwoMountsOnOneFolder_HidesTheOther()
    {
        var local = new Mount("/data", "ext4", "/dev/sdb1");
        var nas = new Mount("/data", "nfs", "nas:/data");
        var root = new Mount("/", "ext4", "/dev/sda1");

        Assert.Same(local, Mounts.Containing("/data/a.mkv", [root, nas, local]));
        Assert.Same(nas, Mounts.Containing("/data/a.mkv", [root, local, nas]));
        Assert.Same(root, Mounts.Containing("/database/a.mkv", [root, local, nas]));
        Assert.Same(nas, Mounts.Containing("/data/a.mkv", [nas, root]));
        Assert.Null(Mounts.Containing("/data/a.mkv", []));
    }

    [Theory]
    [InlineData("nfs", true)]
    [InlineData("NFS4", true)]
    [InlineData("cifs", true)]
    [InlineData("smb3", true)]
    [InlineData("9p", true)]
    [InlineData("ceph", true)]
    [InlineData("glusterfs", true)]
    [InlineData("autofs", true)]
    [InlineData("fuse.sshfs", true)]
    [InlineData("fuse.rclone", true)]
    [InlineData("fuse.s3fs", true)]
    [InlineData("fuse3.sshfs", true)]
    [InlineData("ext4", false)]
    [InlineData("xfs", false)]
    [InlineData("btrfs", false)]
    [InlineData("zfs", false)]
    [InlineData("tmpfs", false)]
    [InlineData("overlay", false)]
    [InlineData("fuseblk", false)]
    [InlineData("fuse.mergerfs", false)]
    [InlineData("fuse.sshfsx", false)]
    [InlineData("nfsd", false)]
    [InlineData("", false)]
    public void IsNetworkFileSystem_ByItsType(string type, bool network)
    {
        Assert.Equal(network, Mounts.IsNetworkFileSystem(type));
    }

    [Theory]
    [InlineData("fuse", "user@host:/media", true)]
    [InlineData("fuse", "sshfs#user@host:/media", true)]
    [InlineData("fuse", "https://dav.example.com/", true)]
    [InlineData("fuse.something", "http://host/share", true)]
    [InlineData("fuse", "somefs", false)]
    [InlineData("fuse.mergerfs", "/mnt/disk1:/mnt/disk2", false)]
    [InlineData("fuseblk", "user@host", false)]
    [InlineData("ext4", "user@host:/x", false)]
    public void IsNetwork_AFuseMountOfAnotherType_ByItsSource(string type, string source, bool network)
    {
        Assert.Equal(network, Mounts.IsNetwork(new Mount("/mnt/x", type, source)));
    }

    [Fact]
    public void Parse_ReadsTheFolderTypeAndSource_WithTheKernelsEscapes_AndSkipsWhatDoesntRead()
    {
        var mounts = Mounts.Parse(
            "36 35 98:0 / /mnt/a\\040b\\011c\\134d rw,noatime master:1 - nfs server:/ex\\040port rw\r\n"
            + "\n"
            + "garbage\n"
            + "37 35 98:0 / /mnt/nosep rw,noatime master:1 ext3 /dev/root rw\n"
            + "38 35 98:0 / relative rw - ext4 /dev/sdb1 rw\n"
            + "39 35 98:0 / /mnt/x\\04 rw - ext4 /dev/sdb2 rw\n"
            + "40 35 98:0 / /mnt/y rw - ext4 /dev/sdb3 rw");

        Assert.Equal(
            [new Mount("/mnt/a b\tc\\d", "nfs", "server:/ex port"), new Mount("/mnt/x\\04", "ext4", "/dev/sdb2"), new Mount("/mnt/y", "ext4", "/dev/sdb3")],
            mounts);
        Assert.Equal(DriveType.Network, Mounts.TypeOf("/mnt/a b\tc\\d/film.mkv", mounts));
    }

    [Theory]
    [InlineData("/a/b/c", "/a/b/c")]
    [InlineData("/a//b/./c/", "/a/b/c")]
    [InlineData("/a/b/../c", "/a/c")]
    [InlineData("/../../a", "/a")]
    [InlineData("/", "/")]
    [InlineData("//", "/")]
    public void Normalize_TakesOutDotsAndDoubledSlashes_ByName(string path, string normal)
    {
        Assert.Equal(normal, Mounts.Normalize(path));
    }

    [Fact]
    public void Read_AFileThatIsntThere_OrListsNothing_IsNoList()
    {
        using var temp = new TempDirectory();
        Assert.Null(Mounts.Read(temp.Combine("gone")));
        File.WriteAllText(temp.Combine("empty"), string.Empty);
        Assert.Null(Mounts.Read(temp.Combine("empty")));
        File.WriteAllText(temp.Combine("mountinfo"), Server);
        Assert.Equal(19, Mounts.Read(temp.Combine("mountinfo"))!.Count);
    }

    // The real list: on Linux it is there and holds /, and the temporary folder is on a mount it names. On Windows a
    // drive's type is Windows' answer, as before.
    [Fact]
    public void DriveTypeOf_ReadsTheSystemsOwnAnswer()
    {
        if (OperatingSystem.IsLinux())
        {
            var mounts = Mounts.Read();
            Assert.NotNull(mounts);
            Assert.Contains(mounts, m => m.MountPoint == "/");
            Assert.NotEqual(DriveType.Unknown, Mounts.DriveTypeOf(Path.GetTempPath()));
        }
        else if (OperatingSystem.IsWindows())
        {
            Assert.Equal(DriveType.Fixed, Mounts.DriveTypeOf(Path.GetPathRoot(Environment.SystemDirectory)!));
            Assert.Equal(DriveType.Unknown, Mounts.DriveTypeOf("not a drive"));
        }
        else
        {
            Assert.Skip("Windows and Linux only.");
        }
    }
}
