using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Data;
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
/// The import's report: counts, outcomes, samples and Jellyfin Enhanced's settings, never a review's text.
/// </summary>
internal sealed partial class JellyfinEnhancedImport
{
    private Dictionary<string, object?> Report(JeReviewsFile file, JeSettings settings, JeImportRequest request, List<Candidate> candidates, Applied applied, string? safetyName)
    {
        int Outcome(string name) => applied.Outcomes.GetValueOrDefault(name);
        var resolved = candidates.Where(c => c.Outcome is null or "DuplicateInSource").ToList();
        var multiple = candidates.Count(c => c.Matches > 1);
        var copiesNote = multiple == 0
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"{multiple} {(multiple == 1 ? "review matches" : "reviews match")} more than one copy. In Jellyfin Enhanced a review showed on every copy with its TMDb id; ")
                + (request.Copies == JeImportRequest.All
                    ? "with Copies = All each copy gets its own rating, counted on each copy."
                    : "here each attaches to one copy (the one its member can see, then the oldest), and the other copies show the \"Also rated on another copy\" hint.");
        var mirror = settings.Flag("MirrorReviewRatingsToJellyfin");
        var notes = new List<string>();
        var clamped = candidates.Count(c => c.Clamped && c.Outcome is null);
        if (clamped > 0)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{clamped} {(clamped == 1 ? "review was" : "reviews were")} dated ahead of this server's clock (Jellyfin Enhanced's times local, or its clock ahead), so the import dates them no later than the import."));
        }

        var jeSettings = new Dictionary<string, object?>(StringComparer.Ordinal) { ["SettingsFile"] = settings.Exists };
        foreach (var name in _reportedFlags)
        {
            jeSettings[name] = settings.Flag(name);
        }

        // Whether the translation service is set, never what it is.
        jeSettings["ReviewTranslationUrlSet"] = settings.IsSet("ReviewTranslationUrl");
        jeSettings["ReviewTranslationApiKeySet"] = settings.IsSet("ReviewTranslationApiKey");
        var report = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["DryRun"] = request.DryRun,
            ["SourceFile"] = SourceFile,
            ["Format"] = JeReviewsFile.FormatName,
            ["Copies"] = request.Copies,
            ["StoreUnmatched"] = request.StoreUnmatched,
            ["RecreatePurged"] = request.RecreatePurged,
            ["Total"] = file.Entries.Count + file.Invalid.Count,
            ["Created"] = request.DryRun ? 0 : Outcome("Created"),
            ["Updated"] = request.DryRun ? 0 : Outcome("Updated") + Outcome("ConflictTookJe"),
            ["WouldCreate"] = request.DryRun ? Outcome("Created") : 0,
            ["WouldUpdate"] = request.DryRun ? Outcome("Updated") + Outcome("ConflictTookJe") : 0,
            ["Matched"] = resolved.Count(c => c.Matches > 0),
            ["MatchedMultiple"] = multiple,
            ["Unmatched"] = candidates.Count(c => c.Outcome is null or "DuplicateInSource" or "Unmatched" && c.Matches == 0 && c.UserId != Guid.Empty),
            ["StoredDetached"] = Outcome("StoredDetached"),
            ["UnknownUser"] = Outcome("UnknownUser"),
            ["Empty"] = Outcome("Empty"),
            ["Invalid"] = Outcome("Invalid") + file.Invalid.Count,
            ["Adjusted"] = candidates.Count(c => c.Adjusted && c.Outcome is null),
            ["AlreadyImported"] = Outcome("AlreadyImported"),
            ["AlreadyImportedArchived"] = Outcome("AlreadyImportedArchived"),
            ["SkippedNewer"] = Outcome("SkippedNewer"),
            ["SkippedDeleted"] = Outcome("SkippedDeleted"),
            ["PreviouslyPurged"] = Outcome("PreviouslyPurged"),
            ["Conflict"] = Outcome("ConflictKeptLocal") + Outcome("ConflictTookJe"),
            ["ConflictKeptLocal"] = Outcome("ConflictKeptLocal"),
            ["ConflictTookJe"] = Outcome("ConflictTookJe"),
            ["DuplicateInSource"] = Outcome("DuplicateInSource"),
            ["KeyMismatch"] = candidates.Count(c => c.KeyMismatch),
            ["Clamped"] = clamped,
            ["HiddenUserReviews"] = candidates.Count(c => c.Hidden && c.Outcome is null),
            ["DisabledUserReviews"] = candidates.Count(c => c.Disabled && c.Outcome is null),
            ["CopiesNote"] = copiesNote,
            ["MirrorNote"] = mirror ? MirrorOnNote : MirrorOffNote,
            ["SpoilerNote"] = SpoilerNote,
            ["JeSettings"] = jeSettings,
            ["SourceFields"] = file.Fields,
            ["UnknownUserIds"] = candidates.Where(c => c.Outcome == "UnknownUser").GroupBy(c => c.JeUserId!, StringComparer.Ordinal)
                .Select(g => new Dictionary<string, object?>(StringComparer.Ordinal) { ["JeUserId"] = g.Key, ["Reviews"] = g.Count() })
                .Take(MaxListed).ToList(),
            ["LeftOut"] = file.Invalid.Select(p => new Dictionary<string, object?>(StringComparer.Ordinal) { ["Key"] = p.Key, ["Reason"] = p.Reason })
                .Concat(candidates.Where(c => c.Outcome == "Invalid").Select(c => new Dictionary<string, object?>(StringComparer.Ordinal) { ["Key"] = c.Key, ["Reason"] = c.Reason }))
                .Take(MaxListed).ToList(),
            ["Samples"] = candidates.Take(MaxSamples).Select(c => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Key"] = c.Key,
                ["User"] = c.UserName,
                ["Item"] = c.ItemName,
                ["Stars"] = c.Stars2 is { } s ? s / 2.0 : null,
                ["HasReview"] = c.Text is not null,
                ["Outcome"] = string.Join(", ", c.RowOutcomes.Distinct()),
                ["AlsoMatched"] = c.AlsoMatched.Count
            }).ToList(),
            ["Outcomes"] = applied.Outcomes.OrderBy(o => o.Key, StringComparer.Ordinal).ToDictionary(o => o.Key, o => (object?)o.Value, StringComparer.Ordinal),
            ["Notes"] = notes,
            ["PlanToken"] = applied.PlanToken,
            ["SafetySnapshot"] = safetyName
        };
        return report;
    }
}
