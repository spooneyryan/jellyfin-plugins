using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.TagCloud.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// Keeps the index current as the library changes: the kit's monitor batches Jellyfin's item events for movies,
/// series, folders and libraries, and each batch patches the titles it names, or asks for a full rebuild when it names
/// more than <c>FullRebuildAfterChanges</c> titles or a removed folder. The post-scan task flushes the monitor inside
/// every scan.
/// </summary>
/// <remarks>
/// A folder or a library adds nothing to the index, but its tags decide who sees the titles under it (parental controls
/// inherit them on both Jellyfin lines), so a batch that names one publishes a new generation, and every viewer's kept
/// list of visible titles is read again (Services/VisibilityMasks). Such changes don't count against the threshold.
/// </remarks>
internal sealed class TagCloudLibraryConsumer : ILibraryChangeConsumer
{
    // The items above a title whose tags decide who sees it: its folders and its library.
    private static readonly BaseItemKind[] FolderKinds = [BaseItemKind.Folder, BaseItemKind.CollectionFolder];

    private readonly TagCloudIndex _index;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TagCloudLibraryConsumer"/> class.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="logger">The logger.</param>
    public TagCloudLibraryConsumer(TagCloudIndex index, IPluginConfigurationProvider configuration, ILogger logger)
    {
        _index = index;
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "TagCloudIndex";

    /// <inheritdoc />
    public LibraryChangeFilter Filter { get; } = new()
    {
        Kinds = new HashSet<BaseItemKind>(TitleReader.Kinds.Concat(FolderKinds)),
        CaptureIdentity = false
    };

    /// <inheritdoc />
    public async Task HandleAsync(LibraryChangeBatch batch, CancellationToken cancellationToken)
    {
        if (batch is null || batch.IsEmpty)
        {
            return;
        }

        var removed = batch.Removed.Where(IsTitle).Select(c => c.ItemId).ToHashSet();
        var changed = batch.Added.Concat(batch.Updated).Where(IsTitle).Select(c => c.ItemId).Where(id => !removed.Contains(id)).ToHashSet();
        var foldersChanged = batch.Added.Concat(batch.Updated).Concat(batch.Removed).Any(c => !IsTitle(c));
        if (batch.RemovedFolders.Count > 0)
        {
            // What a folder held may not have come as items of its own.
            _logger.LogInformation(
                "Library changes removed {RemovedFolders} folders, so the Tag Cloud index is rebuilt in full ({Changed} changed, {Removed} removed titles)",
                batch.RemovedFolders.Count,
                changed.Count,
                removed.Count);
            _index.RequestRebuild(IndexBuildReason.RemovedFolder);
            return;
        }

        var threshold = Math.Max(1, _configuration.GetConfiguration().FullRebuildAfterChanges);
        if (changed.Count + removed.Count > threshold)
        {
            _logger.LogInformation(
                "Library changes name {Titles} titles ({Changed} changed, {Removed} removed), more than the {Threshold} patched one by one, so the Tag Cloud index is rebuilt in full",
                changed.Count + removed.Count,
                changed.Count,
                removed.Count,
                threshold);
            _index.RequestRebuild(IndexBuildReason.LibraryChanges);
            return;
        }

        await _index.PatchAsync(changed, removed, cancellationToken, foldersChanged).ConfigureAwait(false);
    }

    private static bool IsTitle(ItemChange change) => change.ItemKind is { } kind && TitleReader.Kinds.Contains(kind);
}
