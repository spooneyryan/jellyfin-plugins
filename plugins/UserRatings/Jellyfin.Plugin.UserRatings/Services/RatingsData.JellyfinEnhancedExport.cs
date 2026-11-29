using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Api.Models;
using Jellyfin.Plugin.UserRatings.Configuration;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Import;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// The export in Jellyfin Enhanced's format, with its rule for titles not every member can open.
/// </summary>
internal sealed partial class RatingsData
{
    /// <summary>
    /// Builds the ratings as Jellyfin Enhanced's <c>reviews.json</c> (<c>GET Admin/Export/JellyfinEnhanced</c>),
    /// in memory: nothing is written on the server, here or in JE's folder. Every rating in
    /// one read; an attached one's title as it is now (a series that got its TMDb id since the rating counts), a detached
    /// one's as the row has it, and an archived one's as it was archived (the archive is
    /// read as the envelope's export reads it, so it fails as a 503 while the archive can't be read).
    /// </summary>
    /// <param name="adminId">The admin; null for an API key.</param>
    /// <param name="leaveOutRestricted">Whether to leave out the ratings of titles that not every member can open (true by
    /// default): JE 12.14 serves every review by TMDb id to any signed-in user, with no library
    /// check, so a review of a restricted library's title would reach every member.</param>
    /// <returns>The file and its counts.</returns>
    /// <exception cref="PluginException">403 an admin without every library; 503 the ratings or the archive can't be read
    /// now.</exception>
    public JellyfinEnhancedExport ExportJellyfinEnhanced(Guid? adminId, bool leaveOutRestricted = true)
    {
        RequireAllLibraries(adminId, "An export");
        var users = KitUsers.GetAll(_users);
        var ids = users.Select(u => u.Id).ToHashSet();
        var rows = _store.GetForModeration(null, null, null, null, null, 0, null).Rows;
        var archived = ArchivedRatings();
        var restricted = leaveOutRestricted ? Restricted(users, rows) : null;
        var export = JellyfinEnhancedExportWriter.Write(rows, archived, IdentityNow, ids.Contains, restricted);
        _logger.LogInformation(
            "Jellyfin Enhanced export by {Actor}: {Reviews} reviews in the file, {Skipped} ratings left out, restricted titles left out {LeaveOutRestricted}",
            AdminActor.Of(adminId),
            export.Reviews,
            export.SkippedTotal,
            leaveOutRestricted);
        return export;
    }

    // The archive's ratings as the envelope's export takes them (RatingsEnvelope.Export): ExportArchive's records (none the
    // database holds, none whose purge is pending; a 503 while the archive can't be read), each with the identity it was
    // archived with.
    private List<RatingRecord> ArchivedRatings()
    {
        var owner = _owner();
        var detached = _detached();
        var exported = detached.ExportArchive(owner)
            .Select(e => e["Id"]?.GetValue<string>())
            .Where(id => id is not null)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return detached.ArchiveOf(owner).Read().Records
            .Where(r => exported.Contains(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => ArchivedRating.FromArchive(g.Last()))
            .OfType<RatingRecord>()
            .ToList();
    }

    // Which ratings are of a title some member can't open (the JE export's leaveOutRestricted).
    // Every user counts, disabled ones too (one can be enabled again while the file is in JE's folder). An attached
    // rating's item is checked for each user as the details page checks it (the kit's batch, then one by one: libraries,
    // parental limits, parents). A detached or archived one has no item to check: its stored path is, against the libraries
    // (inside one some user can't open, or inside none any more: left out); one with no path is a review JE's import kept
    // detached, of a title this server never had, which every member could read in JE already.
    private Func<RatingRecord, bool> Restricted(IReadOnlyList<User> users, IReadOnlyList<RatingRecord> rows)
    {
        var access = _access ?? throw PluginException.Unavailable("Which titles every member can open can't be told here.");
        var itemIds = rows.Where(r => r.DetachedUtc is null).Select(r => r.ItemId).Distinct().ToList();
        var everyone = new HashSet<Guid>(itemIds);
        var libraries = access.AllLibraries();
        var everyonesLibraries = new HashSet<Guid>(libraries.Select(l => l.Id));
        foreach (var user in users)
        {
            everyone.IntersectWith(access.VisibleIds(user, itemIds));
            everyonesLibraries.IntersectWith(access.VisibleLibraries(user).Select(l => l.Id));
        }

        return row =>
        {
            if (row.DetachedUtc is null)
            {
                return !everyone.Contains(row.ItemId);
            }

            if (string.IsNullOrWhiteSpace(row.Identity.Path))
            {
                return false;
            }

            var holders = libraries.Where(l => (l.PhysicalLocations ?? []).Any(location => IsUnder(row.Identity.Path, location))).ToList();
            return holders.Count == 0 || holders.Any(l => !everyonesLibraries.Contains(l.Id));
        };
    }

    // Whether a path is a folder's or under it, either separator, any case (Windows' paths).
    private static bool IsUnder(string path, string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        static string Normal(string value) => value.Replace('\\', '/').TrimEnd('/');
        var p = Normal(path);
        var f = Normal(folder);
        return f.Length > 0 && (string.Equals(p, f, StringComparison.OrdinalIgnoreCase) || p.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));
    }

    // A rating's title as it is now when it is in the library (the JE export: provider ids change after a rating), else the
    // identity the row keeps.
    private IdentitySnapshot IdentityNow(RatingRecord row)
        => row.DetachedUtc is null && _library.GetItemById(row.Identity.ItemId) is { } item ? ItemIdentity.Capture(item, _library) : row.Identity;
}
