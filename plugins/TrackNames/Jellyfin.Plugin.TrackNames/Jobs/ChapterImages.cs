using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Jobs;

/// <summary>
/// Keeps an item's chapter images after its <c>DateModified</c> changed. Jellyfin 12.4 names a chapter image after the
/// item's <c>DateModified</c> and the chapter's start (<c>PathManager.GetChapterImagePath</c>), and
/// <c>ChapterManager.RefreshChapterImages</c> keeps only the images named for the item's time now: a Replace all metadata
/// with chapter images not extracted "during library scan" would drop the rest (and the daily chapter image task would
/// make them all again). The pictures are still right (a write leaves the video as it was), so they take the names for
/// the new time.
/// </summary>
/// <remarks>
/// Each image is copied to its new name (its last-write time kept), the chapters are saved pointing at the copies (their
/// <c>ImageDateModified</c> kept, so the image tags clients cache stay the same), and only then are the old files deleted:
/// stopped half way, the chapters still point at files that are there, and Jellyfin's next refresh tidies up. Only files
/// inside the item's own chapter image folder are touched.
/// </remarks>
internal sealed class ChapterImages
{
    private readonly Func<IChapterManager?> _chapters;
    private readonly Func<IPathManager?> _paths;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChapterImages"/> class.
    /// </summary>
    /// <param name="chapters">Gets Jellyfin's chapters.</param>
    /// <param name="paths">Gets Jellyfin's paths.</param>
    /// <param name="logger">The logger.</param>
    public ChapterImages(Func<IChapterManager?> chapters, Func<IPathManager?> paths, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _chapters = chapters;
        _paths = paths;
        _logger = logger;
    }

    /// <summary>
    /// Gives an item's chapter images the names for its <c>DateModified</c> now. Never throws.
    /// </summary>
    /// <param name="item">The item, with its new <c>DateModified</c> saved.</param>
    /// <returns>How many images took a new name.</returns>
    public int Follow(Video item)
    {
        ArgumentNullException.ThrowIfNull(item);
        try
        {
            return FollowCore(item);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Track Names couldn't rename the chapter images of {Path} after the file's time changed; Jellyfin makes them again when it next extracts chapter images", item.Path);
            return 0;
        }
    }

    private static bool Inside(string path, string folder)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        return parent is not null && string.Equals(parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), folder, StringComparison.OrdinalIgnoreCase);
    }

    private int FollowCore(Video item)
    {
        var manager = _chapters();
        var paths = _paths();
        if (manager is null || paths is null)
        {
            return 0;
        }

        var chapters = manager.GetChapters(item.Id).ToList();
        if (chapters.Count == 0)
        {
            return 0;
        }

        var folder = Path.GetFullPath(paths.GetChapterImageFolderPath(item)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var old = new List<string>();
        foreach (var chapter in chapters)
        {
            var from = chapter.ImagePath;
            if (string.IsNullOrEmpty(from) || !Inside(from, folder) || !File.Exists(from))
            {
                continue;
            }

            var to = paths.GetChapterImagePath(item, chapter.StartPositionTicks);
            if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase) || !Inside(to, folder))
            {
                continue;
            }

            if (!File.Exists(to))
            {
                try
                {
                    File.Copy(from, to);
                    File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Track Names couldn't copy the chapter image {From} to {To}", from, to);
                    if (File.Exists(to))
                    {
                        TryDelete(to);
                    }

                    continue;
                }
            }

            chapter.ImagePath = to;
            old.Add(from);
        }

        if (old.Count == 0)
        {
            return 0;
        }

        manager.SaveChapters(item, chapters);
        foreach (var path in old)
        {
            TryDelete(path);
        }

        return old.Count;
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Track Names couldn't delete the old chapter image {Path}", path);
        }
    }
}
