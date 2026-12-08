using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Tells Jellyfin's library monitor to ignore a file while Track Names writes it, after Library Maintenance's
/// <c>WatcherSuppression</c> and <c>WatcherRegistry</c> (copied: the kit doesn't share them, and
/// Library Maintenance's move is on its own branch): <c>ReportFileSystemChangeBeginning(path)</c> before the first write,
/// <c>ReportFileSystemChangeComplete(path, false)</c> after the last. Only the file itself is registered, never its folder
/// or a library folder: a registered path silences itself, everything below it and its direct parent
/// (<c>LibraryMonitor.ReportFileSystemChanged</c>, 12.4), so registering a folder would silence the user's own changes.
/// </summary>
/// <remarks>
/// <para>Jellyfin's ignore list has no count: <c>Beginning</c> sets a key, and <c>Complete</c> waits 45 s and then removes
/// it whoever registered it since (<c>LibraryMonitor.cs</c>, 12.4, an <c>async void</c>). So scopes on one path are
/// counted here: <c>Beginning</c> when the count goes from 0 to 1, <c>Complete</c> when it goes back to 0.</para>
/// <para>Unlike Library Maintenance's move, a write doesn't wait for an earlier <c>Complete</c>'s removal to pass: a
/// write is over in a fraction of a second (its file events with it), and an event that slipped through would only make
/// the monitor refresh the same item a minute later, which the job asks for anyway. An undo right after a write would
/// otherwise wait 55 s.</para>
/// </remarks>
internal sealed class WatcherScopes
{
    private readonly Func<ILibraryMonitor?> _monitor;
    private readonly Dictionary<string, int> _paths = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="WatcherScopes"/> class.
    /// </summary>
    /// <param name="monitor">Gets Jellyfin's library monitor; none in some tests (nothing is registered then).</param>
    public WatcherScopes(Func<ILibraryMonitor?> monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        _monitor = monitor;
    }

    /// <summary>
    /// Opens a scope for one file: the monitor ignores it until the scope is disposed (and 45 s after).
    /// </summary>
    /// <param name="path">The file's full path, as Jellyfin keeps it (the item's path).</param>
    /// <returns>The scope.</returns>
    public IDisposable Open(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (_lock)
        {
            var count = _paths.TryGetValue(path, out var c) ? c : 0;
            if (count == 0)
            {
                _monitor()?.ReportFileSystemChangeBeginning(path);
            }

            _paths[path] = count + 1;
        }

        return new Scope(this, path);
    }

    /// <summary>
    /// Gets how many scopes hold a path (Diagnostics' and the tests' view).
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The count.</returns>
    public int CountOf(string path)
    {
        lock (_lock)
        {
            return _paths.TryGetValue(path, out var c) ? c : 0;
        }
    }

    private void Close(string path)
    {
        lock (_lock)
        {
            if (!_paths.TryGetValue(path, out var count))
            {
                return;
            }

            if (count > 1)
            {
                _paths[path] = count - 1;
                return;
            }

            _paths.Remove(path);
            _monitor()?.ReportFileSystemChangeComplete(path, false);
        }
    }

    private sealed class Scope(WatcherScopes owner, string path) : IDisposable
    {
        private int _closed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                owner.Close(path);
            }
        }
    }
}
