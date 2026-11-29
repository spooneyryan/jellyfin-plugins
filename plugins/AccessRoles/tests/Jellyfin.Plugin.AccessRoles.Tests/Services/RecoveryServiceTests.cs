using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AccessRoles.Access;
using Jellyfin.Plugin.AccessRoles.Api.Models;
using Jellyfin.Plugin.AccessRoles.Audit;
using Jellyfin.Plugin.AccessRoles.Enforcement;
using Jellyfin.Plugin.AccessRoles.Model;
using Jellyfin.Plugin.AccessRoles.Services;
using Jellyfin.Plugin.AccessRoles.Storage;
using Jellyfin.Plugin.AccessRoles.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Jellyfin.Plugin.AccessRoles.Tests.TestSupport.AccessFixtures;

namespace Jellyfin.Plugin.AccessRoles.Tests.Services;

/// <summary>
/// <c>ReleaseLocks</c> against the users' policies as they are at the write, with the sync's harness: a
/// release must never write over a change made between its plan and its write.
/// </summary>
public sealed class RecoveryServiceTests : IDisposable
{
    private readonly SyncHarness _h = new();

    // The library write sends the access the plan found as its expected value, so an admin's native change between the
    // plan and the write is kept (Aborted), never written over with the ledger's original.
    [Fact]
    public async Task ReleasingTheLibraries_KeepsAnAccessChangedBetweenThePlanAndTheWrite()
    {
        var kid = _h.Server.Add("kid", allFolders: false, folders: [Kids.Id]);
        var role = Role(1, "Kid", mode: AccessRolesRoleLibraryMode.Only, refs: [Kids]);
        await _h.SaveAsync(d => d with
        {
            Roles = [role],
            Assignments = [new RoleAssignment { UserId = kid.Id, RoleIds = [role.Id], UpdatedUtc = _h.Now }],
            Ledger = new Dictionary<Guid, LedgerEntry> { [kid.Id] = Ledger(true) }
        });
        var recovery = new AccessRolesRecoveryService(_h.Store, new JellyfinServerUsers(_h.Server.Manager.Object), _h.Audit, NullLogger.Instance, _h.Catalog, _h.Writer, _h.Mirror, _h.Clock);
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", Guid.NewGuid().ToString("N")), new Claim(ClaimTypes.Role, "Administrator")], "Test"));
        var token = TestContext.Current.CancellationToken;
        var dry = await recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { DryRun = true }, caller, token);
        Assert.True(Assert.Single(dry.Released).Libraries!.EnableAllFolders);

