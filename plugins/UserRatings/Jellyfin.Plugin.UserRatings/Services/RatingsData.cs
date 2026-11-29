using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.Users;
using Jellyfin.Plugin.UserRatings.Api.Models;
using Jellyfin.Plugin.UserRatings.Configuration;
using Jellyfin.Plugin.UserRatings.Domain;
using Jellyfin.Plugin.UserRatings.Import;
using Jellyfin.Plugin.UserRatings.Lifecycle;
using Jellyfin.Plugin.UserRatings.Storage;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserRatings.Services;

/// <summary>
/// The Data tab's server side: the export and the envelope import as jobs, the snapshots and
/// Restore (the kit's logical restore, or the kit's corruption restore when the database is damaged, with the archive's matching
/// copy put back), and the detached list with Relink and Purge.
/// </summary>
/// <remarks>
/// Every route here covers every library's ratings, so a signed-in admin needs access to every library (an API key has it):
/// the export, the import, the jobs (a report, an export's file, a cancel), the snapshots and Restore answer 403 otherwise; the
/// detached list is empty and Relink and Purge answer 404, as
/// moderation treats a detached row. A Purge leaves what a deletion leaves: a <c>Purge</c> tombstone,
/// the row's pages zeroed (<c>secure_delete</c>), the checkpoint asked for, the archive's lines of the rating taken out.
/// </remarks>
internal sealed partial class RatingsData
{
    /// <summary>The 403's code for an admin without every library: the export, the import, the jobs (their reports and an
    /// export's file), the snapshots and Restore.</summary>
    public const string AllLibrariesCode = "AllLibrariesNeeded";

    /// <summary>How an administrator gets every library, the end of every 403 <see cref="AllLibrariesCode"/> (the Data tab's
    /// note says the same): an administrator whose libraries are ticked one by one has none of these tools.</summary>
    public const string AllLibrariesFix = "To use it: Dashboard → Users → your account → Access, tick \"Enable access to all libraries\", then Save, then reload this tab. If an Access Roles role manages this account's libraries, the role must give all libraries.";

    /// <summary>The 413's code for an import body over 100 MB, however it is found: the declared length, the bytes read, or
    /// Kestrel stopping the read at the route's <c>[RequestSizeLimit]</c>.</summary>
    public const string TooLargeCode = "TooLarge";

    /// <summary>The 413's words.</summary>
    public const string TooLargeMessage = "An export can be at most 100 MB.";

    /// <summary>The daily maintenance's step that deletes the data jobs' files left in <c>tmp/</c>.</summary>
    public const string TempStep = "DataTemp";

    /// <summary>
    /// The stem of an export's download name: the kit's <see cref="ExportEnvelope.ToFileResult"/> adds <c>-export-</c> and
    /// the time, so <c>GET Admin/Export</c> and the job's file are both <c>userratings-export-yyyyMMdd-HHmmss.json</c> (not
    /// <c>userratings-export-export-…</c>, nor a name from the file's time).
    /// </summary>
    public const string ExportFileStem = "userratings";

    /// <summary>The 404's words for the detached routes.</summary>
    public const string DetachedNotFoundMessage = "No detached rating has that id, or it isn't one you can change.";

    /// <summary>The detached list's page size.</summary>
    public const int DetachedPageSize = 50;

    /// <summary>The candidates listed per rating.</summary>
    public const int MaxCandidates = 5;

    private const string DetachedArchiveExtension = ".jsonl";

    // The data folder's folder for an export's file and an import's upload while its job runs.
    private const string TempFolder = "tmp";

    private const string IfPlanNeededMessage = "The real import needs ifPlan: the PlanToken of its dry run.";

    private readonly IRatingsStore _store;
    private readonly RatingsEnvelope _envelope;
    private readonly AdminJobRunner _jobs;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly Func<IdentityResolver> _resolver;
    private readonly Func<DetachedRecords> _detached;
    private readonly Func<RatingsLibraryConsumer> _owner;
    private readonly Func<AttachedRecordVerifier>? _verifier;
    private readonly ArchivedLinePurges _archivedLines;
    private readonly Func<RatingsSettings> _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly JellyfinEnhancedImport? _jellyfinEnhanced;
    private readonly ItemAccess? _access;

