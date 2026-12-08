using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Shows a checked write in Jellyfin's records without a refresh. A refresh would see the file's new time and prune the
/// item's extracted data (trickplay, chapter images, keyframes, media segments, subtitles), and a full one would run
/// every metadata provider and saver too: too much for one track's name. Instead it does the two things listed in the
/// remarks.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><description>The stored audio streams get the titles the checked file has (or the name kept in Jellyfin again,
/// for an undo), written through Jellyfin's own repository past the decorator, as a reset writes them.</description></item>
/// <item><description>The item's <c>DateModified</c> and <c>Size</c> take the file's new time and size, saved with
/// <c>ItemUpdateType.None</c> (no metadata saver runs). Jellyfin 12.4 tells a changed file only by
/// <c>BaseItemExtensions.HasChanged</c>: <c>DateModified</c> against the file's last-write time, more than a second
/// apart. That is what makes <c>MetadataService.BeforeSaveInternal</c> prune the extracted data and
/// <c>ProbeProvider</c>, <c>TrickplayProvider</c> and <c>BaseItem.RequiresRefresh</c> read the file again, so with the
/// new time stored a scan or a default refresh sees the file as unchanged.</description></item>
/// <item><description>The item's chapter images take the names for its new <c>DateModified</c>
/// (<see cref="ChapterImages"/>): Jellyfin names them after it, and a later Replace all metadata would drop them
/// otherwise.</description></item>
/// </list>
/// <para>The file's time on the disk is the write's, so backups see the file changed.</para>
/// <para>The rows are written under the item's lock, which is let go before the item is saved: Jellyfin raises
/// <c>ItemUpdated</c> inside <c>UpdateItemAsync</c>, and the applier's handler takes the same lock (it would wait its
/// whole time for it otherwise). The handler then runs as after any save, so a name kept in Jellyfin for another track is
/// checked as always; nothing is marked as the plugin's own, so nothing a real probe saves can slip past it.</para>
/// </remarks>
internal sealed class ItemUpdater : IItemUpdater
{
    private readonly StreamRows _rows;
    private readonly ItemLocks _locks;
    private readonly Func<ILibraryManager?> _library;
    private readonly ChapterImages? _chapterImages;

    /// <summary>
    /// Initializes a new instance of the <see cref="ItemUpdater"/> class.
    /// </summary>
    /// <param name="rows">Jellyfin's stored streams.</param>
    /// <param name="locks">The items' locks.</param>
    /// <param name="library">Gets Jellyfin's library.</param>
    /// <param name="chapterImages">Renames the chapter images after the item's time changed; null leaves them.</param>
    public ItemUpdater(StreamRows rows, ItemLocks locks, Func<ILibraryManager?> library, ChapterImages? chapterImages = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(library);
        _rows = rows;
        _locks = locks;
        _library = library;
        _chapterImages = chapterImages;
    }

    /// <inheritdoc />
    public async Task ShowAsync(Video item, IReadOnlyDictionary<int, string?> titles, FileIdentity? file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(titles);
        var library = _library() ?? throw new InvalidOperationException("Jellyfin's library isn't there.");
        if (titles.Count > 0)
        {
            using var held = await _locks.LockAsync(item.Id, cancellationToken).ConfigureAwait(false);
            var rows = _rows.Read(item.Id).ToList();
            var audio = TrackReader.OwnAudio(rows);
            var changed = false;
            foreach (var (position, title) in titles)
            {
                if (position >= 1 && position <= audio.Count && !FileJobRunner.SameName(audio[position - 1].Title, title))
                {
                    audio[position - 1].Title = string.IsNullOrEmpty(title) ? null : title;
                    changed = true;
                }
            }

            if (changed)
            {
                _rows.Write(item.Id, rows, cancellationToken);
            }
        }

        // Outside the lock: ItemUpdated is raised inside, and its handler takes the lock.
        if (file?.LastWriteUtc is { } written)
        {
            item.DateModified = written;
            if (file.Size is { } size)
            {
                item.Size = size;
            }

            await library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
            _chapterImages?.Follow(item);
        }
    }
}
