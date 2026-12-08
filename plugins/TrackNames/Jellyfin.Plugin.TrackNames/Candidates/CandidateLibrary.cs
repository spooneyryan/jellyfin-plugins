using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Kit.Library;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Reads the library's videos for the candidate scan with Jellyfin's item queries: movies, episodes, music videos and
/// plain videos (a home-video library's, and the further parts of a split movie, <c>cd2</c> and on, which Jellyfin keeps
/// as videos owned by the first part). Alternate versions of a movie are movies with an owner; 12.4 hides those and
/// other owned items unless asked (<see cref="KitItemQueries.IncludeEverything"/>). No virtual items, no extras
/// (trailers, featurettes: an <c>ExtraType</c>), no <c>.strm</c> or other shortcut, nothing from a channel or Live TV, and
/// nothing in a library that is turned off. Items are loaded without images or user data.
/// </summary>
internal sealed class CandidateLibrary : ICandidateLibrary
{
    /// <summary>How many items one query loads.</summary>
    public const int ChunkSize = 500;

    private static readonly BaseItemKind[] Kinds = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.MusicVideo, BaseItemKind.Video];

    private readonly ILibraryManager _library;
    private volatile LibraryFolders _folders = LibraryFolders.None;

    /// <summary>
    /// Initializes a new instance of the <see cref="CandidateLibrary"/> class.
    /// </summary>
    /// <param name="library">The library manager.</param>
    public CandidateLibrary(ILibraryManager library)
    {
        ArgumentNullException.ThrowIfNull(library);
        _library = library;
    }

    /// <summary>
    /// Gets whether an item is one of the library's own video files: a video with a path, from the library (not a channel
    /// or Live TV), not an extra (trailers and featurettes are their own items), and not a shortcut (<c>.strm</c>).
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>Whether the scan reads it.</returns>
    public static bool IsLibraryVideo(BaseItem? item)
        => item is Video { ExtraType: null, SourceType: SourceType.Library, IsVirtualItem: false, IsShortcut: false } video
            && !string.IsNullOrEmpty(video.Path)
            && !string.Equals(Path.GetExtension(video.Path), ".strm", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <remarks>Also reads which libraries are turned off, for the <see cref="Videos"/> calls that follow.</remarks>
    public IReadOnlyList<Guid> VideoIds(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _folders = LibraryFolders.Read(_library);
        return _library.GetItemIds(Query()) ?? [];
    }

    /// <inheritdoc />
    public IReadOnlyList<Video> Videos(IReadOnlyList<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return [];
        }

        var folders = _folders;
        var query = Query();
        query.ItemIds = [.. ids];
        return (_library.GetItemList(query) ?? [])
            .Where(IsLibraryVideo)
            .Cast<Video>()
            .Where(v => !folders.IsTurnedOff(v.Path))
            .ToList();
    }

    private static InternalItemsQuery Query() => KitItemQueries.IncludeEverything(new InternalItemsQuery
    {
        IncludeItemTypes = Kinds,
        Recursive = true,
        IsVirtualItem = false,
        GroupByPresentationUniqueKey = false,
        DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false }
    });
}
