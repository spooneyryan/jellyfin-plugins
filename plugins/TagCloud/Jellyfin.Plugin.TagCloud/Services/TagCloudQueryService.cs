using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Configuration;
using Jellyfin.Plugin.TagCloud.Index;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Services;

/// <summary>
/// Counts the index over one user's titles.
/// </summary>
/// <remarks>
/// <para>The user's titles are a mask over the snapshot's ordinals (<see cref="VisibilityMasks"/>), so changing the source,
/// the word count or the narrowing reads nothing from the library.</para>
/// <para>A word's titles are filtered and sorted here, over the index: what they sort and filter by (sort name, original
/// title, release date, date added, rating, picture size) is in each <see cref="TitleRecord"/>, columns of the title's
/// row read with it and patched with it, so a page of a filtered list reads nothing but the posters of that page. Only
/// "unwatched" asks the server, only for the titles still in after the other filters: played state is the user's and
/// changes with every play, which no index of titles follows. The first page asks for it; the pages after it reuse that
/// list (<see cref="FilteredCacheSize"/> lists kept), so "load more" neither asks again nor shifts the list under the
/// viewer. A list is kept for one read of the user's mask (<see cref="VisibleTitles.Version"/>): once the mask is read
/// again, for a new snapshot or because it was too old, the next page asks again.</para>
/// <para>A person's photo (<see cref="TagCloudWordDto.PersonId"/>, <see cref="TagCloudWordDto.ImageTag"/>) comes from
/// <see cref="PersonPictures"/> for the words of a people cloud that a response holds.</para>
/// </remarks>
internal sealed class TagCloudQueryService : ITagCloudQuery
{
    /// <summary>The most narrowing words one request applies.</summary>
    public const int MaxNarrowKeys = 10;

    /// <summary>The most titles one page of <c>GetTitles</c> holds.</summary>
    public const int MaxTitlesPerPage = 200;

    /// <summary>The words a cloud shows when the request doesn't say.</summary>
    public const int DefaultWords = 100;

    /// <summary>How many "unwatched only" lists are kept for the pages after the first.</summary>
    public const int FilteredCacheSize = 32;

    /// <summary>The code of the 503 while the first build of the index has failed: the page stops asking.</summary>
    public const string IndexFailedCode = "IndexFailed";

    private readonly TagCloudIndex _index;
    private readonly LibraryAccess _access;
    private readonly ILibraryManager _library;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly ILogger _logger;
    private readonly IImageProcessor? _images;
    private readonly IUserDataManager? _userData;
    private readonly VisibilityMasks _masks;
    private readonly PersonPictures _pictures;
    private readonly ConcurrentDictionary<string, CachedTitles> _filtered = new(StringComparer.Ordinal);
    private long _uses;
    private int _playedStateFailures;

    /// <summary>
    /// Initializes a new instance of the <see cref="TagCloudQueryService"/> class.
    /// </summary>
    /// <param name="index">The index.</param>
    /// <param name="access">The kit's library access.</param>
    /// <param name="library">The library manager.</param>
    /// <param name="configuration">The settings.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="images">The image processor that gives a title's poster its tag; null leaves the titles without one.</param>
    /// <param name="userData">The user data manager, for the unwatched filter; null makes that filter 503.</param>
    /// <param name="time">The clock that ages the users' masks (<see cref="VisibilityMasks.MaxAge"/>).</param>
    public TagCloudQueryService(TagCloudIndex index, LibraryAccess access, ILibraryManager library, IPluginConfigurationProvider configuration, ILogger logger, IImageProcessor? images = null, IUserDataManager? userData = null, TimeProvider? time = null)
    {
        _index = index;
        _access = access;
        _library = library;
        _configuration = configuration;
        _logger = logger;
        _images = images;
        _userData = userData;
        _masks = new VisibilityMasks(access, library, logger, time);
        _pictures = new PersonPictures(library, images, logger);
    }

