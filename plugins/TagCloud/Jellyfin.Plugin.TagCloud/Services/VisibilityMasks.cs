using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// Which of the index's titles one user can see, as a mask over the snapshot's ordinals, kept per user, scope, the
/// libraries as they resolve for the user at the request, and the user's access (<see cref="AccessKey"/>);
/// <see cref="CacheSize"/> masks, the least recently used dropped first.
/// </summary>
/// <remarks>
/// <para>A mask comes from the kit's <see cref="LibraryAccess.CreateQuery"/> (<c>new InternalItemsQuery(user)</c> with the
/// libraries asked for, intersected with the user's) and core's <c>GetItemList</c>. On Jellyfin 10.11 <c>GetItemList</c>
/// applies library access, parental ratings and the blocked and allowed tags of the title and its series in SQL, then
/// each item's own <c>IsVisible(user)</c>, whose tag check also takes the tags of the title's parents and of its library
/// (<c>BaseItem.GetInheritedTags</c>). On Jellyfin 12 the SQL filters are the whole check, and they test the tags of the
/// title, its series, every folder above it (<c>ItemsBelowTaggedAncestor</c>) and its library path's folder
/// (<c>TopParentId</c>). <c>GetItemIds</c> would be cheaper, but on 10.11 it has no <c>IsVisible</c> step, so this takes
/// the list, on both lines: no shortcut decides what a user sees.</para>
/// <para>So a title's visibility follows from its own row, the rows of the folders and the library above it, and the
/// user's policy. A mask is used only with the snapshot it was read for: every change the index publishes (a patch of
/// titles, a patch that failed partway, a change to a folder or a library, a full build) gives a new generation, and
/// each mask is read again in full at its next use. A mask older than <see cref="MaxAge"/> is read again too, for what
/// no event names. A change to the user's libraries, parental limit or tags changes <see cref="AccessKey"/>, so it
/// applies at the next request: no event says so on either Jellyfin line.</para>
/// <para>A mask of several libraries is the union of those libraries' masks when each is kept for the same snapshot and
/// is not too old (the library picker reads them one by one just before the cloud asks for all of them), so their titles
/// are read once; the union counts as old as its oldest part.</para>
/// </remarks>
internal sealed class VisibilityMasks
{
    /// <summary>How many masks are kept.</summary>
    public const int CacheSize = 64;

    /// <summary>
    /// How long a mask is used before it is read again, whatever the index does. Library events don't name every change
    /// that hides a title (a blocked tag on a folder or a library that no event reaches the index for, a batch of changes
    /// that was dropped), so this bounds how long a viewer can see a title their parental controls now block. Five
    /// minutes costs at most one read of the user's titles per scope and library choice in that time.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private readonly LibraryAccess _access;
    private readonly ILibraryManager _library;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, CachedMask> _masks = new(StringComparer.Ordinal);
    private long _uses;
    private long _versions;

    /// <summary>
    /// Initializes a new instance of the <see cref="VisibilityMasks"/> class.
    /// </summary>
    /// <param name="access">The kit's library access.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock that decides when a mask is older than <see cref="MaxAge"/>.</param>
    public VisibilityMasks(LibraryAccess access, ILibraryManager library, ILogger logger, TimeProvider? time = null)
    {
        _access = access;
        _library = library;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets a digest of what in a user's policy decides which titles they see: all libraries or which ones, the blocked
    /// libraries, the parental limit, the blocked unrated kinds, and the blocked and allowed tags. The values are hashed
    /// as stored, untrimmed and with blank ones kept, as core reads them; only their order is ignored.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>16 hex digits of SHA-256 over them.</returns>
    public static string AccessKey(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        static string List(User user, PreferenceKind kind)
            => string.Join('\u001f', user.GetPreference(kind).Order(StringComparer.Ordinal));

        var text = string.Join(
            '\n',
            user.HasPermission(PermissionKind.EnableAllFolders) ? "all" : "some",
            List(user, PreferenceKind.EnabledFolders),
            List(user, PreferenceKind.BlockedMediaFolders),
            user.MaxParentalRatingScore?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            user.MaxParentalRatingSubScore?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            List(user, PreferenceKind.BlockUnratedItems),
            List(user, PreferenceKind.BlockedTags),
            List(user, PreferenceKind.AllowedTags));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);
    }

    /// <summary>
    /// Gets the user's titles in a scope and libraries, as a mask over a snapshot's ordinals.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="scope">Which titles.</param>
    /// <param name="libraryIds">The libraries asked for, or null or empty for every library the user can open.</param>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>The mask, its count, the key it is kept under, and which read of it this is.</returns>
    public VisibleTitles Get(User user, TagCloudScope scope, IReadOnlyList<Guid>? libraryIds, TagCloudIndexSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(snapshot);

        // The key holds the libraries as they resolve now, not as asked: a library switched off server-wide, or one the
        // user may no longer open, changes it at the next request.
        var libraries = _access.ResolveLibraries(libraryIds, user);
        var accessKey = AccessKey(user);
        var key = KeyOf(user, accessKey, scope, libraries);
        var use = Interlocked.Increment(ref _uses);
        var now = _time.GetUtcNow();
        if (_masks.TryGetValue(key, out var cached) && IsCurrent(cached, snapshot, now))
        {
            cached.LastUse = use;
            return new VisibleTitles(key, cached.Titles, cached.Count, cached.Version);
        }

        var mask = Union(user, accessKey, scope, libraries, snapshot, now) ?? Read(user, scope, libraries, snapshot, now);
        mask.LastUse = use;
        _masks[key] = mask;
        if (_masks.Count > CacheSize)
        {
            foreach (var old in _masks.OrderBy(m => m.Value.LastUse).Take(_masks.Count - CacheSize).ToList())
            {
                _masks.TryRemove(old.Key, out _);
            }
        }

        return new VisibleTitles(key, mask.Titles, mask.Count, mask.Version);
    }

