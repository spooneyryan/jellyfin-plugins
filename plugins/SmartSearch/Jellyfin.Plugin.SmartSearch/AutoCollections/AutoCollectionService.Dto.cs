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

// The mapping of definitions, states and holds to their DTOs.
internal sealed partial class AutoCollectionService
{
    /// <summary>Maps a name check to its DTO; a name that isn't one is refused.</summary>
    /// <param name="check">The check.</param>
    /// <returns>The DTO.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>.</exception>
    internal static SmartSearchAutoCollectionNameCheckDto ToDto(CollectionNameCheck check)
    {
        if (check.Error is not null)
        {
            throw AutoCollectionErrors.Invalid(nameof(SmartSearchAutoCollectionCheckNameRequestDto.Name), QueryErrorCodes.InvalidValue, check.Error);
        }

        return new SmartSearchAutoCollectionNameCheckDto
        {
            Name = check.Name,
            Available = check.Available,
            Conflicts = check.Conflicts.Select(c => new SmartSearchAutoCollectionNameConflictDto
            {
                Kind = c.Kind.ToString(),
                CollectionId = c.Kind == CollectionNameConflictKind.AutoCollection ? null : c.Id,
                DefinitionId = c.Kind == CollectionNameConflictKind.AutoCollection ? c.Id : null,
                Name = c.Name
            }).ToList(),
            Warnings = check.Warnings,
            Suggestions = check.Suggestions
        };
    }

    /// <summary>Maps a definition and its state to the DTO.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="state">Its run state, or <c>null</c> before its first run.</param>
    /// <param name="caller">The caller, or <c>null</c> for an API key (no query, no names).</param>
    /// <param name="callerIsAdmin">Whether the caller is an administrator.</param>
    /// <param name="details">Whether to add the manual edits.</param>
    /// <returns>The DTO.</returns>
    internal SmartSearchAutoCollectionDto ToDto(AutoCollectionDefinition definition, AutoCollectionState? state, User? caller, bool callerIsAdmin, bool details)
    {
        ArgumentNullException.ThrowIfNull(definition);
        state ??= new AutoCollectionState();
        var presentation = definition.Presentation ?? new AutoCollectionPresentation();
        var edits = definition.ManualEdits ?? new AutoCollectionManualEdits();
        var safety = definition.Safety ?? new AutoCollectionSafety();
        SmartSearchAutoCollectionManualEditsDto? editsDto = null;
        if (details)
        {
            editsDto = new SmartSearchAutoCollectionManualEditsDto
            {
                Mode = edits.Mode.ToString(),
                Pinned = Items(edits.Pinned, caller),
                Excluded = Items(edits.Excluded, caller)
            };
        }

        return new SmartSearchAutoCollectionDto
        {
            Id = definition.Id,
            Name = definition.Name,
            CollectionId = definition.CollectionId,
            Enabled = definition.Enabled,
            Source = SourceDto(definition, caller, callerIsAdmin),
            EvaluationUserId = definition.EvaluationUserId,
            EvaluationUserName = caller is not null && definition.EvaluationUserId is { } evaluationId ? _context.FindUser(evaluationId)?.Username : null,
            Presentation = new SmartSearchAutoCollectionPresentationDto
            {
                SortMode = presentation.SortMode.ToString(),
                Lock = presentation.Lock,
                OverviewMode = presentation.OverviewMode.ToString(),
                Overview = presentation.Overview
            },
            ManualEdits = editsDto,
            Safety = new SmartSearchAutoCollectionSafetyDto { AllowEmpty = safety.AllowEmpty, MaxRemovalPercent = safety.MaxRemovalPercent },
            CreatedByUserId = definition.CreatedByUserId,
            CreatedByName = caller is null ? null : _context.FindUser(definition.CreatedByUserId)?.Username,
            CreatedUtc = definition.CreatedUtc,
            UpdatedByUserId = definition.UpdatedByUserId,
            UpdatedUtc = definition.UpdatedUtc,
            State = new SmartSearchAutoCollectionStateDto
            {
                Status = state.Status.ToString(),
                Reason = state.Reason,
                LastRunUtc = state.LastRunUtc,
                LastSuccessUtc = state.LastSuccessUtc,
                LastReason = state.LastReason?.ToString(),
                LastMemberCount = state.LastMemberCount,
                LastCandidateCount = state.LastCandidateCount,
                LastAdded = state.LastAdded,
                LastRemoved = state.LastRemoved,
                LastDeadLinks = state.LastDeadLinks,
                UnprunableDeadLinks = state.UnprunableDeadLinks,
                LastDurationMs = state.LastDurationMs,
                PendingGuard = state.PendingGuard is { } guard ? GuardDto(guard, caller, callerIsAdmin) : null,
                MixedAudience = state.MixedAudience,
                LastError = callerIsAdmin && caller is not null ? state.LastErrorDetail ?? state.LastError : state.LastError
            }
        };
    }

