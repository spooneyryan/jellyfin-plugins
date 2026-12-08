using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Files;

namespace Jellyfin.Plugin.TrackNames.Settings;

/// <summary>
/// The settings' rules, the same for both ways a save arrives: the Settings tab's (<see cref="SettingsService"/>, where a
/// refused value is a 400 and nothing is saved) and Jellyfin's own <c>POST /Plugins/{id}/Configuration</c>
/// (<see cref="Plugin.UpdateConfiguration"/>, where a refused field keeps its saved value). Each rule returns null for a
/// value it takes, with the value in its saved form, or the sentence that says why not; no sentence quotes the API key
/// or a folder.
/// </summary>
internal static partial class SettingsRules
{
    /// <summary>The longest <see cref="PluginConfiguration.NamePattern"/>.</summary>
    internal const int MaxNamePatternLength = 120;

    /// <summary>The longest generic word.</summary>
    internal const int MaxWordLength = 40;

    /// <summary>The most generic words.</summary>
    internal const int MaxWords = 200;

    /// <summary>The longest folder path.</summary>
    internal const int MaxFolderLength = 1024;

    /// <summary>The longest API key the setting takes.</summary>
    internal const int MaxApiKeyLength = 512;

    /// <summary>The fewest web searches per item.</summary>
    internal const int MinSearches = 1;

    /// <summary>The most web searches per item.</summary>
    internal const int MaxSearches = 20;

    /// <summary>The highest monthly cap, in US dollars.</summary>
    internal const decimal MaxMonthlyCapUsd = 1000m;

    /// <summary>The lowest confidence at which a proposal may be applied without review.</summary>
    internal const double MinAutoApplyConfidence = 0.5;

    private const string FolderRefusedWindows = @"MkvToolNixFolder must be empty, to find MKVToolNix, or a full folder path on a local drive such as C:\Program Files\MKVToolNix: not a share, a device path or a relative path.";

    private const string FolderRefusedElsewhere = "MkvToolNixFolder must be empty, to find MKVToolNix, or a full folder path on a local disk such as /usr/bin: not a network mount or a relative path.";

    private static readonly string[] Schedules = [PluginConfiguration.ScanWeekly, PluginConfiguration.ScanDaily, PluginConfiguration.ScanManual];

    private static readonly string[] Targets = [PluginConfiguration.TargetJellyfin, PluginConfiguration.TargetFile];

    private static readonly SearchValues<char> FolderForbidden = SearchValues.Create("?*\"<>|");

    private static readonly Lock Saving = new();

    /// <summary>
    /// Runs a save of the settings, both ways, from reading the saved settings to writing them, one at a time: a save
    /// through Jellyfin keeps the stored API key, which a Settings tab save may be replacing at the same time.
    /// </summary>
    /// <typeparam name="T">What the save returns.</typeparam>
    /// <param name="save">The save.</param>
    /// <returns>What the save returned.</returns>
    internal static T OneSaveAtATime<T>(Func<T> save)
    {
        lock (Saving)
        {
            return save();
        }
    }

