using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Kit.Hosting;

/// <summary>
/// The ABI guard, the first statement of every plugin's <c>RegisterServices</c>.
/// </summary>
/// <remarks>
/// <para>Jellyfin's loader has no ABI ceiling: it marks a plugin supported whenever the server is at least its
/// <c>targetAbi</c> (<c>PluginManager.cs</c>, <c>_appVersion >= targetAbi</c>, in 10.11.5 and 12.4), so a 10.11 build
/// would load Active on 12 and fail only when it calls a changed API.
/// The guard compares <c>IApplicationHost.ApplicationVersion</c> with the compiled <see cref="KitBuild.JellyfinTarget"/>:
/// a <c>10.11</c> build accepts any 10.11.x server, a <c>12</c> build any 12.x server.</para>
/// <para>On a mismatch, or when the check itself fails, it logs one Error and registers nothing but
/// <see cref="KitAbiStatus"/>: no startup filter, hosted service, event consumer or store. What Jellyfin finds without DI
/// is covered elsewhere: controllers carry <see cref="Api.KitAbiGateAttribute"/>, and scheduled tasks check the status.</para>
/// <para>It also runs the duplicate guard (<see cref="KitDuplicateGuard"/>): a copy that stands down because another copy
/// of the plugin was loaded too is inert in the same way, with one Warning instead of the Error.</para>
/// </remarks>
internal static class KitAbiGuard
{
    /// <summary>The logger component name (<see cref="KitOptions.GetLoggerCategory"/>).</summary>
    public const string LoggerComponent = "AbiGuard";

    // Which Jellyfin line's rule for superseded copies the duplicate guard applies.
#if JELLYFIN_12
    private const bool Jellyfin12Rules = true;
#else
    private const bool Jellyfin12Rules = false;
#endif

    /// <summary>
    /// Evaluates the guard and registers <see cref="KitAbiStatus"/>. Never throws.
    /// </summary>
    /// <param name="services">The server's service collection.</param>
    /// <param name="applicationHost">The server.</param>
    /// <param name="options">The plugin's kit options.</param>
    /// <param name="logError">Where the one Error goes (category, message); defaults to <see cref="KitStartupLog.Error"/>.</param>
    /// <returns><c>true</c> when the plugin may register the rest of its services; <c>false</c> when it must return at once.</returns>
    public static bool Register(
        IServiceCollection services,
        IServerApplicationHost applicationHost,
        KitOptions options,
        Action<string, string>? logError = null)
        => RegisterAt(services, applicationHost, options, logError, logWarning: null, assemblyPath: null);

    /// <summary>
    /// Evaluates the ABI guard and the duplicate guard (<see cref="KitDuplicateGuard"/>) and registers
    /// <see cref="KitAbiStatus"/>, plus <see cref="KitDuplicateRemoval"/> when this is the highest of several copies. Never
    /// throws.
    /// </summary>
    /// <param name="services">The server's service collection.</param>
    /// <param name="applicationHost">The server.</param>
    /// <param name="options">The plugin's kit options.</param>
    /// <param name="logError">Where the ABI guard's Error goes; defaults to <see cref="KitStartupLog.Error"/>.</param>
    /// <param name="logWarning">Where the duplicate guard's Warning goes; defaults to <see cref="KitStartupLog.Warning"/>.</param>
    /// <param name="assemblyPath">For tests: the assembly file to inspect instead of the plugin's own. The process-wide
    /// <see cref="KitDuplicateGuard.IsStandingDown"/> is only set for the plugin's own assembly.</param>
    /// <returns><c>true</c> when the plugin may register the rest of its services; <c>false</c> when it must return at once.</returns>
    internal static bool RegisterAt(
        IServiceCollection services,
        IServerApplicationHost applicationHost,
        KitOptions options,
        Action<string, string>? logError,
        Action<string, string>? logWarning,
        string? assemblyPath)
    {
        try
        {
            Version? server = null;
            var status = Evaluate(options.PluginName, () => KitBuild.JellyfinTarget, () => server = ReadServerVersion(applicationHost));
            if (!status.IsActive)
            {
                (logError ?? LogWithStartupLog)(options.GetLoggerCategory(LoggerComponent), status.Message);
            }

            var path = assemblyPath ?? ReadLocation(options);
            var verdict = InspectDuplicates(services, options, path, server, status.IsActive, logWarning ?? LogWarningWithStartupLog);
            if (verdict.Own is { } own && verdict.ToRemove.Count > 0)
            {
                var fileName = System.IO.Path.GetFileName(path!);
                services.AddSingleton<IHostedService>(provider => new KitDuplicateRemoval(provider, applicationHost, options, own, fileName, verdict.ToRemove));
            }

            if (verdict.HasSiblings && verdict.StandsDown)
            {
                if (status.IsActive)
                {
                    (logWarning ?? LogWarningWithStartupLog)(options.GetLoggerCategory(KitDuplicateGuard.LoggerComponent), verdict.Message);
                }

                status = status.AsDuplicate(verdict.Message);
                if (assemblyPath is null)
                {
                    KitDuplicateGuard.MarkStandingDown();
                }
            }

            services.AddSingleton(status);
            return status.IsActive;
        }
        catch (Exception ex)
        {
            // Only reachable if the service collection or the logger threw; stay inert rather than half registered, and
            // try once to say so (KitStartupLog never throws).
            KitStartupLog.Error(KitOptions.FallbackLoggerCategory + "." + LoggerComponent, RegistrationFailedMessage(options?.PluginName, ex));
            return false;
        }
    }

