using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.SmartSearch.Api;
using Jellyfin.Plugin.SmartSearch.Api.Models;
using Jellyfin.Plugin.SmartSearch.Query;
using Jellyfin.Plugin.SmartSearch.Query.Execution;
using Jellyfin.Plugin.SmartSearch.Query.Validation;
using Jellyfin.Plugin.SmartSearch.Services;
using Jellyfin.Plugin.SmartSearch.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartSearch.AutoCollections;

// A request applied to a definition: the parts a save may change, and the change log line's summary.
internal sealed partial class AutoCollectionService
{
    private static AutoCollectionDefinition NewDefinition(string name, User caller, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        CreatedByUserId = caller.Id,
        CreatedUtc = now,
        UpdatedByUserId = caller.Id,
        UpdatedUtc = now
    };

    // The changes a request makes, with who may make them: the creator or an administrator changes the name, the source,
    // the evaluation user and whether it is on (an administrator changing someone else's source only to a copy); any
    // manager changes the look, the safeguards and the manual edits. Parts left out keep their values, and so does a
    // source sent back the same (sourceChanged false): it keeps its copy and when it was taken.
    private static AutoCollectionDefinition Apply(AutoCollectionDefinition definition, SmartSearchAutoCollectionDefinitionDto changes, AutoCollectionDefinition? saved, User caller, bool callerIsAdmin, DateTime now, bool sourceChanged, Func<Guid, IdentitySnapshot?> capture)
    {
        var isCreator = saved is null || saved.CreatedByUserId.Equals(caller.Id);
        var result = definition;
        if (changes.Name is { } name)
        {
            result = result with { Name = name.Trim() };
        }

        if (changes.Enabled is { } enabled)
        {
            result = result with { Enabled = enabled };
        }

        if (changes.HasEvaluationUserId)
        {
            result = result with { EvaluationUserId = changes.EvaluationUserId };
        }

        if (changes.Source is { } source && sourceChanged)
        {
            result = result with { Source = Source(source, now) };
        }

        if (saved is not null && !isCreator)
        {
            if (changes.Source is not null && sourceChanged)
            {
                if (!callerIsAdmin)
                {
                    throw AutoCollectionErrors.NotCreator;
                }

                if (result.Source.Mode.Value != SmartSearchAutoCollectionSourceMode.Snapshot)
                {
                    throw AutoCollectionErrors.SnapshotOnly;
                }
            }

            var creatorOnly = !string.Equals(result.Name, saved.Name, StringComparison.Ordinal)
                || result.Enabled != saved.Enabled
                || !Nullable.Equals(result.EvaluationUserId, saved.EvaluationUserId);
            if (creatorOnly && !callerIsAdmin)
            {
                throw AutoCollectionErrors.CreatorOnly;
            }
        }

        if (changes.Presentation is { } presentation)
        {
            var current = result.Presentation;
            result = result with
            {
                Presentation = current with
                {
                    SortMode = presentation.SortMode is { } sort ? Enum.Parse<SmartSearchSortMode>(sort, true) : current.SortMode,
                    Lock = presentation.Lock ?? current.Lock,
                    OverviewMode = presentation.OverviewMode is { } mode ? Enum.Parse<SmartSearchOverviewMode>(mode, true) : current.OverviewMode,
                    Overview = presentation.Overview ?? current.Overview
                }
            };
        }

        if (changes.ManualEdits is { } edits)
        {
            var current = result.ManualEdits;
            result = result with
            {
                ManualEdits = current with
                {
                    Mode = edits.Mode is { } mode ? Enum.Parse<SmartSearchManualEditsMode>(mode, true) : current.Mode,
                    Pinned = edits.PinnedItemIds is { } pinned ? Entries(pinned, current.Pinned, now, "Definition.ManualEdits.PinnedItemIds", capture) : current.Pinned,
                    Excluded = edits.ExcludedItemIds is { } excluded ? Entries(excluded, current.Excluded, now, "Definition.ManualEdits.ExcludedItemIds", capture) : current.Excluded
                }
            };
        }

        if (changes.Safety is { } safety)
        {
            var current = result.Safety;
            result = result with
            {
                Safety = current with
                {
                    AllowEmpty = safety.AllowEmpty ?? current.AllowEmpty,
                    MaxRemovalPercent = safety.HasMaxRemovalPercent ? safety.MaxRemovalPercent : current.MaxRemovalPercent
                }
            };
        }

        return result;
    }

