using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.SmartSearch.Api.Models;
using Jellyfin.Plugin.SmartSearch.Query;
using Jellyfin.Plugin.SmartSearch.Query.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Jellyfin.Plugin.SmartSearch.Api;

// The dynamic collections' request readers.
internal sealed partial class SmartSearchRequestBinder
{
    /// <summary>Reads the body of a name check: <c>Name</c>, and the <c>DefinitionId</c> it is for, if any.</summary>
    /// <param name="body">The body, UTF-8.</param>
    /// <returns>The request.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>, or 413.</exception>
    public static SmartSearchAutoCollectionCheckNameRequestDto ReadCheckName(ReadOnlySpan<byte> body)
    {
        var request = new SmartSearchAutoCollectionCheckNameRequestDto();
        var errors = new List<SmartSearchValidationErrorDto>();
        string? name = null;
        using var document = Parse(body, "name check");
        foreach (var property in Properties(document.RootElement, errors))
        {
            if (property.Name.Equals(nameof(SmartSearchAutoCollectionCheckNameRequestDto.Name), StringComparison.OrdinalIgnoreCase))
            {
                name = Text(property.Value, nameof(SmartSearchAutoCollectionCheckNameRequestDto.Name), errors);
            }
            else if (property.Name.Equals(nameof(SmartSearchAutoCollectionCheckNameRequestDto.DefinitionId), StringComparison.OrdinalIgnoreCase))
            {
                if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (Id(property.Value) is { } id)
                {
                    request.DefinitionId = id;
                }
                else
                {
                    errors.Add(Error(nameof(SmartSearchAutoCollectionCheckNameRequestDto.DefinitionId), QueryErrorCodes.InvalidValue, "DefinitionId must be a dynamic collection's id."));
                }
            }
            else
            {
                errors.Add(Error(property.Name, QueryErrorCodes.UnknownProperty, "A name check has no such property."));
            }
        }

        if (name is null && !errors.Exists(e => e.Path == nameof(SmartSearchAutoCollectionCheckNameRequestDto.Name)))
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionCheckNameRequestDto.Name), QueryErrorCodes.Required, "The request needs Name."));
        }

        Throw(errors, "name check");
        request.Name = name ?? string.Empty;
        return request;
    }

    /// <summary>
    /// Reads the body of a dynamic collection preview: <c>Definition</c> (a new one, which needs a source) and, for a saved
    /// one, <c>DefinitionId</c> with the changes in <c>Definition</c>.
    /// </summary>
    /// <param name="body">The body, UTF-8.</param>
    /// <returns>The request.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>, or 413.</exception>
    public static SmartSearchAutoCollectionPreviewRequestDto ReadPreview(ReadOnlySpan<byte> body)
    {
        var request = new SmartSearchAutoCollectionPreviewRequestDto();
        var errors = new List<SmartSearchValidationErrorDto>();
        using var document = Parse(body, "preview request", SmartSearchRequestLimits.MaxSaveBodyBytes);
        foreach (var property in Properties(document.RootElement, errors))
        {
            var value = property.Value;
            switch (property.Name.ToUpperInvariant())
            {
                case "DEFINITIONID":
                    request.DefinitionId = OptionalId(value, nameof(SmartSearchAutoCollectionPreviewRequestDto.DefinitionId), errors);
                    break;
                case "DEFINITION":
                    request.Definition = ReadDefinition(value, nameof(SmartSearchAutoCollectionPreviewRequestDto.Definition), errors);
                    break;
                default:
                    errors.Add(Error(property.Name, QueryErrorCodes.UnknownProperty, "A preview request has no such property."));
                    break;
            }
        }

        if (request.DefinitionId is null && request.Definition?.Source is null && !errors.Exists(e => e.Path.StartsWith(nameof(SmartSearchAutoCollectionPreviewRequestDto.Definition), StringComparison.Ordinal)))
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionPreviewRequestDto.Definition) + ".Source", QueryErrorCodes.Required, "A new dynamic collection needs Definition.Source: a saved query or a query."));
        }

        Throw(errors, "preview request");
        return request;
    }

    /// <summary>
    /// Reads the body of a new dynamic collection (<c>Definition</c> with a name and a source, and
    /// <c>AcceptedPreviewHash</c>) or of a change (<c>Definition</c> with what changes, and <c>IfUpdatedAt</c>).
    /// </summary>
    /// <param name="body">The body, UTF-8.</param>
    /// <param name="isChange">Whether it changes a saved one.</param>
    /// <returns>The request.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>, or 413.</exception>
    public static SmartSearchAutoCollectionRequestDto ReadAutoCollection(ReadOnlySpan<byte> body, bool isChange)
    {
        var request = new SmartSearchAutoCollectionRequestDto();
        var errors = new List<SmartSearchValidationErrorDto>();
        using var document = Parse(body, "dynamic collection request", SmartSearchRequestLimits.MaxSaveBodyBytes);
        foreach (var property in Properties(document.RootElement, errors))
        {
            var value = property.Value;
            switch (property.Name.ToUpperInvariant())
            {
                case "DEFINITION":
                    request.Definition = ReadDefinition(value, nameof(SmartSearchAutoCollectionRequestDto.Definition), errors);
                    break;
                case "ACCEPTEDPREVIEWHASH":
                    request.AcceptedPreviewHash = Text(value, nameof(SmartSearchAutoCollectionRequestDto.AcceptedPreviewHash), errors);
                    break;
                case "DUPLICATESOURCEQUERY":
                    request.DuplicateSourceQuery = Bool(value, nameof(SmartSearchAutoCollectionRequestDto.DuplicateSourceQuery), errors);
                    break;
                case "IFUPDATEDAT" when isChange:
                    request.IfUpdatedAt = Utc(value, nameof(SmartSearchAutoCollectionRequestDto.IfUpdatedAt), "IfUpdatedAt must be the dynamic collection's UpdatedUtc, as read.", errors);
                    break;
                default:
                    errors.Add(Error(property.Name, QueryErrorCodes.UnknownProperty, "This request has no such property."));
                    break;
            }
        }

        var definitionErrors = errors.Exists(e => e.Path.StartsWith(nameof(SmartSearchAutoCollectionRequestDto.Definition), StringComparison.Ordinal));
        if (request.Definition is null && !definitionErrors)
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionRequestDto.Definition), QueryErrorCodes.Required, "The request needs Definition."));
        }
        else if (!isChange && request.Definition is { } definition && !definitionErrors)
        {
            if (string.IsNullOrWhiteSpace(definition.Name))
            {
                errors.Add(Error("Definition.Name", QueryErrorCodes.Required, "A dynamic collection needs a name."));
            }

            if (definition.Source is null)
            {
                errors.Add(Error("Definition.Source", QueryErrorCodes.Required, "A dynamic collection needs a source: a saved query or a query."));
            }
        }

        if (!isChange && string.IsNullOrWhiteSpace(request.AcceptedPreviewHash) && !errors.Exists(e => e.Path == nameof(SmartSearchAutoCollectionRequestDto.AcceptedPreviewHash)))
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionRequestDto.AcceptedPreviewHash), QueryErrorCodes.Required, "A new dynamic collection needs AcceptedPreviewHash: the PreviewHash of the preview it was saved from."));
        }

        if (isChange && request.IfUpdatedAt is null && !errors.Exists(e => e.Path == nameof(SmartSearchAutoCollectionRequestDto.IfUpdatedAt)))
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionRequestDto.IfUpdatedAt), QueryErrorCodes.Required, "A change needs IfUpdatedAt: the dynamic collection's UpdatedUtc, as read."));
        }

        Throw(errors, "dynamic collection request");
        return request;
    }

    /// <summary>Reads the body of a recreate; an empty body keeps the name.</summary>
    /// <param name="body">The body, UTF-8.</param>
    /// <returns>The request.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>, or 413.</exception>
    public static SmartSearchAutoCollectionRecreateRequestDto ReadRecreate(ReadOnlySpan<byte> body)
    {
        var request = new SmartSearchAutoCollectionRecreateRequestDto();
        if (IsBlank(body))
        {
            return request;
        }

        var errors = new List<SmartSearchValidationErrorDto>();
        using var document = Parse(body, "recreate request");
        foreach (var property in Properties(document.RootElement, errors))
        {
            if (property.Name.Equals(nameof(SmartSearchAutoCollectionRecreateRequestDto.Name), StringComparison.OrdinalIgnoreCase))
            {
                request.Name = Text(property.Value, nameof(SmartSearchAutoCollectionRecreateRequestDto.Name), errors);
            }
            else
            {
                errors.Add(Error(property.Name, QueryErrorCodes.UnknownProperty, "A recreate request has no such property."));
            }
        }

        Throw(errors, "recreate request");
        return request;
    }

    /// <summary>Reads the body of <c>Guard/Apply</c> and <c>Guard/Keep</c>: <c>DetectedUtc</c>, required.</summary>
    /// <param name="body">The body, UTF-8.</param>
    /// <returns>The request.</returns>
    /// <exception cref="PluginException">400 <c>InvalidRequest</c>, or 413.</exception>
    public static SmartSearchAutoCollectionGuardRequestDto ReadGuard(ReadOnlySpan<byte> body)
    {
        var request = new SmartSearchAutoCollectionGuardRequestDto();
        var errors = new List<SmartSearchValidationErrorDto>();
        using var document = Parse(body, "guard request");
        foreach (var property in Properties(document.RootElement, errors))
        {
            if (property.Name.Equals(nameof(SmartSearchAutoCollectionGuardRequestDto.DetectedUtc), StringComparison.OrdinalIgnoreCase))
            {
                request.DetectedUtc = Utc(property.Value, nameof(SmartSearchAutoCollectionGuardRequestDto.DetectedUtc), "DetectedUtc must be the held removals' DetectedUtc, as read.", errors);
            }
            else
            {
                errors.Add(Error(property.Name, QueryErrorCodes.UnknownProperty, "A guard request has no such property."));
            }
        }

        if (request.DetectedUtc is null && !errors.Exists(e => e.Path == nameof(SmartSearchAutoCollectionGuardRequestDto.DetectedUtc)))
        {
            errors.Add(Error(nameof(SmartSearchAutoCollectionGuardRequestDto.DetectedUtc), QueryErrorCodes.Required, "The request needs DetectedUtc: the held removals' DetectedUtc, as read."));
        }

        Throw(errors, "guard request");
        return request;
    }

    // A dynamic collection's settings, every part optional; each name once, none unknown, the paths prefixed.
    private static SmartSearchAutoCollectionDefinitionDto? ReadDefinition(JsonElement value, string path, List<SmartSearchValidationErrorDto> errors)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(Error(path, QueryErrorCodes.NotAnObject, path + " must be an object."));
            return null;
        }

        var definition = new SmartSearchAutoCollectionDefinitionDto();
        foreach (var property in Properties(value, errors, path + "."))
        {
            var inner = property.Value;
            var at = path + "." + property.Name;
            switch (property.Name.ToUpperInvariant())
            {
                case "NAME":
                    definition.Name = Text(inner, at, errors);
                    break;
                case "ENABLED":
                    definition.Enabled = Bool(inner, at, errors);
                    break;
                case "EVALUATIONUSERID":
                    definition.HasEvaluationUserId = true;
                    definition.EvaluationUserId = OptionalId(inner, at, errors);
                    break;
                case "SOURCE":
                    definition.Source = ReadSource(inner, at, errors);
                    break;
                case "PRESENTATION":
                    definition.Presentation = ReadPresentation(inner, at, errors);
                    break;
                case "MANUALEDITS":
                    definition.ManualEdits = ReadManualEdits(inner, at, errors);
                    break;
                case "SAFETY":
                    definition.Safety = ReadSafety(inner, at, errors);
                    break;
                default:
                    errors.Add(Error(at, QueryErrorCodes.UnknownProperty, "A dynamic collection has no such property."));
                    break;
            }
        }

        return definition;
    }

    private static SmartSearchAutoCollectionSourceDto? ReadSource(JsonElement value, string path, List<SmartSearchValidationErrorDto> errors)
    {
        if (!IsObject(value, path, errors))
        {
            return null;
        }

        var source = new SmartSearchAutoCollectionSourceDto();
        foreach (var property in Properties(value, errors, path + "."))
        {
            var inner = property.Value;
            var at = path + "." + property.Name;
            switch (property.Name.ToUpperInvariant())
            {
                case "MODE":
                    source.Mode = Choice(inner, at, errors, "Reference", "Snapshot");
                    break;
                case "SAVEDQUERYID":
                    source.SavedQueryId = OptionalId(inner, at, errors);
                    break;
                case "QUERY":
                    if (inner.ValueKind != JsonValueKind.Null)
                    {
                        source.Read = ReadQuery(inner);
                        source.Query = source.Read.Definition;
                    }

                    break;
                default:
                    errors.Add(Error(at, QueryErrorCodes.UnknownProperty, "A source has no such property."));
                    break;
            }
        }

        var mode = source.Mode ?? (source.SavedQueryId is not null ? "Reference" : source.Read is not null ? "Snapshot" : null);
        if (mode is null && !errors.Exists(e => e.Path.StartsWith(path + ".", StringComparison.Ordinal)))
        {
            errors.Add(Error(path + ".SavedQueryId", QueryErrorCodes.Required, "A source needs SavedQueryId or Query."));
        }
        else if (mode == "Reference" && (source.SavedQueryId is null || source.Read is not null))
        {
            errors.Add(Error(path + ".SavedQueryId", QueryErrorCodes.InvalidValue, "A Reference source names a saved query (SavedQueryId) and no Query."));
        }
        else if (mode == "Snapshot" && (source.Read is null || source.SavedQueryId is not null))
        {
            errors.Add(Error(path + ".Query", QueryErrorCodes.InvalidValue, "A Snapshot source gives a Query and no SavedQueryId."));
        }

        source.Mode = mode;
        return source;
    }

    private static SmartSearchAutoCollectionPresentationDto? ReadPresentation(JsonElement value, string path, List<SmartSearchValidationErrorDto> errors)
    {
        if (!IsObject(value, path, errors))
        {
            return null;
        }

        var presentation = new SmartSearchAutoCollectionPresentationDto();
        foreach (var property in Properties(value, errors, path + "."))
        {
            var inner = property.Value;
            var at = path + "." + property.Name;
            switch (property.Name.ToUpperInvariant())
            {
                case "SORTMODE":
                    presentation.SortMode = Choice(inner, at, errors, "QueryOrder", "PremiereDate", "SortName");
                    break;
                case "LOCK":
                    presentation.Lock = Bool(inner, at, errors);
                    break;
                case "OVERVIEWMODE":
                    presentation.OverviewMode = Choice(inner, at, errors, "LeaveAsIs", "Managed");
                    break;
                case "OVERVIEW":
                    presentation.Overview = Text(inner, at, errors);
                    break;
                default:
                    errors.Add(Error(at, QueryErrorCodes.UnknownProperty, "A presentation has no such property."));
                    break;
            }
        }

        return presentation;
    }

    private static SmartSearchAutoCollectionManualEditsDto? ReadManualEdits(JsonElement value, string path, List<SmartSearchValidationErrorDto> errors)
    {
        if (!IsObject(value, path, errors))
        {
            return null;
        }

        var edits = new SmartSearchAutoCollectionManualEditsDto();
        foreach (var property in Properties(value, errors, path + "."))
        {
            var inner = property.Value;
            var at = path + "." + property.Name;
            switch (property.Name.ToUpperInvariant())
            {
                case "MODE":
                    edits.Mode = Choice(inner, at, errors, "Respect", "Overwrite");
                    break;
                case "PINNEDITEMIDS":
                    edits.PinnedItemIds = Ids(inner, at, errors);
                    break;
                case "EXCLUDEDITEMIDS":
                    edits.ExcludedItemIds = Ids(inner, at, errors);
                    break;
                default:
                    errors.Add(Error(at, QueryErrorCodes.UnknownProperty, "Manual edits have no such property."));
                    break;
            }
        }

        return edits;
    }

    private static SmartSearchAutoCollectionSafetyDto? ReadSafety(JsonElement value, string path, List<SmartSearchValidationErrorDto> errors)
    {
        if (!IsObject(value, path, errors))
        {
            return null;
        }

        var safety = new SmartSearchAutoCollectionSafetyDto();
        foreach (var property in Properties(value, errors, path + "."))
        {
            var inner = property.Value;
            var at = path + "." + property.Name;
            switch (property.Name.ToUpperInvariant())
            {
                case "ALLOWEMPTY":
                    safety.AllowEmpty = Bool(inner, at, errors);
                    break;
                case "MAXREMOVALPERCENT":
                    safety.HasMaxRemovalPercent = true;
                    if (inner.ValueKind != JsonValueKind.Null)
                    {
                        safety.MaxRemovalPercent = Int(inner, at, errors);
                        if (safety.MaxRemovalPercent is < 1 or > 100)
                        {
                            errors.Add(Error(at, QueryErrorCodes.OutOfRange, "MaxRemovalPercent must be from 1 to 100, or null for the server's setting."));
                        }
                    }

                    break;
                default:
                    errors.Add(Error(at, QueryErrorCodes.UnknownProperty, "Safety has no such property."));
                    break;
            }
        }

        return safety;
    }
}
