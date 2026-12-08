using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Settings;

/// <summary>
/// Reads and changes the settings for the Settings tab. The Anthropic API key is write-only: a read says only whether
/// one is set, a change sets or removes it, and neither the key nor any part of it is logged or put in an error.
/// </summary>
internal sealed class SettingsService : ITrackNamesSettings
{
    private readonly IPluginConfigurationProvider _configuration;
    private readonly ILogger<SettingsService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsService"/> class.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <param name="logger">The logger (this class's own).</param>
    public SettingsService(IPluginConfigurationProvider configuration, ILogger<SettingsService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    public TrackNamesSettingsDto Read() => ToDto(_configuration.GetConfiguration());

    /// <inheritdoc />
    public TrackNamesSettingsDto Change(TrackNamesSettingsChangeDto change, Guid? changedBy)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SettingsRules.OneSaveAtATime(() =>
        {
            var current = _configuration.GetConfiguration();
            var next = Apply(SettingsRules.Copy(current), change);
            var fields = SettingsRules.ChangedFields(current, next);
            if (fields.Count > 0)
            {
                _configuration.Save(next);
            }

            // Field names only: never a value (the key above all, and the folder is a path).
            _logger.LogInformation(
                "Track Names' settings were saved by {UserId}: {Fields}",
                changedBy?.ToString("N", CultureInfo.InvariantCulture) ?? "an API key",
                fields.Count == 0 ? "nothing changed" : string.Join(", ", fields));
            return ToDto(fields.Count > 0 ? next : current);
        });
    }

    /// <summary>
    /// Gets the Diagnostics entry: whether an API key is set (never the key), the model, auto-apply and the scan's
    /// schedule.
    /// </summary>
    /// <returns>The entry.</returns>
    public IDictionary<string, object?> Describe()
    {
        var configuration = _configuration.GetConfiguration();
        return new Dictionary<string, object?>
        {
            ["AnthropicApiKeySet"] = SettingsRules.IsKeySet(configuration),
            ["Model"] = configuration.Model,
            ["AutoApply"] = configuration.AutoApply,
            ["CandidateScanSchedule"] = configuration.CandidateScanSchedule,
            ["EnableWebUi"] = configuration.EnableWebUi,
            ["EnableContextMenu"] = configuration.EnableContextMenu
        };
    }

    /// <summary>
    /// Gets the settings as the Settings tab shows them: the key only as whether one is set.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <returns>The DTO.</returns>
    internal static TrackNamesSettingsDto ToDto(PluginConfiguration configuration) => new()
    {
        EnableContextMenu = configuration.EnableContextMenu,
        MkvToolNixFolder = configuration.MkvToolNixFolder ?? string.Empty,
        SetCommentaryFlag = configuration.SetCommentaryFlag,
        NamePattern = configuration.NamePattern ?? string.Empty,
        GenericNameWords = [.. configuration.GenericNameWords ?? []],
        CandidateScanSchedule = configuration.CandidateScanSchedule ?? string.Empty,
        AnthropicApiKeySet = SettingsRules.IsKeySet(configuration),
        Model = configuration.Model ?? string.Empty,
        MaxSearchesPerItem = configuration.MaxSearchesPerItem,
        MonthlyCapUsd = configuration.MonthlyCapUsd,
        AutoApply = configuration.AutoApply,
        AutoApplyTarget = configuration.AutoApplyTarget ?? string.Empty,
        AutoApplyMinConfidence = configuration.AutoApplyMinConfidence,
        EnableWebUi = configuration.EnableWebUi,
        ReportWebAnchorProblems = configuration.ReportWebAnchorProblems
    };

    /// <summary>
    /// Applies a change to a copy of the settings, checking every field it carries by <see cref="SettingsRules"/>; the
    /// first refused field is a 400 and nothing is saved. An empty key changes nothing.
    /// </summary>
    /// <param name="next">The copy to change.</param>
    /// <param name="change">The change.</param>
    /// <returns>The changed copy.</returns>
    internal static PluginConfiguration Apply(PluginConfiguration next, TrackNamesSettingsChangeDto change)
    {
        var newKey = !string.IsNullOrWhiteSpace(change.AnthropicApiKey);
        if (newKey && change.ClearAnthropicApiKey == true)
        {
            throw PluginException.Invalid("Send either a new AnthropicApiKey or ClearAnthropicApiKey, not both.");
        }

        var key = string.Empty;
        if (newKey)
        {
            Check(SettingsRules.ApiKey(change.AnthropicApiKey!, out key));
        }

        if (change.MkvToolNixFolder is not null)
        {
            Check(SettingsRules.Folder(change.MkvToolNixFolder, out var folder));
            next.MkvToolNixFolder = folder;
        }

        if (change.NamePattern is not null)
        {
            Check(SettingsRules.NamePattern(change.NamePattern, out var pattern));
            next.NamePattern = pattern;
        }

        if (change.GenericNameWords is not null)
        {
            Check(SettingsRules.Words(change.GenericNameWords, out var words));
            next.GenericNameWords = words;
        }

        if (change.CandidateScanSchedule is not null)
        {
            Check(SettingsRules.Schedule(change.CandidateScanSchedule, out var schedule));
            next.CandidateScanSchedule = schedule;
        }

        if (change.Model is not null)
        {
            Check(SettingsRules.Model(change.Model, out var model));
            next.Model = model;
        }

        if (change.MaxSearchesPerItem is { } searches)
        {
            Check(SettingsRules.Searches(searches));
            next.MaxSearchesPerItem = searches;
        }

        if (change.MonthlyCapUsd is { } cap)
        {
            Check(SettingsRules.Cap(cap));
            next.MonthlyCapUsd = cap;
        }

        if (change.AutoApplyTarget is not null)
        {
            Check(SettingsRules.Target(change.AutoApplyTarget, out var target));
            next.AutoApplyTarget = target;
        }

        if (change.AutoApplyMinConfidence is { } confidence)
        {
            Check(SettingsRules.Confidence(confidence));
            next.AutoApplyMinConfidence = confidence;
        }

        next.EnableContextMenu = change.EnableContextMenu ?? next.EnableContextMenu;
        next.SetCommentaryFlag = change.SetCommentaryFlag ?? next.SetCommentaryFlag;
        next.AutoApply = change.AutoApply ?? next.AutoApply;
        next.EnableWebUi = change.EnableWebUi ?? next.EnableWebUi;
        next.ReportWebAnchorProblems = change.ReportWebAnchorProblems ?? next.ReportWebAnchorProblems;
        if (newKey)
        {
            next.AnthropicApiKey = key;
        }
        else if (change.ClearAnthropicApiKey == true)
        {
            next.AnthropicApiKey = string.Empty;
        }

        return next;
    }

    private static void Check(string? problem)
    {
        if (problem is not null)
        {
            throw PluginException.Invalid(problem);
        }
    }
}
