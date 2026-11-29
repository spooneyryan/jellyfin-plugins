using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.AccessRoles.Access;
using Jellyfin.Plugin.AccessRoles.Api.Models;
using Jellyfin.Plugin.AccessRoles.Audit;
using Jellyfin.Plugin.AccessRoles.Configuration;
using Jellyfin.Plugin.AccessRoles.Services;
using Jellyfin.Plugin.AccessRoles.Tests.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.AccessRoles.Tests.Api;

/// <summary>
/// Settings changes and the record they leave: the Settings API's save is logged with its actor, and a change made through
/// Jellyfin's own plugin configuration endpoint (outside the Settings API) is logged and audited too.
/// </summary>
public sealed class SettingsWatchTests : IDisposable
{
    private static readonly Guid AdminId = Guid.Parse("0f6c9d3a4b2e4c1d8e7f6a5b4c3d2e1f");
    private readonly TempDirectory _directory = new();
    private readonly ManualTimerProvider _clock = new(new DateTimeOffset(2026, 10, 19, 12, 0, 0, TimeSpan.Zero));
    private readonly AccessRolesAuditLog _audit;
    private readonly ListLogger _watchLog = new();
    private readonly ListLogger _serviceLog = new();
    private PluginConfiguration _configuration = new();

    public SettingsWatchTests()
    {
        _audit = new AccessRolesAuditLog(_directory.Combine("audit"), () => 12, NullLogger.Instance, _clock);
    }

    [Fact]
    public async Task AChangeThroughTheConfigurationEndpoint_SwitchingEnforcementOff_IsLoggedAndAudited_WithItsCaller()
    {
        var provider = new FakeConfigurationProvider(() => _configuration, c => _configuration = c);
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        watch.Start();

        // POST /Plugins/{id}/Configuration: Jellyfin replaces the configuration, then raises ConfigurationChanged.
        _configuration = new PluginConfiguration { EnforcementEnabled = false, TrimPublicUsers = false };
        provider.RaiseChanged();
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Equal((AuditActor.AdminKind, AdminId), (line.Actor.Kind, line.Actor.UserId!.Value));
        Assert.Equal(AccessRolesSettingsWatch.EndpointSource, Detail(line, "Source"));
        var changed = ((JsonElement)line.Details!["Changes"]!).EnumerateArray().Select(c => c.GetProperty("Name").GetString()).ToList();
        Assert.Equal([nameof(AccessRolesSettingsDto.EnforcementEnabled), nameof(AccessRolesSettingsDto.TrimPublicUsers)], changed);
        var warning = Assert.Single(_watchLog.At(LogLevel.Warning));
        Assert.Contains("EnforcementEnabled, TrimPublicUsers", warning.Message, StringComparison.Ordinal);
        Assert.Contains(AdminId.ToString(), warning.Message, StringComparison.Ordinal);

        // Raised again with nothing changed: nothing more.
        provider.RaiseChanged();
        await watch.LastAudit;
        Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
    }

