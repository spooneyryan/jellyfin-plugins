using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// Keeps the plugin from changing a file or a folder for a test, the way each system can. On Windows a file held open
/// without write or delete sharing does it, as another program holding it would. Linux doesn't stop anyone for an open
/// file (its locks are advisory, and an open file can be deleted), so there the write permission is taken away instead:
/// the file's for a write into it, the folder's for deleting its files (which also keeps new files out of it). Root
/// ignores permissions, so a test that needs this is skipped when it runs as root (a GitHub runner doesn't): it calls
/// <see cref="SkipUnlessTheyHold"/> first, outside any callback the plugin runs.
/// </summary>
internal static class Blocks
{
    /// <summary>
    /// Keeps writers out of a file while readers may open it: on Windows held open for writing, sharing reads only;
    /// elsewhere made read-only by its permissions.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>What lets the file go again.</returns>
    public static IDisposable Writes(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        }

        return new Permissions(path, UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
    }

    /// <summary>
    /// Keeps some files of a folder from being deleted: on Windows each held open without delete sharing; elsewhere the
    /// folder made read-only by its permissions (so no file in it can be deleted, renamed or created).
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="files">The files' names in it.</param>
    /// <returns>What lets them go again.</returns>
    public static IDisposable Deletes(string folder, params string[] files)
    {
        if (OperatingSystem.IsWindows())
        {
            var held = new List<IDisposable>();
            foreach (var file in files)
            {
                held.Add(new FileStream(Path.Combine(folder, file), FileMode.Open, FileAccess.Read, FileShare.Read));
            }

            return new All(held);
        }

        return new Permissions(folder, UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
    }

    /// <summary>
    /// Skips the test where the blocks can't hold: run as root on Linux, which writes and deletes whatever the permissions
    /// say.
    /// </summary>
    public static void SkipUnlessTheyHold()
        => Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "Runs as root, which writes and deletes whatever the permissions say.");

    // A file's or folder's permissions less some, given back when disposed.
    [UnsupportedOSPlatform("windows")]
    private sealed class Permissions : IDisposable
    {
        private readonly FileSystemInfo _entry;
        private readonly UnixFileMode _mode;
        private bool _disposed;

        public Permissions(string path, UnixFileMode taken)
        {
            _entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            _mode = _entry.UnixFileMode;
            _entry.UnixFileMode = _mode & ~taken;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _entry.UnixFileMode = _mode;
            }
        }
    }

    private sealed class All(List<IDisposable> held) : IDisposable
    {
        public void Dispose()
        {
            foreach (var one in held)
            {
                one.Dispose();
            }

            held.Clear();
        }
    }
}