        // An admin gives the kid Movies natively while the confirmation runs: after its plan, before its write.
        var changed = false;
        _h.Server.BeforeGetUserById = (id, _) =>
        {
            if (id.Equals(kid.Id) && !changed)
            {
                changed = true;
                _h.Server.AdminPost(kid.Id, p => p.EnabledFolders = [Movies.Id]);
            }
        };
        var released = await recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { IfPreview = dry.PreviewToken }, caller, token);

        Assert.True(changed);
        Assert.NotEqual("Written", Assert.Single(released.Released).LibrariesOutcome);
        Assert.False(_h.Server.Stored(kid.Id).HasPermission(PermissionKind.EnableAllFolders));
        Assert.Equal([Movies.Id], _h.Server.Stored(kid.Id).GetPreferenceValues<Guid>(PreferenceKind.EnabledFolders));
    }

    // A release that stops part-way (here the second user's write is cancelled) still leaves its LocksReleased line, naming
    // the users done so far, marked Incomplete.
    [Fact]
    public async Task AReleaseThatStopsPartWay_IsStillAudited_Incomplete()
    {
        var kid = _h.Server.Add("kid", allFolders: false, folders: [Kids.Id]);
        var teen = _h.Server.Add("teen", allFolders: false, folders: [Kids.Id]);
        var role = Role(1, "Kid", mode: AccessRolesRoleLibraryMode.Only, refs: [Kids]);
        await _h.SaveAsync(d => d with
        {
            Roles = [role],
            Assignments = [new RoleAssignment { UserId = kid.Id, RoleIds = [role.Id], UpdatedUtc = _h.Now }, new RoleAssignment { UserId = teen.Id, RoleIds = [role.Id], UpdatedUtc = _h.Now }],
            Ledger = new Dictionary<Guid, LedgerEntry> { [kid.Id] = Ledger(true), [teen.Id] = Ledger(true) }
        });
        var recovery = Recovery();
        var token = TestContext.Current.CancellationToken;
        var dry = await recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { DryRun = true }, Caller(), token);
        Assert.Equal(2, dry.Released.Count);

        var writing = false;
        _h.Server.BeforeGetUserById = (id, _) =>
        {
            if (id.Equals(kid.Id))
            {
                writing = true;
            }
            else if (writing && id.Equals(teen.Id))
            {
                throw new OperationCanceledException("The second user's write was cancelled.");
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { IfPreview = dry.PreviewToken }, Caller(), token));

        var line = Assert.Single(_h.Audit.Read(0, 10, null, AuditActions.LocksReleased, null).Items);
        Assert.True(((JsonElement)line.Details!["Incomplete"]!).GetBoolean());
        var users = ((JsonElement)line.Details["Users"]!).EnumerateArray().Select(u => u.GetProperty("Name").GetString()).ToList();
        Assert.Equal(["kid"], users);
        Assert.Equal(2, ((JsonElement)line.Details["Excluded"]!).GetArrayLength());
    }

    // Ending Degraded mode is audited even when the request is cancelled once the marker is gone.
    [Fact]
    public async Task EndingDegradedMode_IsAudited_WhenTheRequestIsCancelledMeanwhile()
    {
        var kid = _h.Server.Add("kid", allFolders: false, folders: [Kids.Id]);
        await File.WriteAllTextAsync(
            _h.Store.Degraded.MarkerPath,
            "{\"Version\":1,\"Because\":\"ReadOnlyDataUnreadable\",\"SinceUtc\":\"2026-10-19T12:00:00Z\",\"Source\":\"accessroles.json\",\"EveryNonAdmin\":false,\"Users\":[\"" + kid.Id.ToString("N") + "\"]}",
            TestContext.Current.CancellationToken);
        var recovery = Recovery();
        var dry = await recovery.ResolveDegradedAsync(new AccessRolesWriteOptions { DryRun = true }, Caller(), TestContext.Current.CancellationToken);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await recovery.ResolveDegradedAsync(new AccessRolesWriteOptions { IfPreview = dry.PreviewToken }, Caller(), cancelled.Token);

        Assert.Null(_h.Store.Degraded.Current);
        Assert.Single(_h.Audit.Read(0, 10, null, AuditActions.DegradedModeEnded, null).Items);
    }

    // A release the lockout guard would have refused, confirmed, says so on its LocksReleased line.
    [Fact]
    public async Task AConfirmedReleaseThatLeavesNoFullAdministrator_SaysSoOnItsLine()
    {
        var admin = _h.Server.Add("admin", admin: true);
        await _h.SaveAsync(d => d with { Ledger = new Dictionary<Guid, LedgerEntry> { [admin.Id] = Ledger(false, Movies) } });
        var recovery = Recovery();
        var token = TestContext.Current.CancellationToken;
        var dry = await recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { DryRun = true, ConfirmNoFullAdmin = true }, Caller(), token);
        await recovery.ReleaseLocksAsync(null, restoreLibraries: true, new AccessRolesWriteOptions { IfPreview = dry.PreviewToken, ConfirmNoFullAdmin = true }, Caller(), token);

        var line = Assert.Single(_h.Audit.Read(0, 10, null, AuditActions.LocksReleased, null).Items);
        Assert.True(((JsonElement)line.Details!["ConfirmedNoFullAdministrator"]!).GetBoolean());
        Assert.False(line.Details.ContainsKey("Incomplete"));
    }

    public void Dispose() => _h.Dispose();

    private static ClaimsPrincipal Caller()
        => new(new ClaimsIdentity([new Claim("Jellyfin-UserId", "0f6c9d3a4b2e4c1d8e7f6a5b4c3d2e1f"), new Claim(ClaimTypes.Role, "Administrator")], "Test"));

    private AccessRolesRecoveryService Recovery()
        => new(_h.Store, new JellyfinServerUsers(_h.Server.Manager.Object), _h.Audit, NullLogger.Instance, _h.Catalog, _h.Writer, _h.Mirror, _h.Clock);
}
