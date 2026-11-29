using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bookmarks.Api.Models;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Users;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Bookmarks.Services;

/// <summary>
/// Implements <see cref="IBookmarkRecordsAdmin"/> over the kit's <see cref="UserReconciler"/> (with the bookmark store as
/// one of its owners, <see cref="BookmarkUserDataOwner"/>) and <see cref="DetachedRecords"/> (with
/// <see cref="BookmarkIdentityService"/> as the owner of the detached bookmarks). Each change an admin makes is logged as
/// every admin action is, "An admin ({UserId}) …", with what changed and how many.
/// </summary>
internal sealed class BookmarkRecordsAdmin : IBookmarkRecordsAdmin
{
    private readonly UserReconciler _reconciler;
    private readonly DetachedRecords _detached;
    private readonly BookmarkIdentityService _owner;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="BookmarkRecordsAdmin"/> class.
    /// </summary>
    /// <param name="reconciler">The kit's reconciler.</param>
    /// <param name="detached">The kit's detached records.</param>
    /// <param name="owner">The bookmarks' record owner.</param>
    /// <param name="logger">The logger, for the admin's changes.</param>
    public BookmarkRecordsAdmin(UserReconciler reconciler, DetachedRecords detached, BookmarkIdentityService owner, ILogger<BookmarkRecordsAdmin>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(reconciler);
        ArgumentNullException.ThrowIfNull(detached);
        ArgumentNullException.ThrowIfNull(owner);
        _reconciler = reconciler;
        _detached = detached;
        _owner = owner;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>> RemapUsersAsync(string? by, bool? dryRun, string? ifPlan, Guid adminId, CancellationToken cancellationToken)
    {
        UserReconciler.RequireByName(by);

        // A dry run carries its PlanToken; a real run given it back writes only that plan (409 when it changed meanwhile). A
        // real run without it does what the remap finds now, as before.
        var dry = dryRun ?? true;
        var report = dry || !string.IsNullOrWhiteSpace(ifPlan)
            ? await _reconciler.RemapByNameAsync(dry, ifPlan, cancellationToken).ConfigureAwait(false)
            : await _reconciler.RemapByNameAsync(false, cancellationToken).ConfigureAwait(false);
        if (!report.DryRun)
        {
            _logger.LogInformation(
                "An admin ({UserId}) remapped users by name: {Mapped} users mapped, {Moved} records moved, {Unmatched} left alone",
                adminId,
                report.Mapped.Count,
                report.MovedRecords,
                report.Unmatched.Count);
        }

        return report.ToDictionary();
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>> ApplyDeletedUserPolicyAsync(BookmarkApplyPolicyRequest request, Guid adminId, CancellationToken cancellationToken)
    {
        if (request?.UserIds is not { } ids)
        {
            throw PluginException.Invalid("The body must be {UserIds: [...]}.");
        }

        var report = await _reconciler.ApplyPolicyAsync([.. ids], cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "An admin ({UserId}) applied the deleted-user policy {Policy} to {Users} unknown users: {Affected} records",
            adminId,
            report.Policy,
            report.Users.Count,
            report.Affected);
        return report.ToDictionary();
    }

    /// <inheritdoc />
    public async Task<IDictionary<string, object?>> PurgeDetachedAsync(int? olderThanDays, bool includeArchive, Guid adminId, CancellationToken cancellationToken)
    {
        var result = await _detached.PurgeAsync(_owner, olderThanDays, includeArchive, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation(
            "An admin ({UserId}) purged detached bookmarks ({Age}{Archive}): {Purged} purged",
            adminId,
            olderThanDays is { } days ? string.Create(CultureInfo.InvariantCulture, $"detached {days} days or more") : "every one",
            includeArchive ? ", the archive's too" : string.Empty,
            result.Purged);
        return result.ToDictionary();
    }
}