    private SmartSearchAutoCollectionSourceDto SourceDto(AutoCollectionDefinition definition, User? caller, bool callerIsAdmin)
    {
        var source = definition.Source ?? new AutoCollectionSource();
        var dto = new SmartSearchAutoCollectionSourceDto
        {
            Mode = source.Mode.ToString(),
            SavedQueryId = source.SavedQueryId,
            SnapshotTakenUtc = source.SnapshotTakenUtc,
            QueryVisibleToCaller = false
        };

        // A copy of a query is the creator's: other managers see that it is one, not what it holds (it may be a copy of
        // a private query of the creator's).
        JsonElement? json = caller is not null && (callerIsAdmin || definition.CreatedByUserId.Equals(caller.Id)) ? source.Snapshot : null;
        if (source.Mode.Value == SmartSearchAutoCollectionSourceMode.Reference)
        {
            var record = source.SavedQueryId is { } id ? _savedQueries.Find(id) : null;
            var visible = record is not null && caller is not null && (callerIsAdmin || record.Shared || record.OwnerUserId.Equals(caller.Id));
            dto.QueryName = visible ? record!.Name : null;
            json = visible ? record!.Query : null;
        }

        if (json is { ValueKind: JsonValueKind.Object } query && QueryJson.Read(System.Text.Encoding.UTF8.GetBytes(query.GetRawText())).Definition is { } read)
        {
            dto.Query = read;
            dto.QueryVisibleToCaller = true;
        }

        return dto;
    }

    // Pins and excludes: names only for items the caller can open.
    private List<SmartSearchAutoCollectionItemDto> Items(IReadOnlyList<AutoCollectionItemEntry>? entries, User? caller)
        => (entries ?? []).Where(e => e is not null).Select(e => new SmartSearchAutoCollectionItemDto
        {
            ItemId = e.ItemId,
            Name = caller is null ? null : _access.GetItem<BaseItem>(e.ItemId, caller)?.Name,
            AddedUtc = e.AddedUtc,
            DetachedUtc = e.DetachedUtc
        }).ToList();

    // Held removals: ids only of items the caller can open, the rest counted; library locations for administrators only.
    private SmartSearchAutoCollectionPendingGuardDto GuardDto(AutoCollectionPendingGuard guard, User? caller, bool callerIsAdmin)
    {
        var ids = guard.WouldRemove ?? [];
        var visible = caller is null ? [] : ids.Where(i => _access.GetItem<BaseItem>(i, caller) is not null).ToList();
        return new SmartSearchAutoCollectionPendingGuardDto
        {
            DetectedUtc = guard.DetectedUtc,
            WouldRemoveCount = guard.WouldRemoveCount,
            WouldRemove = visible,
            HiddenCount = Math.Max(0, guard.WouldRemoveCount - guard.DeadLinks - visible.Count),
            DeadLinks = guard.DeadLinks,
            Reasons = guard.Reasons ?? [],
            Locations = callerIsAdmin && caller is not null ? guard.Locations : null,
            Approved = guard.ApprovedUtc is not null
        };
    }

    // Whether a run now would hold the removals for a review: the guard's rules with what is known now (a scan running, the
    // libraries' folders, the last run's candidates), as for a refresh. Saving a change from this preview relaxes the
    // large-removal rule for its first run; emptying is held anyway.
    private SmartSearchAutoCollectionGuardPreviewDto PreviewGuard(AutoCollectionDefinition? saved, AutoCollectionDefinition definition, int current, int removed, DesiredMembership desired, string? queryHash)
    {
        if (saved is null)
        {
            return new SmartSearchAutoCollectionGuardPreviewDto();
        }

        var previous = _state.Find(saved.Id) is { } state ? state with { PendingGuard = null, AcceptedRemovals = null } : null;
        var conditions = new AutoCollectionRunConditions(ScanRunning: _scanRunning());
        var verdict = _guard.Check(definition, previous, current, removed, _guard.WithScopeCount(desired), queryHash, _context.Settings, conditions, SmartSearchAutoCollectionRunReason.Manual);
        return new SmartSearchAutoCollectionGuardPreviewDto { WouldTrip = verdict.Tripped, Reasons = verdict.Reasons };
    }
}