    /// <summary>
    /// Checks the MKVToolNix folder, since a program will run from it: empty (find it), or a full local path. On Windows
    /// that is a path on a drive letter, either slash (saved with backslashes); refused are a relative path, a device or NT
    /// path (<c>\?\</c>, <c>\.\</c>, <c>\??\</c>, either slash), a network share (<c>\server\share</c>) and a mapped
    /// network drive. Elsewhere it is a path from <c>/</c>, not <c>//</c> and without a backslash, and on Linux not in a
    /// network mount. A trailing slash is dropped. A drive or mount whose type can't be told isn't refused: MKVToolNix is
    /// looked for there later, and its version checked before it runs.
    /// </summary>
    /// <param name="value">The value given.</param>
    /// <param name="folder">The folder in its saved form.</param>
    /// <param name="isNetworkDrive">Whether a folder's drive is on the network, given the drive's root (<c>X:\</c>) on
    /// Windows, the folder elsewhere; by default the system says: Windows knows its mappings without connecting to the
    /// share, Linux lists its mounts (<see cref="Mounts"/>), and elsewhere none counts.</param>
    /// <param name="windows">Whether the server runs on Windows; by default the operating system says.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Folder(string? value, out string folder, Func<string, bool>? isNetworkDrive = null, bool? windows = null)
    {
        folder = string.Empty;
        if (value is null)
        {
            return "MkvToolNixFolder must be empty or a full folder path; it was null.";
        }

        var candidate = value.Trim();
        if (candidate.Length == 0)
        {
            return null;
        }

        var onWindows = windows ?? OperatingSystem.IsWindows();
        var refused = onWindows ? FolderRefusedWindows : FolderRefusedElsewhere;
        if (candidate.Length > MaxFolderLength || candidate.Any(char.IsControl))
        {
            return refused;
        }

        string saved;
        string drive;
        if (onWindows)
        {
            candidate = candidate.Replace('/', '\\');
            if (candidate.IndexOfAny(FolderForbidden) >= 0 || candidate.Length < 3 || !char.IsAsciiLetter(candidate[0])
                || candidate[1] != ':' || candidate[2] != '\\' || candidate.IndexOf(':', 2) >= 0)
            {
                return refused;
            }

            saved = candidate.Length > 3 ? candidate.TrimEnd('\\') : candidate;
            drive = candidate[..3];
        }
        else
        {
            if (candidate[0] != '/' || candidate.StartsWith("//", StringComparison.Ordinal) || candidate.Contains('\\', StringComparison.Ordinal))
            {
                return refused;
            }

            saved = candidate.Length > 1 ? candidate.TrimEnd('/') : candidate;
            drive = saved;
        }

        bool network;
        try
        {
            network = (isNetworkDrive ?? (onWindows ? DefaultIsNetworkDrive : DefaultIsNetworkMount))(drive);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            network = false;
        }

        if (network)
        {
            return refused;
        }

        folder = saved;
        return null;
    }

    /// <summary>
    /// Checks the name pattern: 1 to <see cref="MaxNamePatternLength"/> characters on one line, trimmed.
    /// </summary>
    /// <param name="value">The value given.</param>
    /// <param name="pattern">The pattern in its saved form.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? NamePattern(string? value, out string pattern)
    {
        pattern = (value ?? string.Empty).Trim();
        if (pattern.Length == 0 || pattern.Length > MaxNamePatternLength || pattern.Any(char.IsControl))
        {
            pattern = string.Empty;
            return string.Create(CultureInfo.InvariantCulture, $"NamePattern must be 1 to {MaxNamePatternLength} characters on one line, such as \"{PluginConfiguration.DefaultNamePattern}\".");
        }

        return null;
    }

    /// <summary>
    /// Checks the generic words: a list (an empty one too) of words without spaces, each at most
    /// <see cref="MaxWordLength"/> characters, at most <see cref="MaxWords"/>; empty entries and repeats (ignoring case)
    /// are dropped.
    /// </summary>
    /// <param name="values">The list given.</param>
    /// <param name="words">The words in their saved form.</param>
    /// <returns>Null, or why the list is refused.</returns>
    internal static string? Words(IEnumerable<string?>? values, out string[] words)
    {
        words = [];
        if (values is null)
        {
            return "GenericNameWords must be a list of words; it was missing or null.";
        }

        var kept = new List<string>();
        foreach (var raw in values)
        {
            var word = (raw ?? string.Empty).Trim();
            if (word.Length == 0)
            {
                continue;
            }

            if (word.Length > MaxWordLength || word.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return string.Create(CultureInfo.InvariantCulture, $"GenericNameWords takes one word per entry, each at most {MaxWordLength} characters with no spaces: \"{Shorten(word)}\" isn't one.");
            }

            if (!kept.Contains(word, StringComparer.OrdinalIgnoreCase))
            {
                kept.Add(word);
            }
        }

        if (kept.Count > MaxWords)
        {
            return string.Create(CultureInfo.InvariantCulture, $"GenericNameWords holds at most {MaxWords} words.");
        }

        words = [.. kept];
        return null;
    }