    /// <summary>
    /// Initializes a new instance of the <see cref="RatingsData"/> class.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="envelope">The export and import.</param>
    /// <param name="jobs">The job runner.</param>
    /// <param name="users">The users.</param>
    /// <param name="library">The library.</param>
    /// <param name="resolver">The kit's resolver.</param>
    /// <param name="detached">The kit's detached records.</param>
    /// <param name="owner">The ratings' record owner.</param>
    /// <param name="verifier">The verify sweep, queued after a restore.</param>
    /// <param name="archivedLines">The archive's lines by rating id.</param>
    /// <param name="settings">The settings, read at each use.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="jellyfinEnhanced">The Jellyfin Enhanced importer; null where it isn't needed (tests).</param>
    /// <param name="access">Which titles each member can open, for the JE export's <c>leaveOutRestricted</c>; null
    /// where it isn't needed (tests).</param>
    public RatingsData(
        IRatingsStore store,
        RatingsEnvelope envelope,
        AdminJobRunner jobs,
        IUserManager users,
        ILibraryManager library,
        Func<IdentityResolver> resolver,
        Func<DetachedRecords> detached,
        Func<RatingsLibraryConsumer> owner,
        Func<AttachedRecordVerifier>? verifier,
        ArchivedLinePurges archivedLines,
        Func<RatingsSettings> settings,
        TimeProvider clock,
        ILogger logger,
        JellyfinEnhancedImport? jellyfinEnhanced = null,
        ItemAccess? access = null)
    {
        _store = store;
        _envelope = envelope;
        _jobs = jobs;
        _users = users;
        _library = library;
        _resolver = resolver;
        _detached = detached;
        _owner = owner;
        _verifier = verifier;
        _archivedLines = archivedLines;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _jellyfinEnhanced = jellyfinEnhanced;
        _access = access;
    }

    /// <summary>
    /// Tells whether a caller has access to every library: an API key (null), or an admin with <c>EnableAllFolders</c>. The
    /// Data tab's routes and the unknown users' tools are theirs.
    /// </summary>
    /// <param name="adminId">The admin's user id, or null for an API key.</param>
    /// <returns>Whether.</returns>
    public bool HasAllLibraries(Guid? adminId)
        => adminId is not { } id || (_users.GetUserById(id) is { } admin && admin.HasPermission(PermissionKind.EnableAllFolders));

    private static bool IsReason(string reason)
        => reason is RatingValues.DetachReason.Removed or RatingValues.DetachReason.Missing or RatingValues.DetachReason.Unmatched or RatingValues.DetachReason.Ambiguous;

    private static PluginException TooLarge() => new(PluginErrorKind.PayloadTooLarge, TooLargeMessage) { Code = TooLargeCode };

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next start's tmp/ to hold; nothing reads it.
        }
    }

    private string TempDirectory()
    {
        var directory = Path.Combine(_store.DataDirectory, TempFolder);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private void ThrowIfBusy() => _jobs.ThrowIfBusy();

    private void RequireAllLibraries(Guid? adminId, string what)
    {
        if (!HasAllLibraries(adminId))
        {
            throw new PluginException(PluginErrorKind.Forbidden, AllLibrariesMessage(what)) { Code = AllLibrariesCode };
        }
    }

    /// <summary>The words of a 403 <see cref="AllLibrariesCode"/>: what is refused, why, and <see cref="AllLibrariesFix"/>.</summary>
    /// <param name="what">What is refused, as the sentence's subject ("An export").</param>
    /// <returns>The sentence.</returns>
    internal static string AllLibrariesMessage(string what)
        => what + " covers every library's ratings, so it is for administrators with access to every library. " + AllLibrariesFix;
}