    private static string KeyOf(User user, string accessKey, TagCloudScope scope, IEnumerable<CollectionFolder> libraries)
        => string.Join('|', user.Id.ToString("N", CultureInfo.InvariantCulture), accessKey, scope, string.Join(',', LibraryAccess.TopParentIds(libraries).Order()));

    // Read for this snapshot, and not too old. A mask that looks read in the future (the clock was set back) is read
    // again too.
    private static bool IsCurrent(CachedMask cached, TagCloudIndexSnapshot snapshot, DateTimeOffset now)
    {
        var age = now - cached.ReadUtc;
        return cached.Generation == snapshot.Generation && age >= TimeSpan.Zero && age < MaxAge;
    }

    // Several libraries' mask as the union of theirs, when each is kept for this snapshot and not too old.
    private CachedMask? Union(User user, string accessKey, TagCloudScope scope, IReadOnlyList<CollectionFolder> libraries, TagCloudIndexSnapshot snapshot, DateTimeOffset now)
    {
        if (libraries.Count < 2)
        {
            return null;
        }

        var parts = new List<CachedMask>(libraries.Count);
        foreach (var library in libraries)
        {
            if (!_masks.TryGetValue(KeyOf(user, accessKey, scope, [library]), out var part) || !IsCurrent(part, snapshot, now))
            {
                return null;
            }

            parts.Add(part);
        }

        var titles = new bool[snapshot.Titles.Count];
        var count = 0;
        foreach (var part in parts)
        {
            for (var ordinal = 0; ordinal < titles.Length; ordinal++)
            {
                if (part.Titles[ordinal] && !titles[ordinal])
                {
                    titles[ordinal] = true;
                    count++;
                }
            }
        }

        _logger.LogDebug("Joined the visible titles of user {UserId} in {Libraries} libraries ({Count} titles); generation {Generation}", user.Id, libraries.Count, count, snapshot.Generation);
        return new CachedMask(titles, count, snapshot.Generation, parts.Min(p => p.ReadUtc), Interlocked.Increment(ref _versions));
    }

    private CachedMask Read(User user, TagCloudScope scope, IReadOnlyList<CollectionFolder> libraries, TagCloudIndexSnapshot snapshot, DateTimeOffset now)
    {
        var watch = Stopwatch.StartNew();
        var titles = new bool[snapshot.Titles.Count];
        var count = 0;
        foreach (var ordinal in VisibleOrdinals(user, scope, libraries, snapshot))
        {
            if (!titles[ordinal])
            {
                titles[ordinal] = true;
                count++;
            }
        }

        _logger.LogDebug(
            "Read {Count} visible titles for user {UserId} ({Scope}, {Libraries} libraries) in {Milliseconds} ms; generation {Generation}",
            count,
            user.Id,
            scope,
            libraries.Count,
            watch.ElapsedMilliseconds,
            snapshot.Generation);
        return new CachedMask(titles, count, snapshot.Generation, now, Interlocked.Increment(ref _versions));
    }

    // The ordinals of the snapshot's titles the user can see in those libraries.
    private IEnumerable<int> VisibleOrdinals(User user, TagCloudScope scope, IReadOnlyList<CollectionFolder> libraries, TagCloudIndexSnapshot snapshot)
    {
        if (LibraryAccess.TopParentIds(libraries).Length == 0)
        {
            yield break;
        }

        var query = _access.CreateQuery(user, libraries.Select(l => l.Id));
        if (query is null)
        {
            yield break;
        }

        query.IncludeItemTypes = TitleReader.KindsOf(scope);
        query.Recursive = true;
        query.IsVirtualItem = false;
        query.DtoOptions = TitleReader.NoImagesOrUserData();

        foreach (BaseItem item in _library.GetItemList(query))
        {
            if (!LibraryAccess.IsOwned(item) && snapshot.Ordinals.TryGetValue(item.Id, out var ordinal))
            {
                yield return ordinal;
            }
        }
    }

    private sealed class CachedMask(bool[] titles, int count, long generation, DateTimeOffset readUtc, long version)
    {
        public bool[] Titles { get; } = titles;

        public int Count { get; } = count;

        public long Generation { get; } = generation;

        // When the titles were read; for a union, when its oldest part was.
        public DateTimeOffset ReadUtc { get; } = readUtc;

        // Unique to this read of the mask, so what is kept over it (the "unwatched only" lists) is kept per read.
        public long Version { get; } = version;

        public long LastUse { get; set; }
    }
}