    /// <summary>Checks the candidate scan's schedule: Weekly, Daily or Manual, in any case.</summary>
    /// <param name="value">The value given.</param>
    /// <param name="schedule">The schedule in its saved form.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Schedule(string? value, out string schedule) => OneOf(nameof(PluginConfiguration.CandidateScanSchedule), value, Schedules, out schedule);

    /// <summary>Checks where an automatic rename goes: Jellyfin or File, in any case.</summary>
    /// <param name="value">The value given.</param>
    /// <param name="target">The target in its saved form.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Target(string? value, out string target) => OneOf(nameof(PluginConfiguration.AutoApplyTarget), value, Targets, out target);

    /// <summary>Checks the model id: letters, digits and <c>. _ : @ / -</c>, at most 100 characters, trimmed.</summary>
    /// <param name="value">The value given.</param>
    /// <param name="model">The model in its saved form.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Model(string? value, out string model)
    {
        model = (value ?? string.Empty).Trim();
        if (!ModelId().IsMatch(model))
        {
            model = string.Empty;
            return "Model must be a model id such as claude-opus-5-5: letters, digits, '.', '-', '_', ':', '@' or '/', at most 100 characters.";
        }

        return null;
    }

    /// <summary>Checks the web searches per item: <see cref="MinSearches"/> to <see cref="MaxSearches"/>.</summary>
    /// <param name="value">The value given.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Searches(int value)
        => value is < MinSearches or > MaxSearches
            ? string.Create(CultureInfo.InvariantCulture, $"MaxSearchesPerItem must be a whole number from {MinSearches} to {MaxSearches}.")
            : null;

    /// <summary>Checks the monthly cap: 0 to <see cref="MaxMonthlyCapUsd"/> dollars, in whole cents.</summary>
    /// <param name="value">The value given.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Cap(decimal value)
        => value < 0 || value > MaxMonthlyCapUsd || decimal.Round(value, 2) != value
            ? string.Create(CultureInfo.InvariantCulture, $"MonthlyCapUsd must be an amount in dollars and cents from 0 to {MaxMonthlyCapUsd:0}.")
            : null;

    /// <summary>
    /// Checks the lowest confidence for applying without review: <see cref="MinAutoApplyConfidence"/> to 1. Below that a
    /// proposal is a guess, which always waits for review.
    /// </summary>
    /// <param name="value">The value given.</param>
    /// <returns>Null, or why the value is refused.</returns>
    internal static string? Confidence(double value)
        => !double.IsFinite(value) || value < MinAutoApplyConfidence || value > 1
            ? string.Create(CultureInfo.InvariantCulture, $"AutoApplyMinConfidence must be a number from {MinAutoApplyConfidence:0.0#} to 1, such as 0.85.")
            : null;

    /// <summary>
    /// Checks a new API key: one word of at most <see cref="MaxApiKeyLength"/> characters, trimmed. The sentence never
    /// quotes it.
    /// </summary>
    /// <param name="value">The key given.</param>
    /// <param name="key">The key in its saved form.</param>
    /// <returns>Null, or why the key is refused.</returns>
    internal static string? ApiKey(string value, out string key)
    {
        key = (value ?? string.Empty).Trim();
        if (key.Length == 0 || key.Length > MaxApiKeyLength || key.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            key = string.Empty;
            return string.Create(CultureInfo.InvariantCulture, $"AnthropicApiKey must be one word of at most {MaxApiKeyLength} characters, with no spaces; check what was pasted.");
        }

        return null;
    }

