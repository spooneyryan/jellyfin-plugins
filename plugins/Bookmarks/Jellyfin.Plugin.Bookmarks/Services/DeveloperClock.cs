using System;
using Jellyfin.Plugin.Bookmarks.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Bookmarks.Services;

/// <summary>
/// The clock of the kit's record lifecycle in a build with the developer demos (<c>KitOptions.Clock</c>): the system
/// clock, moved on by the setting <c>DeveloperClockOffsetDays</c>, so a sandbox can check that detached records move to
/// the archive after <c>DetachedRetentionDays</c> without waiting days. Compiled only with <c>IncludeKitDemos</c>
/// (<c>KitDemos.props</c>); a build without the demos runs on the kit's default, the system clock.
/// </summary>
internal sealed class DeveloperClock : TimeProvider
{
    /// <summary>The largest offset honoured, in days.</summary>
    public const int MaxOffsetDays = 3650;

    private readonly Func<int> _offsetDays;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeveloperClock"/> class.
    /// </summary>
    /// <param name="offsetDays">Reads the offset in days, each time the time is asked for.</param>
    public DeveloperClock(Func<int> offsetDays)
    {
        ArgumentNullException.ThrowIfNull(offsetDays);
        _offsetDays = offsetDays;
    }

    /// <summary>
    /// Gets a value indicating whether this build honours the offset: always, since only a build with the developer demos
    /// has this class. The library demo reports it (<c>ClockOffsetHonoured</c>) for its sandbox probe.
    /// </summary>
    public static bool IsHonoured => true;

    /// <summary>
    /// Creates the lifecycle's clock for the plugin's services: a <see cref="DeveloperClock"/> over the setting.
    /// </summary>
    /// <param name="services">The server's services.</param>
    /// <returns>The clock.</returns>
    public static TimeProvider For(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var configuration = services.GetRequiredService<IPluginConfigurationProvider>();
        return new DeveloperClock(() => configuration.GetConfiguration().DeveloperClockOffsetDays);
    }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromDays(Math.Clamp(_offsetDays(), 0, MaxOffsetDays));
}