    // The duplicate guard's verdict; a failure to read the plugins folder counts as no other copy, with one Warning.
    private static KitDuplicateVerdict InspectDuplicates(IServiceCollection services, KitOptions options, string? assemblyPath, Version? server, bool active, Action<string, string> logWarning)
    {
        if (string.IsNullOrEmpty(assemblyPath) || server is null)
        {
            return KitDuplicateVerdict.None;
        }

        try
        {
            return KitDuplicateGuard.Inspect(options.PluginName, assemblyPath, options.PluginId, server, active, Jellyfin12Rules, ReadLoadedFolders(services));
        }
        catch (Exception ex)
        {
            logWarning(
                options.GetLoggerCategory(KitDuplicateGuard.LoggerComponent),
                $"{options.PluginName} couldn't check the plugins folder for another copy of itself ({ex.GetType().Name}: {ex.Message}); it runs as usual.");
            return KitDuplicateVerdict.None;
        }
    }

    // Which plugin folders Jellyfin loaded at this start, from its own plugin manager: Jellyfin registers it, and has
    // loaded every plugin's assemblies, before the plugins' registrators run (ApplicationHost.Init). Null when it isn't
    // there (tests, another host); the guard then works it out from the folders.
    private static Func<string, bool>? ReadLoadedFolders(IServiceCollection services)
    {
        try
        {
            var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IPluginManager) && !d.IsKeyedService);
            if (descriptor?.ImplementationInstance is not IPluginManager manager)
            {
                return null;
            }