    private static AutoCollectionSource Source(SmartSearchAutoCollectionSourceDto source, DateTime now)
    {
        if (string.Equals(source.Mode, nameof(SmartSearchAutoCollectionSourceMode.Reference), StringComparison.OrdinalIgnoreCase))
        {
            return new AutoCollectionSource { Mode = SmartSearchAutoCollectionSourceMode.Reference, SavedQueryId = source.SavedQueryId };
        }

        var read = source.Read ?? throw AutoCollectionErrors.Invalid("Definition.Source.Query", QueryErrorCodes.Required, "A Snapshot source needs a query.");
        if (read.Definition is null)
        {
            throw SmartSearchService.QueryErrors(read.Errors);
        }

        using var document = JsonDocument.Parse(QueryJson.Write(read.Definition));
        return new AutoCollectionSource { Mode = SmartSearchAutoCollectionSourceMode.Snapshot, Snapshot = document.RootElement.Clone(), SnapshotTakenUtc = now };
    }

    // An entry already there keeps when it was added; a new one records what its item is, to find it again after a move.
    private static List<AutoCollectionItemEntry> Entries(IEnumerable<Guid> ids, IReadOnlyList<AutoCollectionItemEntry>? kept, DateTime now, string path, Func<Guid, IdentitySnapshot?> capture)
    {
        var distinct = ids.Distinct().ToList();
        if (distinct.Count > AutoCollectionManualEdits.MaxEntries)
        {
            var message = "At most " + AutoCollectionManualEdits.MaxEntries + " items can be pinned, and as many excluded.";
            throw new PluginException(PluginErrorKind.Invalid, message)
            {
                Code = TooManyEntriesCode,
                Extensions = new Dictionary<string, object?> { ["errors"] = new List<ProblemError> { new(path, TooManyEntriesCode, message) } }
            };
        }

        var old = (kept ?? []).Where(e => e is not null).GroupBy(e => e.ItemId).ToDictionary(g => g.Key, g => g.First());
        return distinct.Select(i => old.TryGetValue(i, out var entry) ? entry : new AutoCollectionItemEntry { ItemId = i, Identity = capture(i), AddedUtc = now }).ToList();
    }

    // Which parts a save changed, for its log line: the parts' names only, never their values.
    private static string DescribeChanges(AutoCollectionDefinition before, AutoCollectionDefinition after, bool sourceChanged)
    {
        var parts = new List<string>();
        if (!string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            parts.Add("name");
        }

        if (sourceChanged)
        {
            parts.Add("source");
        }

        if (before.Enabled != after.Enabled)
        {
            parts.Add(after.Enabled ? "enabled" : "disabled");
        }

        if (!Nullable.Equals(before.EvaluationUserId, after.EvaluationUserId))
        {
            parts.Add("evaluation user");
        }

        if (before.ManualEdits.Mode.Value != after.ManualEdits.Mode.Value
            || (before.ManualEdits.Pinned?.Count ?? 0) != (after.ManualEdits.Pinned?.Count ?? 0)
            || (before.ManualEdits.Excluded?.Count ?? 0) != (after.ManualEdits.Excluded?.Count ?? 0))
        {
            parts.Add("manual edits");
        }

        return parts.Count == 0 ? "presentation or safeguards only, or nothing" : string.Join(", ", parts);
    }
}