    /// <summary>
    /// Checks the settings Jellyfin's own <c>POST /Plugins/{id}/Configuration</c> would save, field by field, against the
    /// saved ones: a field its rule takes is saved in its saved form, a refused one keeps its saved value, and the API key
    /// is always the saved one (no JSON carries it).
    /// </summary>
    /// <param name="saved">The settings saved now.</param>
    /// <param name="incoming">The settings Jellyfin read from the request.</param>
    /// <param name="refused">Each refused field with why, in the settings' order.</param>
    /// <returns>The settings to save.</returns>
    internal static PluginConfiguration CheckJellyfinSave(PluginConfiguration saved, PluginConfiguration incoming, out IReadOnlyList<(string Field, string Reason)> refused)
    {
        var problems = new List<(string Field, string Reason)>();
        var next = Copy(saved);
        void Take<T>(string field, string? problem, T value, Action<T> set)
        {
            if (problem is null)
            {
                set(value);
            }
            else
            {
                problems.Add((field, problem));
            }
        }

        next.EnableContextMenu = incoming.EnableContextMenu;
        Take(nameof(PluginConfiguration.MkvToolNixFolder), Folder(incoming.MkvToolNixFolder, out var folder), folder, v => next.MkvToolNixFolder = v);
        next.SetCommentaryFlag = incoming.SetCommentaryFlag;
        Take(nameof(PluginConfiguration.NamePattern), NamePattern(incoming.NamePattern, out var pattern), pattern, v => next.NamePattern = v);
        Take(nameof(PluginConfiguration.GenericNameWords), Words(incoming.HasGenericNameWords ? incoming.GenericNameWords : null, out var words), words, v => next.GenericNameWords = v);
        Take(nameof(PluginConfiguration.CandidateScanSchedule), Schedule(incoming.CandidateScanSchedule, out var schedule), schedule, v => next.CandidateScanSchedule = v);
        Take(nameof(PluginConfiguration.Model), Model(incoming.Model, out var model), model, v => next.Model = v);
        Take(nameof(PluginConfiguration.MaxSearchesPerItem), Searches(incoming.MaxSearchesPerItem), incoming.MaxSearchesPerItem, v => next.MaxSearchesPerItem = v);
        Take(nameof(PluginConfiguration.MonthlyCapUsd), Cap(incoming.MonthlyCapUsd), incoming.MonthlyCapUsd, v => next.MonthlyCapUsd = v);
        next.AutoApply = incoming.AutoApply;
        Take(nameof(PluginConfiguration.AutoApplyTarget), Target(incoming.AutoApplyTarget, out var target), target, v => next.AutoApplyTarget = v);
        Take(nameof(PluginConfiguration.AutoApplyMinConfidence), Confidence(incoming.AutoApplyMinConfidence), incoming.AutoApplyMinConfidence, v => next.AutoApplyMinConfidence = v);
        next.EnableWebUi = incoming.EnableWebUi;
        next.ReportWebAnchorProblems = incoming.ReportWebAnchorProblems;
        next.AnthropicApiKey = saved.AnthropicApiKey;
        refused = problems;
        return next;
    }

    /// <summary>
    /// Copies every setting, the API key included, into a new instance (with its own word list).
    /// </summary>
    /// <param name="source">The settings.</param>
    /// <returns>The copy.</returns>
    internal static PluginConfiguration Copy(PluginConfiguration source) => new()
    {
        EnableContextMenu = source.EnableContextMenu,
        MkvToolNixFolder = source.MkvToolNixFolder,
        SetCommentaryFlag = source.SetCommentaryFlag,
        NamePattern = source.NamePattern,
        GenericNameWords = [.. source.GenericNameWords ?? []],
        CandidateScanSchedule = source.CandidateScanSchedule,
        AnthropicApiKey = source.AnthropicApiKey,
        Model = source.Model,
        MaxSearchesPerItem = source.MaxSearchesPerItem,
        MonthlyCapUsd = source.MonthlyCapUsd,
        AutoApply = source.AutoApply,
        AutoApplyTarget = source.AutoApplyTarget,
        AutoApplyMinConfidence = source.AutoApplyMinConfidence,
        EnableWebUi = source.EnableWebUi,
        ReportWebAnchorProblems = source.ReportWebAnchorProblems
    };

