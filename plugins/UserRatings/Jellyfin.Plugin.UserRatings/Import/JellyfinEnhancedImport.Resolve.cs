using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Interop;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.UserRatings.Configuration;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Import;

/// <summary>
/// Where each Jellyfin Enhanced entry goes: its member, its title on this server, or stored detached.
/// </summary>
internal sealed partial class JellyfinEnhancedImport
{
    private Candidate Resolve(JeReview entry, JeImportRequest request, DateTime ceiling)
    {
        var c = new Candidate { Key = entry.Key };
        var key = ParseKey(entry.Key);
        var userText = entry.UserId ?? key?.User;
        var mediaType = (entry.MediaType ?? key?.MediaType)?.Trim().ToLowerInvariant();

        // The body's TmdbId: the key's whole TMDb key, as JE 12.14 writes it (the series' id, then :sN and :eM), or the
        // series' id alone. The series' (or movie's) id is the part before ":s", the body's when it has one (the body wins
        // over the key); the season and episode are the key's, else the body's. A body that can't be split is an id as it is.
        var bodyTmdb = entry.TmdbId?.Trim();
        (string Tmdb, int? Season, int? Episode)? body = bodyTmdb is null ? null : ParseTmdbKey(bodyTmdb) ?? (bodyTmdb, null, null);
        var tmdb = body?.Tmdb ?? key?.Tmdb;
        var season = key is not null ? key.Value.Season : body?.Season;
        var episode = key is not null ? key.Value.Episode : body?.Episode;
        if (key is { } k)
        {
            // The body equal to the key's whole TMDb key, or to its series' id alone, agrees with it.
            c.KeyMismatch = (entry.UserId is { } u && !(Guid.TryParse(u, out var a) && Guid.TryParse(k.User, out var b) && a == b))
                || (entry.MediaType is { } m && !string.Equals(m.Trim(), k.MediaType, StringComparison.OrdinalIgnoreCase))
                || (body is { } t && (!string.Equals(t.Tmdb, k.Tmdb, StringComparison.Ordinal) || (t.Season is not null && (t.Season != k.Season || t.Episode != k.Episode))));
        }

        if (!Guid.TryParse(userText, out var jeUser) || jeUser == Guid.Empty)
        {
            return c.LeftOut("Invalid", "No user id.");
        }

        c.JeUserId = jeUser.ToString("N", CultureInfo.InvariantCulture);
        if (mediaType is not ("movie" or "tv"))
        {
            return c.LeftOut("Invalid", "The media type isn't movie or tv.");
        }

        if (string.IsNullOrEmpty(tmdb))
        {
            return c.LeftOut("Invalid", "No TMDb id.");
        }

        if (mediaType == "movie" && (season is not null || body?.Season is not null))
        {
            return c.LeftOut("Invalid", "A movie's key has a season.");
        }

        c.Stars2 = Stars2(entry.Rating, out var adjusted);
        c.Adjusted = adjusted && c.Stars2 is not null;
        c.Text = ReviewText.Normalize(entry.Content);
        if (c.Stars2 is null && c.Text is null)
        {
            return c.LeftOut("Empty", null);
        }

        if (c.Text is { Length: > RatingsSettings.MaxReviewLimit })
        {
            return c.LeftOut("Invalid", string.Create(CultureInfo.InvariantCulture, $"The review is longer than {RatingsSettings.MaxReviewLimit} characters."));
        }

        var updated = ParseTime(entry.UpdatedAt) ?? ParseTime(entry.CreatedAt);
        if (updated is not { } raw)
        {
            return c.LeftOut("Invalid", "No time it was written that can be read.");
        }

        var created = ParseTime(entry.CreatedAt) is { } made && made < raw ? made : raw;
        c.Raw = raw;
        c.Updated = ImportTimes.Clamp(raw, ceiling);
        c.Created = ImportTimes.Clamp(created, ceiling);
        c.Clamped = ImportTimes.IsAhead(raw, ceiling) || ImportTimes.IsAhead(created, ceiling);

        var user = _users.GetUserById(jeUser);
        if (user is null && request.UserMap.TryGetValue(c.JeUserId, out var mapped))
        {
            user = _users.GetUserById(mapped);
        }

        if (user is null)
        {
            return c.LeftOut("UnknownUser", null);
        }

        c.UserId = user.Id;
        c.UserName = user.Username;
        c.Hidden = user.HasPermission(PermissionKind.IsHidden);
        c.Disabled = user.HasPermission(PermissionKind.IsDisabled);

        var matches = Find(mediaType, tmdb, season, episode);
        c.Matches = matches.Count;
        if (matches.Count == 0)
        {
            if (!request.StoreUnmatched)
            {
                return c.LeftOut("Unmatched", null);
            }

            var kind = mediaType == "movie" ? "Movie" : episode is not null ? "Episode" : season is not null ? "Season" : "Series";
            var ids = new Dictionary<string, string>(StringComparer.Ordinal) { ["Tmdb"] = tmdb };
            // A detached row keeps an item id: one made from the entry's TMDb key, the same at every run (never an item's).
            var placeholder = PlaceholderItemId(kind, tmdb, season, episode);
            var identity = kind is "Movie" or "Series"
                ? new IdentitySnapshot { ItemId = placeholder, Kind = kind, Name = "TMDb " + tmdb, ProviderIds = ids }
                : new IdentitySnapshot { ItemId = placeholder, Kind = kind, Name = "TMDb " + tmdb, SeriesProviderIds = ids, Season = season, Episode = episode };
            c.Targets.Add(new Target(null, identity));
            c.TargetKey = string.Join(",", ItemIdentity.StrongKeys(identity));
            c.ItemName = identity.Name + (season is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $" S{season:D2}")) + (episode is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"E{episode:D2}"));
            return c;
        }

        var visible = IdentityResolver.VisibleTo(_library, user);
        var ordered = matches
            .OrderBy(i => visible(i) ? 0 : 1)
            .ThenBy(i => i.DateCreated)
            .ThenBy(i => i.Path ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(i => i.Id)
            .ToList();
        var chosen = request.Copies == JeImportRequest.All ? ordered : ordered.Take(1).ToList();
        foreach (var item in chosen)
        {
            c.Targets.Add(new Target(item.Id, ItemIdentity.Capture(item, _library)));
        }

        c.AlsoMatched = ordered.Skip(chosen.Count).Select(i => i.Id).ToList();
        c.TargetKey = string.Join(",", c.Targets.Select(t => t.ItemId!.Value.ToString("N", CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
        c.ItemName = Describe(ordered[0]);
        return c;
    }

    // The items with the TMDb id: the Movie, or the Series and the Season or Episode under it by number; not virtual (a
    // missing episode), in a library, merged versions collapsed to the one that stands for them.
    private List<BaseItem> Find(string mediaType, string tmdb, int? season, int? episode)
    {
        var tops = _library.GetItemList(new InternalItemsQuery
        {
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdb },
            IncludeItemTypes = [mediaType == "movie" ? BaseItemKind.Movie : BaseItemKind.Series],
            Recursive = true
        });
        var found = new List<BaseItem>();
        if (mediaType == "movie" || season is null)
        {
            found.AddRange(tops);
        }
        else
        {
            foreach (var series in tops)
            {
                var query = new InternalItemsQuery
                {
                    AncestorIds = [series.Id],
                    IncludeItemTypes = [episode is null ? BaseItemKind.Season : BaseItemKind.Episode],
                    Recursive = true
                };
                if (episode is null)
                {
                    query.IndexNumber = season;
                }
                else
                {
                    query.ParentIndexNumber = season;
                    query.IndexNumber = episode;
                }

                found.AddRange(_library.GetItemList(query));
            }
        }

        var inLibrary = found.Where(i => !i.IsVirtualItem && LibraryPresence.IsInLibrary(_library, i)).GroupBy(i => i.Id).Select(g => g.First()).ToList();
        if (inLibrary.Count < 2)
        {
            return inLibrary;
        }

        var lookup = VersionSets.LibraryLookup(_library);
        var representatives = VersionSets.Collapse(
            inLibrary.Select(VersionMember.From).ToList(),
            ids => ids.Where(id => LibraryPresence.IsInLibrary(_library, id)).ToHashSet(),
            lookup,
            VersionSets.LibraryPaths(_library));
        var byId = inLibrary.ToDictionary(i => i.Id);
        return representatives
            .Select(r => byId.TryGetValue(r.Id, out var item) ? item : _library.GetItemById(r.Id))
            .Where(i => i is not null)
            .Select(i => i!)
            .ToList();
    }
}
