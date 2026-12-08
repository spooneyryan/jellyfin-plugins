using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// A change to the settings, the body of <c>POST /TrackNames/Admin/Settings</c>: each field given replaces the saved
/// one, and a field left out (null) keeps it.
/// </summary>
public sealed class TrackNamesSettingsChangeDto
{
    /// <summary>
    /// Gets or sets a value indicating whether items get the <b>Rename audio tracks…</b> entry for administrators.
    /// </summary>
    public bool? EnableContextMenu { get; set; }

    /// <summary>
    /// Gets or sets the folder that holds MKVToolNix's <c>mkvpropedit.exe</c>: a full path, or empty to find it.
    /// </summary>
    public string? MkvToolNixFolder { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a name written into a file also sets the track's commentary flag.
    /// </summary>
    public bool? SetCommentaryFlag { get; set; }

    /// <summary>
    /// Gets or sets the name a commentary track is given; <c>{people}</c> stands for the people on the track.
    /// </summary>
    public string? NamePattern { get; set; }

    /// <summary>
    /// Gets or sets the words that make a track's name generic.
    /// </summary>
    public IReadOnlyList<string>? GenericNameWords { get; set; }

    /// <summary>
    /// Gets or sets how often the local check for unnamed commentary tracks runs: <c>Weekly</c>, <c>Daily</c> or
    /// <c>Manual</c>.
    /// </summary>
    public string? CandidateScanSchedule { get; set; }

    /// <summary>
    /// Gets or sets a new Anthropic API key, which replaces the saved one; left out (or empty) keeps it. Write-only: no
    /// answer ever carries it.
    /// </summary>
    public string? AnthropicApiKey { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the saved Anthropic API key is removed. Not with <see cref="AnthropicApiKey"/>.
    /// </summary>
    public bool? ClearAnthropicApiKey { get; set; }

    /// <summary>
    /// Gets or sets the Claude model the AI research uses.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// Gets or sets the most web searches the AI research may run for one item: 1 to 20.
    /// </summary>
    public int? MaxSearchesPerItem { get; set; }

    /// <summary>
    /// Gets or sets the most the AI research may spend in a calendar month, in US dollars: 0 to 1000, in cents.
    /// </summary>
    public decimal? MonthlyCapUsd { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether high-confidence AI proposals are applied without review.
    /// </summary>
    public bool? AutoApply { get; set; }

    /// <summary>
    /// Gets or sets where an automatically applied name goes: <c>Jellyfin</c> or <c>File</c>.
    /// </summary>
    public string? AutoApplyTarget { get; set; }

    /// <summary>
    /// Gets or sets the lowest confidence, from 0.5 to 1, at which an AI proposal is applied without review.
    /// </summary>
    public double? AutoApplyMinConfidence { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin's script is added to the web client (the item menu's entry and
    /// its dialog).
    /// </summary>
    public bool? EnableWebUi { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether browsers' reports of missing web client elements are recorded.
    /// </summary>
    public bool? ReportWebAnchorProblems { get; set; }
}
