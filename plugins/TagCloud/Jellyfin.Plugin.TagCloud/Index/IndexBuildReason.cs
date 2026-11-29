namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// Why a full build of the index runs, for its log lines.
/// </summary>
internal enum IndexBuildReason
{
    /// <summary>The first build after the server started.</summary>
    Startup,

    /// <summary>The first build failed and is tried again.</summary>
    Retry,

    /// <summary>A batch of library changes was larger than <c>FullRebuildAfterChanges</c>.</summary>
    LibraryChanges,

    /// <summary>A batch of library changes removed a folder.</summary>
    RemovedFolder,

    /// <summary>An administrator pressed Recount or "Count the library again".</summary>
    Admin,

    /// <summary>The daily maintenance.</summary>
    Maintenance,

    /// <summary>A source was turned on in the settings, or asked for before it was in the index.</summary>
    SourceTurnedOn
}