    /// <inheritdoc />
    public TagCloudCapabilitiesDto GetCapabilities(bool isAdmin)
    {
        var configuration = _configuration.GetConfiguration();
        return new TagCloudCapabilitiesDto
        {
            Sources = TagCloudIndex.EnabledSources(configuration),
            MaxWordsLimit = WordsLimit(configuration),
            WordStep = PluginConfiguration.WordStep,
            TvMaxWordsDefault = Math.Clamp(configuration.TvMaxWordsDefault, PluginConfiguration.WordStep, WordsLimit(configuration)),
            AllowSharedClouds = configuration.AllowSharedClouds,
            IsAdmin = isAdmin
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<TagCloudLibraryDto> GetLibraries(User user, TagCloudScope scope)
    {
        ArgumentNullException.ThrowIfNull(user);
        TagCloudPageGate.Ensure(_configuration.GetConfiguration());
        var snapshot = RequireSnapshot();
        return _access.VisibleLibraries(user)
            .Select(library => new TagCloudLibraryDto { Id = library.Id, Name = library.Name ?? string.Empty, TitleCount = _masks.Get(user, scope, [library.Id], snapshot).Count })
            .Where(library => library.TitleCount > 0)
            .OrderBy(library => library.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(library => library.Id)
            .ToList();
    }

    /// <inheritdoc />
    public TagCloudWordsDto GetWords(User user, TagCloudSource source, TagCloudScope scope, IReadOnlyList<Guid>? libraryIds, IReadOnlyList<string>? narrow, int? limit)
    {
        ArgumentNullException.ThrowIfNull(user);
        var configuration = _configuration.GetConfiguration();
        var words = RequireWords(source, configuration, out var snapshot);
        var (titles, applied) = Narrowed(_masks.Get(user, scope, libraryIds, snapshot).Titles, words, narrow);
        var counted = words.Values
            .Select(word => (Word: word, Count: CountIn(word, titles)))
            .Where(w => w.Count > 0)
            .OrderByDescending(w => w.Count)
            .ThenBy(w => w.Word.Text, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Word.Key, StringComparer.Ordinal)
            .ToList();
        var take = Math.Clamp(limit ?? DefaultWords, PluginConfiguration.WordStep, WordsLimit(configuration));
        var people = PeopleReader.IsPeople(source);
        return new TagCloudWordsDto
        {
            Words = counted.Take(take).Select(w =>
            {
                var dto = new TagCloudWordDto { Key = w.Word.Key, Text = w.Word.Text, Count = w.Count };
                if (people && _pictures.Of(w.Word, snapshot.Generation) is { } picture)
                {
                    dto.PersonId = picture.Id;
                    dto.ImageTag = picture.ImageTag;
                }

                return dto;
            }).ToList(),
            WordCount = counted.Count,
            TitleCount = titles.Count(t => t),
            Narrow = applied,
            Generation = snapshot.Generation,
            IndexedUtc = snapshot.BuiltUtc
        };
    }

    /// <inheritdoc />
    public TagCloudTitlesDto GetTitles(User user, TagCloudSource source, TagCloudScope scope, IReadOnlyList<Guid>? libraryIds, IReadOnlyList<string>? narrow, string key, TagCloudTitleOrder order, int seed, int startIndex, int limit, TagCloudTitleSort? sort = null, bool descending = false, string? query = null, TagCloudMinResolution minResolution = TagCloudMinResolution.Any, bool unwatched = false)
        => GetTitles(user, source, scope, libraryIds, narrow, key, order, seed, startIndex, limit, new TagCloudTitleFilter { Sort = sort, Descending = descending, Query = query, MinResolution = minResolution, Unwatched = unwatched });

    /// <summary>
    /// Gets a page of one word's titles as the user sees them, filtered and sorted before the page is cut.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="source">What the word is.</param>
    /// <param name="scope">Which titles.</param>
    /// <param name="libraryIds">The libraries, or null or empty for every library the user can open.</param>
    /// <param name="narrow">Word keys the titles must also carry, or null.</param>
    /// <param name="key">The word's key.</param>
    /// <param name="order">Name or Random.</param>
    /// <param name="seed">The shuffle's seed.</param>
    /// <param name="startIndex">How many to skip (0 or more).</param>
    /// <param name="limit">The most to return (1 to 200).</param>
    /// <param name="filter">The filters and the sort, or null for none.</param>
    /// <returns>The page.</returns>
    internal TagCloudTitlesDto GetTitles(User user, TagCloudSource source, TagCloudScope scope, IReadOnlyList<Guid>? libraryIds, IReadOnlyList<string>? narrow, string key, TagCloudTitleOrder order, int seed, int startIndex, int limit, TagCloudTitleFilter? filter)
    {
        ArgumentNullException.ThrowIfNull(user);
        filter ??= new TagCloudTitleFilter();
        Validate(order, startIndex, limit, filter);
        var words = RequireWords(source, _configuration.GetConfiguration(), out var snapshot);
        var wordKey = IndexState.KeyOf(key);
        if (wordKey is null || !words.TryGetValue(wordKey, out var word))
        {
            // A word the user's titles don't carry (or none) has no titles: an empty page, never a 404 that would tell
            // a word of hidden titles from an unknown one.
            return new TagCloudTitlesDto();
        }

        var visible = _masks.Get(user, scope, libraryIds, snapshot);
        var (titles, applied) = Narrowed(visible.Titles, words, narrow);

        // Only "unwatched" is worth keeping: the other filters read nothing but the index.
        var cacheKey = filter.Unwatched
            ? string.Join(
                '\n',
                visible.Key,
                visible.Version.ToString(CultureInfo.InvariantCulture),
                snapshot.Generation.ToString(CultureInfo.InvariantCulture),
                source,
                wordKey,
                string.Join('\u001f', applied),
                order,
                seed.ToString(CultureInfo.InvariantCulture),
                filter.Sort?.ToString() ?? string.Empty,
                filter.Descending,
                TitleText.Fold(filter.Query?.Trim()),
                filter.MinResolution)
            : null;
        var use = Interlocked.Increment(ref _uses);
        if (cacheKey is null || startIndex == 0 || !_filtered.TryGetValue(cacheKey, out var list))
        {
            var carrying = word.Ordinals.Where(o => o < titles.Length && titles[o]).Select(o => snapshot.Titles[o]).OfType<TitleRecord>().ToList();
            list = new CachedTitles(Ordered(Filtered(user, carrying, filter), order, seed, filter).ToList(), carrying.Count);
            if (cacheKey is not null)
            {
                Keep(cacheKey, list);
            }
        }

        list.LastUse = use;
        return new TagCloudTitlesDto
        {
            Total = list.Titles.Count,
            Unfiltered = list.Unfiltered,
            Items = list.Titles.Skip(startIndex).Take(limit)
                .Select(t => new TagCloudTitleDto { Id = t.Id, Name = t.Name, Year = t.Year, Kind = t.Kind.ToString(), ImageTag = PrimaryImageTag(t.Id) })
                .ToList()
        };
    }

    // What a request may ask for; anything else is a 400 that says why, never a silent default.
    private static void Validate(TagCloudTitleOrder order, int startIndex, int limit, TagCloudTitleFilter filter)
    {
        if (startIndex < 0)
        {
            throw PluginException.Invalid("startIndex can't be negative.");
        }

        if (limit < 1 || limit > MaxTitlesPerPage)
        {
            throw PluginException.Invalid(string.Format(CultureInfo.InvariantCulture, "limit must be from 1 to {0}.", MaxTitlesPerPage));
        }

        if (order == TagCloudTitleOrder.Random && (filter.Sort is not null || filter.Descending))
        {
            throw PluginException.Invalid("A shuffle (order=Random) has no sort; ask for one or the other.");
        }

        if (filter.Query is { Length: > TagCloudTitleFilter.MaxQueryLength })
        {
            throw PluginException.Invalid(string.Format(CultureInfo.InvariantCulture, "The name filter takes at most {0} characters.", TagCloudTitleFilter.MaxQueryLength));
        }

        if (!Enum.IsDefined(filter.MinResolution) || (filter.Sort is { } sort && !Enum.IsDefined(sort)))
        {
            throw PluginException.Invalid("Unknown sort or minimum resolution.");
        }
    }

    private static IEnumerable<TitleRecord> Ordered(IEnumerable<TitleRecord> titles, TagCloudTitleOrder order, int seed, TagCloudTitleFilter filter)
    {
        if (order == TagCloudTitleOrder.Random && filter.Sort is null)
        {
            return titles.OrderBy(t => Shuffle(seed, t.Id)).ThenBy(t => t.Id);
        }

        var down = filter.Descending;
        var sorted = (filter.Sort ?? TagCloudTitleSort.Name) switch
        {
            // A title without the value goes last both ways round.
            TagCloudTitleSort.ReleaseDate => ByValue(titles, t => t.ReleaseDate, down),
            TagCloudTitleSort.DateAdded => ByValue(titles, t => t.DateCreated, down),
            TagCloudTitleSort.Rating => ByValue(titles, t => t.CommunityRating, down),
            _ => down ? titles.OrderByDescending(t => t.SortName, StringComparer.OrdinalIgnoreCase) : titles.OrderBy(t => t.SortName, StringComparer.OrdinalIgnoreCase)
        };
        return sorted.ThenBy(t => t.SortName, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Year).ThenBy(t => t.Id);
    }

    private static IOrderedEnumerable<TitleRecord> ByValue<T>(IEnumerable<TitleRecord> titles, Func<TitleRecord, T?> value, bool descending)
        where T : struct
    {
        var known = titles.OrderBy(t => value(t) is null ? 1 : 0);
        return descending ? known.ThenByDescending(value) : known.ThenBy(value);
    }

    private static int WordsLimit(PluginConfiguration configuration)
    {
        var limit = Math.Clamp(configuration.MaxWordsLimit, PluginConfiguration.LowestWordsLimit, PluginConfiguration.HighestWordsLimit);
        return limit - (limit % PluginConfiguration.WordStep);
    }

    private static int CountIn(IndexedWord word, bool[] titles)
    {
        var count = 0;
        foreach (var ordinal in word.Ordinals)
        {
            if (ordinal < titles.Length && titles[ordinal])
            {
                count++;
            }
        }

        return count;
    }

    // The titles carrying every narrowing word the user's titles have; keys none of them carry are dropped, so a word of
    // hidden titles can't be tested for.
    private static (bool[] Titles, IReadOnlyList<string> Applied) Narrowed(bool[] visible, IReadOnlyDictionary<string, IndexedWord> words, IReadOnlyList<string>? narrow)
    {
        var applied = new List<string>();
        var titles = visible;
        foreach (var key in (narrow ?? []).Select(IndexState.KeyOf).OfType<string>().Distinct(StringComparer.Ordinal).Take(MaxNarrowKeys))
        {
            if (!words.TryGetValue(key, out var word) || CountIn(word, visible) == 0)
            {
                continue;
            }

            var next = new bool[titles.Length];
            foreach (var ordinal in word.Ordinals)
            {
                if (ordinal < titles.Length && titles[ordinal])
                {
                    next[ordinal] = true;
                }
            }

            titles = next;
            applied.Add(key);
        }

        return (titles, applied);
    }

    // FNV-1a over the seed and the id's bytes: the same order for the same word every time.
    private static uint Shuffle(int seed, Guid id)
    {
        var hash = 2166136261u ^ (uint)seed;
        foreach (var b in id.ToByteArray())
        {
            hash = (hash ^ b) * 16777619u;
        }

        return hash;
    }

    // The cheap filters first (name, picture size: the index's own columns), then unwatched, which asks the server, on
    // what is left.
    private IEnumerable<TitleRecord> Filtered(User user, IEnumerable<TitleRecord> titles, TagCloudTitleFilter filter)
    {
        var query = TitleText.Fold(filter.Query?.Trim());
        if (query.Length > 0)
        {
            titles = titles.Where(t => TitleText.Contains(t.SearchText ?? TitleText.Fold(t.Name) + "\n" + TitleText.Fold(t.OriginalTitle), query));
        }

        if (filter.MinResolution != TagCloudMinResolution.Any)
        {
            var least = (int)filter.MinResolution;
            titles = titles.Where(t => t.Kind != BaseItemKind.Movie || TitleText.ResolutionStep(t.Width, t.Height) >= least);
        }

        if (filter.Unwatched)
        {
            if (_userData is null)
            {
                throw PluginException.Unavailable("The server's watched state can't be read.");
            }

            titles = titles.Where(t => !IsWatched(user, t)).ToList();
        }

        return titles;
    }

    // Whether the user has watched a title, as the server says it now: a movie played; a series with no episode left
    // unplayed (core's folder rule: UserItemDataDto.Played from the unplayed count). A title gone from the library since
    // the mask was read counts as not watched.
    private bool IsWatched(User user, TitleRecord title)
    {
        try
        {
            var item = _library.GetItemById(title.Id);
            if (item is null)
            {
                return false;
            }

            return item is Series
                ? _userData!.GetUserDataDto(item, null, user, new DtoOptions(false))?.Played == true
                : _userData!.GetUserData(user, item)?.Played == true;
        }
#pragma warning disable CA1031 // One title's played state that can't be read keeps it in the list rather than failing the page.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // A server where it fails, fails for every title: the first time is a Warning, the rest Debug.
            if (Interlocked.Increment(ref _playedStateFailures) == 1)
            {
                _logger.LogWarning(ex, "Played state of {ItemId} couldn't be read for user {UserId}; the title stays in the unwatched list. Later failures are logged at Debug level", title.Id, user.Id);
            }
            else
            {
                _logger.LogDebug(ex, "Played state of {ItemId} couldn't be read for user {UserId}; the title stays in the unwatched list", title.Id, user.Id);
            }

            return false;
        }
    }

    // The tag of the title's poster, as core's DtoService gives it in ImageTags.Primary, so the client's image URL is the one
    // the library's own cards use (and cached alike). Only for the page asked for, from titles the mask already let through;
    // a title gone from the library since the index was built, or one whose image can't be read, gets none (an icon card).
    private string? PrimaryImageTag(Guid id)
    {
        if (_images is null)
        {
            return null;
        }

        try
        {
            return PersonPictures.ImageTag(_images, _library.GetItemById(id));
        }
#pragma warning disable CA1031 // A poster is decoration: no failure to read one may fail the titles.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogDebug(ex, "No poster tag for {ItemId}: its image couldn't be read", id);
            return null;
        }
    }

    private void Keep(string key, CachedTitles list)
    {
        _filtered[key] = list;
        if (_filtered.Count > FilteredCacheSize)
        {
            foreach (var old in _filtered.OrderBy(f => f.Value.LastUse).Take(_filtered.Count - FilteredCacheSize).ToList())
            {
                _filtered.TryRemove(old.Key, out _);
            }
        }
    }

    // While there is no snapshot: still counting (the page asks again), or the first count failed (it stops asking).
    private TagCloudIndexSnapshot RequireSnapshot()
    {
        if (_index.Current is { } snapshot)
        {
            return snapshot;
        }

        if (_index.State == IndexStates.Failed)
        {
            throw new PluginException(PluginErrorKind.Unavailable, "The Tag Cloud couldn't be counted. The plugin's settings page says why; Count the library again there to try now.")
            {
                Code = IndexFailedCode,
                NonAdminMessage = "The Tag Cloud couldn't be counted. Ask your server's administrator."
            };
        }

        var done = _index.Done;
        var total = _index.Total;
        var message = total == 0
            ? "The Tag Cloud is being counted for the first time. Try again in a moment."
            : done < total
                ? string.Format(CultureInfo.InvariantCulture, "The Tag Cloud is being counted ({0:N0} of {1:N0} titles read). Try again in a moment.", done, total)
                : string.Format(CultureInfo.InvariantCulture, "The Tag Cloud is being counted ({0:N0} titles read, now their credits). Try again in a moment.", total);
        throw PluginException.Unavailable(message);
    }

    private IReadOnlyDictionary<string, IndexedWord> RequireWords(TagCloudSource source, PluginConfiguration configuration, out TagCloudIndexSnapshot snapshot)
    {
        TagCloudPageGate.Ensure(configuration);
        if (!TagCloudIndex.EnabledSources(configuration).Contains(source))
        {
            throw PluginException.FeatureDisabled("This cloud is turned off by your server admin.");
        }

        snapshot = RequireSnapshot();
        if (!snapshot.Words.TryGetValue(source, out var words))
        {
            // A source turned on since the last build: count it now. A build already running may hold it; if it started
            // before the source was turned on, the next request after it asks again.
            if (_index.State != IndexStates.Building)
            {
                _logger.LogInformation("The {Source} cloud is on but not in the Tag Cloud index yet, so the index is rebuilt", source);
                _index.RequestRebuild(IndexBuildReason.SourceTurnedOn);
            }

            throw PluginException.Unavailable("This cloud is being counted for the first time. Try again in a moment.");
        }

        return words;
    }

    private sealed class CachedTitles(List<TitleRecord> titles, int unfiltered)
    {
        public List<TitleRecord> Titles { get; } = titles;

        public int Unfiltered { get; } = unfiltered;

        public long LastUse { get; set; }
    }
}
