using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AccessRoles.Access;
using Jellyfin.Plugin.AccessRoles.Api.Models;
using Jellyfin.Plugin.AccessRoles.Audit;
using Jellyfin.Plugin.AccessRoles.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AccessRoles.Services;

/// <summary>
/// Notices a change of Access Roles' settings that didn't come through its Settings tab: Jellyfin's own
/// <c>POST /Plugins/{id}/Configuration</c> (administrators and API keys) saves the same configuration without the Settings
/// API's checks, preview and audit line. Such a change is logged (a Warning when it switches a protection off) and audited
/// <c>SettingsChanged</c> with <c>Source</c> <c>PluginConfigurationEndpoint</c>, the caller as the actor when the request
/// is known. A save of the Settings API announces itself first (<see cref="Expect"/>, ended by <see cref="Forget"/>), so
/// it is audited once, by that API.
/// </summary>
internal sealed class AccessRolesSettingsWatch : IDisposable
{
    /// <summary>The <c>Source</c> of a <c>SettingsChanged</c> line for a change through Jellyfin's plugin configuration endpoint.</summary>
    public const string EndpointSource = "PluginConfigurationEndpoint";

    private readonly object _lock = new();
    private readonly IPluginConfigurationProvider _configuration;
    private readonly AccessRolesAuditLog _audit;
    private readonly IServerUsers _users;
    private readonly ILogger _logger;
    private readonly IHttpContextAccessor? _http;
    private AccessRolesSettingsDto? _known;
    private Expectation? _expected;
    private bool _started;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessRolesSettingsWatch"/> class.
    /// </summary>
    /// <param name="configuration">The plugin configuration.</param>
    /// <param name="audit">The audit log.</param>
    /// <param name="users">The server's users, for the actor's name.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="http">The current request, for the actor; <c>null</c> audits the plugin as the actor.</param>
    public AccessRolesSettingsWatch(IPluginConfigurationProvider configuration, AccessRolesAuditLog audit, IServerUsers users, ILogger logger, IHttpContextAccessor? http = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _audit = audit;
        _users = users;
        _logger = logger;
        _http = http;
    }

    /// <summary>Gets the audit write of the last change noticed (for the tests).</summary>
    internal Task LastAudit { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Starts watching: the settings as they are now are the baseline, and a save announced before the start is no longer
    /// expected (its event had no handler). Called at the plugin's start; a second call does nothing.
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            _known = AccessRolesSettingsService.Read(_configuration.GetConfiguration());
            _expected = null;
        }

        _configuration.Changed += OnChanged;
    }

    /// <summary>
    /// Announces a save of the Settings API: the change it makes is that API's own, audited there. Only a change event
    /// whose settings are <paramref name="after"/> is taken as that save's, so another save's event before it (Jellyfin's
    /// endpoint between this call and the save) is still noticed. The caller hands the result to <see cref="Forget"/> once
    /// its save has returned or thrown.
    /// </summary>
    /// <param name="after">The settings the save leaves.</param>
    /// <returns>The expectation, for <see cref="Forget"/>.</returns>
    public Expectation Expect(AccessRolesSettingsDto after)
    {
        ArgumentNullException.ThrowIfNull(after);
        var expectation = new Expectation(after);
        lock (_lock)
        {
            _expected = expectation;
        }

        return expectation;
    }

    /// <summary>
    /// Ends an expectation of <see cref="Expect"/> once its save has returned or thrown. The plugin's configuration raises
    /// the change event inside the save, so an expectation still there at this point saw no event of its own: it is
    /// dropped, and no later save is taken for it. When the save threw, the new settings may already be in memory without
    /// an event; the settings as they are now then become the baseline, so that change isn't reported later as one made
    /// outside the Settings tab.
    /// </summary>
    /// <param name="expectation">What <see cref="Expect"/> returned.</param>
    /// <param name="saveFailed">Whether the save threw.</param>
    public void Forget(Expectation expectation, bool saveFailed)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        lock (_lock)
        {
            if (ReferenceEquals(_expected, expectation))
            {
                _expected = null;
            }

            if (saveFailed && _started)
            {
                _known = AccessRolesSettingsService.Read(_configuration.GetConfiguration());
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _configuration.Changed -= OnChanged;

    // Runs inside the plugin's ConfigurationChanged, after the save: it never throws, so the request that saved isn't
    // answered with an error for a saved change, and the handlers after this one (the library sync's) still run.
    private void OnChanged(object? sender, EventArgs e)
    {
        try
        {
            Notice();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Access Roles couldn't check a change of its settings for a change made outside its Settings tab; the change itself is saved");
        }
    }

    private void Notice()
    {
        List<AccessRolesSettingChangeDto> changes;
        AccessRolesSettingsDto before;
        AccessRolesSettingsDto now;
        lock (_lock)
        {
            now = AccessRolesSettingsService.Read(_configuration.GetConfiguration());
            before = _known ?? now;
            _known = now;
            if (_expected is { } expected && AccessRolesSettingsService.Changes(expected.Settings, now).Count == 0)
            {
                // The Settings API's own save, audited by that API.
                _expected = null;
                return;
            }

            changes = AccessRolesSettingsService.Changes(before, now);
        }

        if (changes.Count == 0)
        {
            return;
        }

        var caller = _http?.HttpContext?.User;
        var actor = caller?.Identity?.IsAuthenticated == true ? AuditActor.Of(caller, NameOf) : AuditActor.System;
        var names = string.Join(", ", changes.Select(c => c.Name));
        var off = AccessRolesSettingsService.ProtectionsOff(before, now);
        if (off.Count > 0)
        {
            _logger.LogWarning(
                "Access Roles' settings were changed outside its Settings tab (Jellyfin's plugin configuration endpoint) by {ActorKind} {ActorUserId}, switching protections off ({Off}); changed: {Names}",
                actor.Kind,
                actor.UserId,
                string.Join(", ", off),
                names);
        }
        else
        {
            _logger.LogInformation(
                "Access Roles' settings were changed outside its Settings tab (Jellyfin's plugin configuration endpoint) by {ActorKind} {ActorUserId}: {Names}",
                actor.Kind,
                actor.UserId,
                names);
        }

        LastAudit = _audit.AppendAsync(
            [
                new AuditRecord(actor, AuditActions.SettingsChanged, null, null, null, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Changes"] = AccessRolesSettingsService.ChangeDetails(changes),
                    ["Source"] = EndpointSource
                })
            ],
            CancellationToken.None);
    }

    // The actor's name for the audit line; a lookup that fails leaves the line without it.
    private string? NameOf(Guid id)
    {
        try
        {
            return _users.Find(id)?.Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "No name for user {UserId} in the audit line of a settings change", id);
            return null;
        }
    }

    /// <summary>A save of the Settings API that <see cref="Expect"/> announced.</summary>
    internal sealed class Expectation
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="Expectation"/> class.
        /// </summary>
        /// <param name="settings">The settings the save leaves.</param>
        public Expectation(AccessRolesSettingsDto settings)
        {
            Settings = settings;
        }

        /// <summary>Gets the settings the save leaves.</summary>
        public AccessRolesSettingsDto Settings { get; }
    }
}
