using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Configuration;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Keeps the scan task's triggers in line with the <c>CandidateScanSchedule</c> setting: one weekly trigger, one daily
/// trigger, or none (by hand only). The day and time can be changed on Jellyfin's Scheduled Tasks page; the kind of
/// schedule follows the setting, so triggers of another kind are replaced by the setting's.
/// </summary>
internal static class CandidateScanSchedule
{
    /// <summary>The default day of a weekly scan.</summary>
    public const DayOfWeek Day = DayOfWeek.Sunday;

    /// <summary>The default time of day: 04:30, after the other plugins' maintenance (03:10 to 04:00).</summary>
    public static readonly TimeSpan TimeOfDay = new(4, 30, 0);

    /// <summary>
    /// Gets the triggers a schedule starts with.
    /// </summary>
    /// <param name="schedule">The setting's value.</param>
    /// <returns>The triggers.</returns>
    public static IReadOnlyList<TaskTriggerInfo> DefaultTriggers(string? schedule) => Normalize(schedule) switch
    {
        PluginConfiguration.ScanDaily => [new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeOfDay.Ticks }],
        PluginConfiguration.ScanManual => [],
        _ => [new TaskTriggerInfo { Type = TaskTriggerInfoType.WeeklyTrigger, DayOfWeek = Day, TimeOfDayTicks = TimeOfDay.Ticks }]
    };

    /// <summary>
    /// Gets whether triggers fit a schedule: exactly one weekly, exactly one daily, or none.
    /// </summary>
    /// <param name="triggers">The task's triggers.</param>
    /// <param name="schedule">The setting's value.</param>
    /// <returns>Whether they fit.</returns>
    public static bool Fits(IReadOnlyList<TaskTriggerInfo>? triggers, string? schedule)
    {
        var list = triggers ?? [];
        return Normalize(schedule) switch
        {
            PluginConfiguration.ScanDaily => list.Count == 1 && list[0].Type == TaskTriggerInfoType.DailyTrigger,
            PluginConfiguration.ScanManual => list.Count == 0,
            _ => list.Count == 1 && list[0].Type == TaskTriggerInfoType.WeeklyTrigger
        };
    }

    /// <summary>
    /// Sets the scan task's triggers to the setting's when they don't fit it.
    /// </summary>
    /// <param name="taskManager">Jellyfin's task manager.</param>
    /// <param name="schedule">The setting's value.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>Whether the triggers were changed.</returns>
    public static bool Apply(ITaskManager taskManager, string? schedule, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(taskManager);
        ArgumentNullException.ThrowIfNull(logger);
        var worker = taskManager.ScheduledTasks.FirstOrDefault(w => string.Equals(w.ScheduledTask?.Key, FindCandidatesTask.TaskKey, StringComparison.Ordinal));
        if (worker is null || Fits(worker.Triggers, schedule))
        {
            return false;
        }

        worker.Triggers = [.. DefaultTriggers(schedule)];
        logger.LogInformation("Track Names set the scan for unnamed commentary tracks to run {Schedule}", Normalize(schedule) switch
        {
            PluginConfiguration.ScanDaily => "daily",
            PluginConfiguration.ScanManual => "only when run by hand",
            _ => "weekly"
        });
        return true;
    }

    private static string Normalize(string? schedule)
        => string.Equals(schedule, PluginConfiguration.ScanDaily, StringComparison.OrdinalIgnoreCase) ? PluginConfiguration.ScanDaily
            : string.Equals(schedule, PluginConfiguration.ScanManual, StringComparison.OrdinalIgnoreCase) ? PluginConfiguration.ScanManual
            : PluginConfiguration.ScanWeekly;
}
