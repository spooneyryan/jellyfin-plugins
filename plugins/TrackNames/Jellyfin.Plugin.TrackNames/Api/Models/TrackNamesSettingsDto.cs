using System.Collections.Generic;

namespace Jellyfin.Plugin.TrackNames.Api.Models;

/// <summary>
/// The saved settings, as <c>GET</c> and <c>POST /TrackNames/Admin/Settings</c> answer them. The Anthropic API key is
/// write-only: only whether one is set is here (<see cref="AnthropicApiKeySet"/>), never the key.
/// </summary>
public sealed class TrackNamesSettingsDto
{
    /// <summary>
    /// Gets or sets a value indicating whether items get the <b>Rename audio tracks…</b> entry for administrators.
    /// </summary>
    public bool EnableContextMenu { get; set; }

    /// <summary>
    /// Gets or sets the folder that holds MKVToolNix's <c>mkvpropedit.exe</c>; empty to find it.
    /// </summary>
    public string MkvToolNixFolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a name written into a file also sets the track's commentary flag.
    /// </summary>
    public bool SetCommentaryFlag { get; set; }

    /// <summary>
    /// Gets or sets the name a commentary track is given; <c>{people}</c> stands for the people on the track.
    /// </summary>
    public string NamePattern { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the words that make a track's name generic.
    /// </summary>
    public IReadOnlyList<string> GenericNameWords { get; set; } = [];

    /// <summary>
    /// Gets or sets how often the local check for unnamed commentary tracks runs: <c>Weekly</c>, <c>Daily</c> or
    /// <c>Manual</c>.
    /// </summary>
    public string CandidateScanSchedule { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether an Anthropic API key is set. The key itself is never sent back.
    /// </summary>
    public bool AnthropicApiKeySet { get; set; }

    /// <summary>
    /// Gets or sets the Claude model the AI research uses.
    /// </summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the most web searches the AI research may run for one item.
    /// </summary>
    public int MaxSearchesPerItem { get; set; }

    /// <summary>
    /// Gets or sets the most the AI research may spend in a calendar month, in US dollars.
    /// </summary>
    public decimal MonthlyCapUsd { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether high-confidence AI proposals are applied without review.
    /// </summary>
    public bool AutoApply { get; set; }

    /// <summary>
    /// Gets or sets where an automatically applied name goes: <c>Jellyfin</c> or <c>File</c>.
    /// </summary>
    public string AutoApplyTarget { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowest confidence, from 0.5 to 1, at which an AI proposal is applied without review.
    /// </summary>
    public double AutoApplyMinConfidence { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the plugin's script is added to the web client (the item menu's entry and
    /// its dialog).
    /// </summary>
    public bool EnableWebUi { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether browsers' reports of missing web client elements are recorded.
    /// </summary>
    public bool ReportWebAnchorProblems { get; set; }
}
