using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TrackNames.Configuration;

/// <summary>
/// The plugin's settings, edited on the Dashboard page's Settings tab through
/// <c>GET</c> and <c>POST /TrackNames/Admin/Settings</c>. Jellyfin keeps them in
/// <c>plugins/configurations/Jellyfin.Plugin.TrackNames.xml</c>.
/// </summary>
/// <remarks>
/// <see cref="AnthropicApiKey"/> is write-only: it is in the XML file, and no JSON ever carries it
/// (<see cref="JsonIgnoreAttribute"/>), so Jellyfin's <c>GET /Plugins/{id}/Configuration</c> leaves it out, and a save
/// through Jellyfin's <c>POST /Plugins/{id}/Configuration</c> keeps the stored key
/// (<see cref="Plugin.UpdateConfiguration"/>). That save is checked by the Settings tab's rules too, field by field: a
/// refused field keeps its saved value.
/// </remarks>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>The value of <see cref="CandidateScanSchedule"/> for a daily scan.</summary>
    public const string ScanDaily = "Daily";

    /// <summary>The value of <see cref="CandidateScanSchedule"/> for a weekly scan (the default).</summary>
    public const string ScanWeekly = "Weekly";

    /// <summary>The value of <see cref="CandidateScanSchedule"/> for no scheduled scan: only when run by hand.</summary>
    public const string ScanManual = "Manual";

    /// <summary>The value of <see cref="AutoApplyTarget"/> for a name kept in Jellyfin only (the default).</summary>
    public const string TargetJellyfin = "Jellyfin";

    /// <summary>The value of <see cref="AutoApplyTarget"/> for a name written into the file too.</summary>
    public const string TargetFile = "File";

    /// <summary>The default <see cref="Model"/>.</summary>
    public const string DefaultModel = "claude-opus-5-5";

    /// <summary>The default <see cref="NamePattern"/>.</summary>
    public const string DefaultNamePattern = "Commentary with {people}";

    private string[]? _genericNameWords;

    /// <summary>
    /// Gets the default <see cref="GenericNameWords"/>: the language, codec and channel words a muxer puts in a track's
    /// name. A track whose name is only such words looks unnamed.
    /// </summary>
    internal static string[] DefaultGenericNameWords =>
    [
        "ENG", "en", "English", "DOLBY", "Digital", "Plus", "AC3", "EAC3", "DD", "DD+", "DDP", "TrueHD", "Atmos", "DTS",
        "DTS-HD", "MA", "Master", "ES", "X", "AAC", "HE", "MP3", "Opus", "FLAC", "PCM", "LPCM", "Stereo", "Mono", "Surround",
        "ch", "1.0", "2.0", "5.1", "7.1"
    ];

    /// <summary>
    /// Gets or sets a value indicating whether items get the <b>Rename audio tracks…</b> entry for administrators.
    /// </summary>
    public bool EnableContextMenu { get; set; } = true;

    /// <summary>
    /// Gets or sets the folder that holds MKVToolNix's <c>mkvpropedit.exe</c>; empty finds it where MKVToolNix installs
    /// itself (<c>%ProgramFiles%\MKVToolNix</c>, then <c>%ProgramFiles(x86)%\MKVToolNix</c>), never on the PATH.
    /// </summary>
    public string MkvToolNixFolder { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether a name written into a file also sets the track's commentary flag.
    /// </summary>
    public bool SetCommentaryFlag { get; set; } = true;

    /// <summary>
    /// Gets or sets the name a commentary track is given. <c>{people}</c> stands for the people on the track;
    /// with none known the name is "Commentary".
    /// </summary>
    public string NamePattern { get; set; } = DefaultNamePattern;

    /// <summary>
    /// Gets or sets the words that make a track's name generic: a name of only these words, compared
    /// without case, looks unnamed.
    /// </summary>
    /// <remarks>Until it is set it is the default list; <see cref="HasGenericNameWords"/> tells a list that was never set
    /// (left out of a JSON body) from one that was.</remarks>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Jellyfin's XML serializer writes the settings file; an array round-trips there.")]
    public string[] GenericNameWords
    {
        get => _genericNameWords ??= DefaultGenericNameWords;
        set => _genericNameWords = value;
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="GenericNameWords"/> was set to a list (read from the settings file or a
    /// JSON body, or set in code) rather than left out or set to null.
    /// </summary>
    [JsonIgnore]
    [XmlIgnore]
    internal bool HasGenericNameWords => _genericNameWords is not null;

    /// <summary>
    /// Gets or sets how often the local check for unnamed commentary tracks runs: <see cref="ScanWeekly"/> (the default),
    /// <see cref="ScanDaily"/> or <see cref="ScanManual"/>.
    /// </summary>
    public string CandidateScanSchedule { get; set; } = ScanWeekly;

    /// <summary>
    /// Gets or sets the Anthropic API key the AI research uses; empty when none is set. Write-only: never in any
    /// JSON, so no API returns it, and never logged.
    /// </summary>
    [JsonIgnore]
    public string AnthropicApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Claude model the AI research uses.
    /// </summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>
    /// Gets or sets the most web searches the AI research may run for one item.
    /// </summary>
    public int MaxSearchesPerItem { get; set; } = 8;

    /// <summary>
    /// Gets or sets the most the AI research may spend in a calendar month, in US dollars.
    /// </summary>
    public decimal MonthlyCapUsd { get; set; } = 10m;

    /// <summary>
    /// Gets or sets a value indicating whether high-confidence AI proposals are applied without review.
    /// </summary>
    public bool AutoApply { get; set; }

    /// <summary>
    /// Gets or sets where an automatically applied name goes: <see cref="TargetJellyfin"/> (the default) or
    /// <see cref="TargetFile"/>.
    /// </summary>
    public string AutoApplyTarget { get; set; } = TargetJellyfin;

    /// <summary>
    /// Gets or sets the lowest confidence, from 0.5 to 1, at which an AI proposal is applied without review.
    /// </summary>
    public double AutoApplyMinConfidence { get; set; } = 0.85;

    /// <summary>
    /// Gets or sets a value indicating whether the plugin's script is added to every page of the web client, which brings
    /// the <b>Rename audio tracks…</b> entry and its dialog. Read on every page load, so it applies without a restart; off,
    /// <c>index.html</c> is left exactly as it is, and the Dashboard page and the API still work.
    /// </summary>
    public bool EnableWebUi { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the server records the reports browsers send when a jellyfin-web element the
    /// script relies on is missing: one warning in the server log per element and web version, and the list in the
    /// Diagnostics. Browsers warn in their console either way.
    /// </summary>
    public bool ReportWebAnchorProblems { get; set; } = true;
}