            var loaded = manager.Plugins
                .Where(p => p.IsEnabledAndSupported && p.DllFiles.Count > 0 && !string.IsNullOrEmpty(p.Path))
                .Select(p => p.Path)
                .ToList();
            return folder => loaded.Any(path => KitDuplicateGuard.IsSameFolder(path, folder));
        }
        catch (Exception)
        {
            // An unexpected plugin manager: fall back to reading the folders.
            return null;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the guard let the plugin run. For what Jellyfin creates without the plugin's
    /// registrations (scheduled tasks, post-scan tasks): they return at once when this is <c>false</c>. Without a
    /// registered <see cref="KitAbiStatus"/> the answer is <c>false</c>.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    /// <returns><c>true</c> when the plugin is active.</returns>
    public static bool IsActive(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<KitAbiStatus>() is { IsActive: true };
    }

    /// <summary>
    /// Logs at Debug that a task Jellyfin started did nothing, under <c>&lt;plugin assembly&gt;.Kit.&lt;component&gt;</c>
    /// (an inert build registers no <see cref="KitOptions"/>, so the category comes from the task's assembly). Without a
    /// logger factory nothing is written. Never throws.
    /// </summary>
    /// <param name="services">The server's service provider.</param>
    /// <param name="task">The task's type.</param>
    /// <param name="component">The logger component, for example <c>Maintenance</c>.</param>
    /// <param name="reason">Why it did nothing.</param>
    public static void LogTaskSkipped(IServiceProvider services, Type task, string component, string reason)
    {
        try
        {
            services.GetService<ILoggerFactory>()?
                .CreateLogger($"{task.Assembly.GetName().Name}.Kit.{component}")
                .LogDebug("{Task} did nothing: {Reason}", task.Name, reason);
        }
        catch (Exception)
        {
            // Only a Debug line is lost; the task ends as it would have.
        }
    }

    /// <summary>
    /// Decides whether a build for <paramref name="target"/> runs on the server. A failing check counts as a mismatch.
    /// </summary>
    /// <param name="pluginName">The plugin's display name, for the message.</param>
    /// <param name="target">Reads the compiled target (<see cref="KitBuild.JellyfinTarget"/>).</param>
    /// <param name="serverVersion">Reads the server's version.</param>
    /// <returns>The status.</returns>
    public static KitAbiStatus Evaluate(string pluginName, Func<string> target, Func<Version?> serverVersion)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(serverVersion);

        string? targetText = null;
        string? serverText = null;
        try
        {
            targetText = target();
            var server = serverVersion() ?? throw new InvalidOperationException("The server reported no version.");
            serverText = Format(server);
            return Accepts(targetText, server)
                ? new KitAbiStatus(pluginName, targetText, serverText, true, $"{pluginName} is built for Jellyfin {targetText}; the server is Jellyfin {serverText}.")
                : new KitAbiStatus(
                    pluginName,
                    targetText,
                    serverText,
                    false,
                    $"{pluginName} is built for Jellyfin {targetText}, but the server is Jellyfin {serverText}: the plugin is inactive. "
                    + $"Install the {pluginName} build for Jellyfin {GetLine(server)}.");
        }
        catch (Exception ex)
        {
            return new KitAbiStatus(
                pluginName,
                targetText ?? "unknown",
                serverText,
                false,
                $"{pluginName} couldn't check the server's Jellyfin version ({ex.GetType().Name}: {ex.Message}), so the plugin is inactive. "
                + RestartAdvice(pluginName));
        }
    }

    /// <summary>
    /// Gets a value indicating whether a build for <paramref name="target"/> runs on <paramref name="server"/>:
    /// <c>10.11</c> accepts 10.11.x, <c>12</c> accepts 12.x. Anything else is refused.
    /// </summary>
    /// <param name="target">The compiled target.</param>
    /// <param name="server">The server's version.</param>
    /// <returns><c>true</c> when the build may run.</returns>
    public static bool Accepts(string target, Version server)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(server);

        var parts = target.Split('.');
        if (parts.Length is < 1 or > 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || server.Major != major)
        {
            return false;
        }

        return parts.Length == 1
            || (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) && server.Minor == minor);
    }

    /// <summary>
    /// The Error <see cref="Register"/> writes when registering the plugin's services itself failed.
    /// </summary>
    /// <param name="pluginName">The plugin's display name, when known.</param>
    /// <param name="ex">What failed.</param>
    /// <returns>The message.</returns>
    internal static string RegistrationFailedMessage(string? pluginName, Exception ex)
        => $"{pluginName ?? "A plugin"} couldn't register its services ({ex.GetType().Name}: {ex.Message}), so the plugin is inactive. "
            + RestartAdvice(pluginName ?? "the plugin");

    // The Jellyfin line a build must target to run on this server: 10.x lines are major.minor, later ones major only.
    private static string GetLine(Version server)
        => server.Major == 10
            ? string.Create(CultureInfo.InvariantCulture, $"{server.Major}.{server.Minor}")
            : server.Major.ToString(CultureInfo.InvariantCulture);

    // What an admin can do about a failure that isn't a wrong build: usually a restart; a damaged install, a reinstall.
    private static string RestartAdvice(string pluginName)
        => $"Restart the server. If you see this again after the restart, reinstall {pluginName} from the plugin catalog.";

    private static string Format(Version version) => version.Build >= 0 ? version.ToString(3) : version.ToString();

    // Kept out of Register so that a changed IApplicationHost member fails inside Evaluate's try (it throws when this
    // method is compiled, which happens on its first call) instead of when Register is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Version? ReadServerVersion(IServerApplicationHost applicationHost) => applicationHost.ApplicationVersion;

    private static void LogWithStartupLog(string category, string message) => KitStartupLog.Error(category, message);

    // The plugin assembly's file; none for an assembly not loaded from a file (a test's stand-in), which skips the check.
    private static string? ReadLocation(KitOptions options)
    {
        try
        {
            return options.PluginAssembly.Location;
        }
        catch (NotImplementedException)
        {
            return null;
        }
    }

    private static void LogWarningWithStartupLog(string category, string message) => KitStartupLog.Warning(category, message);
}
