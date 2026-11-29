using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Import;

/// <summary>
/// The envelope's export: every table, the archive and the counts.
/// </summary>
internal sealed partial class RatingsEnvelope
{
    /// <summary>
    /// Builds the export.
    /// </summary>
    /// <returns>The envelope and its counts.</returns>
    /// <exception cref="PluginException">503 the database or the archive can't be read.</exception>
    public (ExportEnvelope Envelope, IDictionary<string, object?> Counts) Export()
    {
        var tables = _store.ReadTables();
        var owner = _owner();
        var detached = _detached();
        var exportedArchive = detached.ExportArchive(owner);
        var identities = detached.ArchiveOf(owner).Read().Records
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Identity, StringComparer.OrdinalIgnoreCase);
        var archive = new List<JsonObject>();
        var archiveUsers = new List<Guid>();
        foreach (var entry in exportedArchive)
        {
            var copy = (JsonObject)entry.DeepClone();
            var id = copy["Id"]?.GetValue<string>();
            if (id is not null && Guid.TryParse(id, out var guid) && identities.TryGetValue(guid.ToString("D", CultureInfo.InvariantCulture), out var identity))
            {
                copy["Identity"] = JsonSerializer.SerializeToNode(identity, JsonStoreFormat.Options);
            }

            if (copy["UserId"]?.GetValue<string>() is { } user && Guid.TryParse(user, out var userId))
            {
                archiveUsers.Add(userId);
            }

            archive.Add(copy);
        }

        var serverUsers = KitUsers.NamesById(_users);
        var former = tables.FormerUsers.Select(f => f.Id).ToHashSet();
        var known = _knownUsers();
        var data = new JsonObject
        {
            ["Ratings"] = Array(tables.Ratings.Select(r => ExportRating.Of(r, former.Contains(r.UserId) ? null : NameOf(r.UserId, serverUsers, known)))),
            ["FormerUsers"] = Array(tables.FormerUsers),
            ["ModerationLog"] = Array(tables.ModerationLog.Select(ExportLogRow.Of)),
            ["ImportLedger"] = Array(tables.ImportLedger.Select(l => new ExportLedger(l.Source, l.SourceKey, l.SourceUpdatedUtc, l.ImportedUtc))),
            ["ImportLedgerRows"] = Array(tables.ImportLedger.SelectMany(l => l.RatingIds.Select(id => new ExportLedgerRow(l.Source, l.SourceKey, id)))),
            ["Tombstones"] = Array(tables.Tombstones)
        };

        var users = ExportUser.For(
            tables.Ratings.Select(r => r.UserId).Concat(archiveUsers).Where(id => !former.Contains(id)),
            known,
            serverUsers,
            _deletedUsers());
        // The plugin's clock, not the system's (the kit's default): the export job's file and GET Export of the same data are
        // the same bytes in the same second of that clock (a test of the two was flaky without it).
        var envelope = ExportEnvelope.Create(UserRatingsKit.Options, new StoreExportData(DataSchemaVersion, data), users, archive: archive, serverId: _serverId, exportedUtc: _clock.GetUtcNow().UtcDateTime);
        var counts = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Ratings"] = tables.Ratings.Count,
            ["Reviews"] = tables.Ratings.Count(r => r.ReviewText is not null),
            ["Detached"] = tables.Ratings.Count(r => r.DetachedUtc is not null),
            ["FormerUsers"] = tables.FormerUsers.Count,
            ["ModerationLog"] = tables.ModerationLog.Count,
            ["ImportLedger"] = tables.ImportLedger.Count,
            ["Tombstones"] = tables.Tombstones.Count,
            ["Archived"] = archive.Count
        };
        return (envelope, counts);
    }
}
