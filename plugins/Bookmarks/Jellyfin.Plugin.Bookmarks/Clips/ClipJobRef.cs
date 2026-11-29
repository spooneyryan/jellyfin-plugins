using System;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// What a free-space check or a job's line is about, for the log: a clip (by its bookmark's id, what a bare id means), a
/// playlist export (by its id), an export being asked for (by its playlist's id), or nothing at all (an estimate, which
/// logs no refusal: nothing was asked for).
/// </summary>
/// <param name="Kind">The words before the id (<c>{Job:l}</c>); <c>null</c> for <see cref="None"/>.</param>
/// <param name="Id">The id (<c>{JobId}</c>).</param>
internal readonly record struct ClipJobRef(string? Kind, Guid Id)
{
    /// <summary>Gets nothing to log about: an estimate.</summary>
    public static ClipJobRef None => default;

    /// <summary>Gets a value indicating whether a refusal of this is logged.</summary>
    public bool IsLogged => Kind is not null;

    /// <summary>A clip, by its bookmark's id.</summary>
    /// <param name="bookmarkId">The bookmark's id.</param>
    public static implicit operator ClipJobRef(Guid bookmarkId) => FromBookmark(bookmarkId);

    /// <summary>A clip, by its bookmark's id.</summary>
    /// <param name="bookmarkId">The bookmark's id.</param>
    /// <returns>The reference.</returns>
    public static ClipJobRef FromBookmark(Guid bookmarkId) => new(FfmpegRunLog.Clip, bookmarkId);

    /// <summary>A playlist export, by its id.</summary>
    /// <param name="exportId">The export's id.</param>
    /// <returns>The reference.</returns>
    public static ClipJobRef Export(Guid exportId) => new(FfmpegRunLog.PlaylistExport, exportId);

    /// <summary>An export being asked for, before it has an id: by its playlist's.</summary>
    /// <param name="playlistId">The playlist's id.</param>
    /// <returns>The reference.</returns>
    public static ClipJobRef ExportOf(Guid playlistId) => new("new export of playlist", playlistId);
}