    /// <summary>
    /// Lists the fields that differ, by name; the API key as <c>AnthropicApiKey (set)</c>, <c>(replaced)</c> or
    /// <c>(removed)</c>, never its value.
    /// </summary>
    /// <param name="before">The saved settings.</param>
    /// <param name="after">The changed copy.</param>
    /// <returns>The field names, in the settings' order.</returns>
    internal static IReadOnlyList<string> ChangedFields(PluginConfiguration before, PluginConfiguration after)
    {
        var fields = new List<string>();
        void Check(string name, bool same)
        {
            if (!same)
            {
                fields.Add(name);
            }
        }

        Check(nameof(PluginConfiguration.EnableContextMenu), before.EnableContextMenu == after.EnableContextMenu);
        Check(nameof(PluginConfiguration.MkvToolNixFolder), string.Equals(before.MkvToolNixFolder, after.MkvToolNixFolder, StringComparison.Ordinal));
        Check(nameof(PluginConfiguration.SetCommentaryFlag), before.SetCommentaryFlag == after.SetCommentaryFlag);
        Check(nameof(PluginConfiguration.NamePattern), string.Equals(before.NamePattern, after.NamePattern, StringComparison.Ordinal));
        Check(nameof(PluginConfiguration.GenericNameWords), (before.GenericNameWords ?? []).SequenceEqual(after.GenericNameWords ?? [], StringComparer.Ordinal));
        Check(nameof(PluginConfiguration.CandidateScanSchedule), string.Equals(before.CandidateScanSchedule, after.CandidateScanSchedule, StringComparison.Ordinal));
        if (!string.Equals(before.AnthropicApiKey, after.AnthropicApiKey, StringComparison.Ordinal))
        {
            fields.Add(nameof(PluginConfiguration.AnthropicApiKey) + (!IsKeySet(after) ? " (removed)" : IsKeySet(before) ? " (replaced)" : " (set)"));
        }

        Check(nameof(PluginConfiguration.Model), string.Equals(before.Model, after.Model, StringComparison.Ordinal));
        Check(nameof(PluginConfiguration.MaxSearchesPerItem), before.MaxSearchesPerItem == after.MaxSearchesPerItem);
        Check(nameof(PluginConfiguration.MonthlyCapUsd), before.MonthlyCapUsd == after.MonthlyCapUsd);
        Check(nameof(PluginConfiguration.AutoApply), before.AutoApply == after.AutoApply);
        Check(nameof(PluginConfiguration.AutoApplyTarget), string.Equals(before.AutoApplyTarget, after.AutoApplyTarget, StringComparison.Ordinal));
        Check(nameof(PluginConfiguration.AutoApplyMinConfidence), before.AutoApplyMinConfidence.Equals(after.AutoApplyMinConfidence));
        Check(nameof(PluginConfiguration.EnableWebUi), before.EnableWebUi == after.EnableWebUi);
        Check(nameof(PluginConfiguration.ReportWebAnchorProblems), before.ReportWebAnchorProblems == after.ReportWebAnchorProblems);
        return fields;
    }

    /// <summary>Gets whether an API key is saved.</summary>
    /// <param name="configuration">The settings.</param>
    /// <returns>True when one is.</returns>
    internal static bool IsKeySet(PluginConfiguration configuration) => !string.IsNullOrEmpty(configuration.AnthropicApiKey);

    private static string? OneOf(string field, string? value, string[] known, out string match)
    {
        match = known.FirstOrDefault(k => string.Equals(k, (value ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        return match.Length > 0 ? null : $"{field} must be {string.Join(" or ", known)}.";
    }

    private static string Shorten(string text) => text.Length <= MaxWordLength + 10 ? text : text[..(MaxWordLength + 10)] + "…";

    private static bool DefaultIsNetworkDrive(string root) => OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network;

    private static bool DefaultIsNetworkMount(string folder) => OperatingSystem.IsLinux() && Mounts.DriveTypeOf(folder) == DriveType.Network;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:@/-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex ModelId();
}