    [Fact]
    public async Task ASaveOfTheSettingsApi_IsAuditedOnce_AndLoggedWithItsActor()
    {
        FakeConfigurationProvider? provider = null;
        provider = new FakeConfigurationProvider(() => _configuration, c =>
        {
            _configuration = c;
            provider!.RaiseChanged();
        });
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        watch.Start();
        var service = new AccessRolesSettingsService(provider, Users(), _audit, _serviceLog, watch);

        await service.UpdateAsync(new AccessRolesSettingsDto { LibraryHardening = "Off" }, new AccessRolesSettingsOptions(), Admin(), TestContext.Current.CancellationToken);
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Null(Detail(line, "Source"));
        Assert.Empty(_watchLog.Entries);
        var warning = Assert.Single(_serviceLog.At(LogLevel.Warning));
        Assert.Contains("LibraryHardening", warning.Message, StringComparison.Ordinal);
        Assert.Contains(AdminId.ToString(), warning.Message, StringComparison.Ordinal);

        // A change that switches nothing off is an Information line.
        await service.UpdateAsync(new AccessRolesSettingsDto { ReconcileIntervalMinutes = 10 }, new AccessRolesSettingsOptions(), Admin(), TestContext.Current.CancellationToken);
        Assert.Contains("ReconcileIntervalMinutes", Assert.Single(_serviceLog.At(LogLevel.Information)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeWithoutARequest_IsAuditedWithThePluginAsTheActor()
    {
        var provider = new FakeConfigurationProvider(() => _configuration, c => _configuration = c);
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog);
        watch.Start();

        _configuration = new PluginConfiguration { ReconcileIntervalMinutes = 30 };
        provider.RaiseChanged();
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Equal(AuditActor.SystemKind, line.Actor.Kind);
        Assert.Null(line.Actor.UserId);
        Assert.Contains("ReconcileIntervalMinutes", Assert.Single(_watchLog.At(LogLevel.Information)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeByAnApiKey_IsAuditedWithTheApiKeyAsTheActor()
    {
        var provider = new FakeConfigurationProvider(() => _configuration, c => _configuration = c);
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(ApiKey()));
        watch.Start();

        _configuration = new PluginConfiguration { LibrarySyncEnabled = false };
        provider.RaiseChanged();
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Equal(AuditActor.ApiKeyKind, line.Actor.Kind);
        Assert.Null(line.Actor.UserId);
        Assert.Contains("LibrarySyncEnabled", Assert.Single(_watchLog.At(LogLevel.Warning)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANameLookupThatThrows_StillAuditsTheChange_WithoutTheName()
    {
        var provider = new FakeConfigurationProvider(() => _configuration, c => _configuration = c);
        var users = new FakeServerUsers(_ => throw new InvalidOperationException("The database is busy."));
        using var watch = new AccessRolesSettingsWatch(provider, _audit, users, _watchLog, Request(Admin()));
        watch.Start();

        _configuration = new PluginConfiguration { ReconcileIntervalMinutes = 30 };
        provider.RaiseChanged();
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Equal((AuditActor.AdminKind, AdminId), (line.Actor.Kind, line.Actor.UserId!.Value));
        Assert.Empty(_watchLog.At(LogLevel.Error));
    }

    [Fact]
    public void AWatchThatFails_NeverThrowsIntoTheChangeEvent_AndTheHandlersAfterItStillRun()
    {
        // The handler runs inside the plugin's ConfigurationChanged: a throw there would answer the saving request with an
        // error for a saved change and skip the library sync's wake, which is subscribed after it.
        var reads = 0;
        var provider = new FakeConfigurationProvider(() => ++reads > 1 ? throw new InvalidOperationException("The configuration can't be read.") : _configuration);
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        watch.Start();
        var after = 0;
        provider.Changed += (_, _) => after++;

        provider.RaiseChanged();

        Assert.Equal(1, after);
        var error = Assert.Single(_watchLog.At(LogLevel.Error));
        Assert.IsType<InvalidOperationException>(error.Exception);
    }

    [Fact]
    public async Task ASettingsApiSaveThatThrows_LeavesNothingExpected_AndItsChangeIsNotPutOnTheNextEndpointCaller()
    {
        // The XML write fails after the plugin put the new settings in memory: no change event, and the save throws.
        var provider = new FakeConfigurationProvider(() => _configuration, c =>
        {
            _configuration = c;
            throw new IOException("The disk is full.");
        });
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        watch.Start();
        var service = new AccessRolesSettingsService(provider, Users(), _audit, _serviceLog, watch);

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(new AccessRolesSettingsDto { LibraryHardening = "Off" }, new AccessRolesSettingsOptions(), Admin(), TestContext.Current.CancellationToken));

        // Then a change through Jellyfin's endpoint: only its own change is reported, as the endpoint's.
        _configuration = new PluginConfiguration { LibraryHardening = "Off", ReconcileIntervalMinutes = 30 };
        provider.RaiseChanged();
        await watch.LastAudit;

        var line = Assert.Single(_audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items);
        Assert.Equal(AccessRolesSettingsWatch.EndpointSource, Detail(line, "Source"));
        Assert.Equal([nameof(AccessRolesSettingsDto.ReconcileIntervalMinutes)], Names(line));
    }

    [Fact]
    public async Task ASettingsApiSaveBeforeTheWatchStarts_LeavesNothingExpected()
    {
        FakeConfigurationProvider? provider = null;
        provider = new FakeConfigurationProvider(() => _configuration, c =>
        {
            _configuration = c;
            provider!.RaiseChanged();
        });
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        var service = new AccessRolesSettingsService(provider, Users(), _audit, _serviceLog, watch);
        await service.UpdateAsync(new AccessRolesSettingsDto { ReconcileIntervalMinutes = 30 }, new AccessRolesSettingsOptions(), Admin(), TestContext.Current.CancellationToken);
        var saved = _configuration;
        watch.Start();

        // Through the endpoint: away from the API's settings, and back to exactly them. Both are reported.
        _configuration = new PluginConfiguration { ReconcileIntervalMinutes = 45 };
        provider.RaiseChanged();
        await watch.LastAudit;
        _configuration = saved;
        provider.RaiseChanged();
        await watch.LastAudit;

        var endpoint = _audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items.Where(l => Detail(l, "Source") == AccessRolesSettingsWatch.EndpointSource).ToList();
        Assert.Equal(2, endpoint.Count);
    }

    [Fact]
    public async Task AnEndpointSaveBetweenTheAnnouncementAndTheSave_IsTheEndpoints_AndTheApisSaveIsAuditedOnce()
    {
        FakeConfigurationProvider? provider = null;
        provider = new FakeConfigurationProvider(() => _configuration, c =>
        {
            // Jellyfin's endpoint saves first, raising its event, then the Settings API's save lands.
            _configuration = new PluginConfiguration { ReconcileIntervalMinutes = 45 };
            provider!.RaiseChanged();
            _configuration = c;
            provider.RaiseChanged();
        });
        using var watch = new AccessRolesSettingsWatch(provider, _audit, Users(), _watchLog, Request(Admin()));
        watch.Start();
        var service = new AccessRolesSettingsService(provider, Users(), _audit, _serviceLog, watch);

        await service.UpdateAsync(new AccessRolesSettingsDto { LibraryHardening = "Off" }, new AccessRolesSettingsOptions(), Admin(), TestContext.Current.CancellationToken);
        await watch.LastAudit;

        var lines = _audit.Read(0, 10, null, AuditActions.SettingsChanged, null).Items;
        Assert.Equal(2, lines.Count);
        var endpoint = Assert.Single(lines, l => Detail(l, "Source") == AccessRolesSettingsWatch.EndpointSource);
        Assert.Equal([nameof(AccessRolesSettingsDto.ReconcileIntervalMinutes)], Names(endpoint));
        var api = Assert.Single(lines, l => Detail(l, "Source") is null);
        Assert.Equal([nameof(AccessRolesSettingsDto.LibraryHardening)], Names(api));
    }

    public void Dispose()
    {
        _audit.Dispose();
        _directory.Dispose();
    }

    private static ClaimsPrincipal Admin()
        => new(new ClaimsIdentity([new Claim("Jellyfin-UserId", AdminId.ToString("N")), new Claim(ClaimTypes.Role, "Administrator")], "Test"));

    private static ClaimsPrincipal ApiKey()
        => new(new ClaimsIdentity([new Claim("Jellyfin-IsApiKey", "true"), new Claim(ClaimTypes.Role, "Administrator")], "Test"));

    private static List<string?> Names(AuditEntry line)
        => [.. ((JsonElement)line.Details!["Changes"]!).EnumerateArray().Select(c => c.GetProperty("Name").GetString())];

    private static IHttpContextAccessor Request(ClaimsPrincipal caller)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(new DefaultHttpContext { User = caller });
        return accessor.Object;
    }

    private static FakeServerUsers Users() => new(_ => null);

    private static string? Detail(AuditEntry entry, string key)
        => entry.Details is { } details && details.TryGetValue(key, out var value) && value is JsonElement json ? json.GetString() : null;
}
