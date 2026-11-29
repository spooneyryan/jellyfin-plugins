using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Configuration;
using MediaBrowser.Controller.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// The index of which titles carry each word: built in full by <see cref="TagCloudIndexWorker"/> after startup and on every
/// rebuild request, and by the daily maintenance on its own thread; patched title by title by
/// <see cref="TagCloudLibraryConsumer"/>; and read by every request through <see cref="Current"/>. Builds and patches take
/// one lock, so a patch that arrives during a build waits for it and is applied after.
/// </summary>
internal sealed class TagCloudIndex : IDisposable
{
    /// <summary>The build's phase while it reads the titles.</summary>
    public const string ReadingTitles = "reading the titles";

    /// <summary>The build's phase while it reads the credits.</summary>
    public const string ReadingCredits = "reading the credits";

    /// <summary>The build's phase while it indexes the words and publishes the snapshot.</summary>
    public const string Indexing = "indexing the words";

    private readonly TitleReader _titles;
    private readonly PeopleReader _people;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Channel<IndexBuildReason> _rebuilds = Channel.CreateBounded<IndexBuildReason>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    // What requests read: published whole, never changed.
    private volatile TagCloudIndexSnapshot? _current;
    private volatile string _stateName = IndexStates.NotBuilt;

    // Written only under _lock. Describe() reads the status fields without it: a number a moment old is fine there.
    private IndexState? _state;
    private long _generation;
    private long _buildsStarted;
    private long _buildsFinished;
    private DateTime? _builtUtc;
    private int _done;
    private int _total;
    private long _buildMilliseconds;
    private long _peopleMilliseconds;
    private string _peoplePath = string.Empty;
    private int _patched;
    private string? _lastError;
    private string? _failedPhase;
    private long _failedMilliseconds;

    /// <summary>
    /// Initializes a new instance of the <see cref="TagCloudIndex"/> class.
    /// </summary>
    /// <param name="titles">The title reader.</param>
    /// <param name="people">The people reader.</param>
    /// <param name="configuration">The settings (which sources are on).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    public TagCloudIndex(TitleReader titles, PeopleReader people, IPluginConfigurationProvider configuration, ILogger logger, TimeProvider? time = null)
    {
        _titles = titles;
        _people = people;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the snapshot requests read, or null until the first build finishes.</summary>
    public TagCloudIndexSnapshot? Current => _current;

    /// <summary>Gets the state, one of <see cref="IndexStates"/>.</summary>
    public string State => _stateName;

    /// <summary>Gets how many titles the build in progress has indexed.</summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>Gets how many titles the build in progress indexes: 0 while it is still reading them.</summary>
    public int Total => Volatile.Read(ref _total);

    /// <summary>Gets what the last build was doing when it failed, and how long it had run, or null after a build that worked.</summary>
    public (string Phase, long Milliseconds)? LastFailure => _failedPhase is { } phase ? (phase, _failedMilliseconds) : null;

    /// <summary>
    /// Gets the sources the settings turn on, in the toolbar's order.
    /// </summary>
    /// <param name="configuration">The settings.</param>
    /// <returns>The sources.</returns>
    public static IReadOnlyList<TagCloudSource> EnabledSources(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var sources = new List<TagCloudSource>();
        if (configuration.EnableTags)
        {
            sources.Add(TagCloudSource.Tags);
        }

        if (configuration.EnableGenres)
        {
            sources.Add(TagCloudSource.Genres);
        }

        if (configuration.EnableActors)
        {
            sources.Add(TagCloudSource.Actors);
        }

        if (configuration.EnableDirectors)
        {
            sources.Add(TagCloudSource.Directors);
        }

        if (configuration.EnableWriters)
        {
            sources.Add(TagCloudSource.Writers);
        }

        if (configuration.EnableStudios)
        {
            sources.Add(TagCloudSource.Studios);
        }

        return sources;
    }

    /// <summary>
    /// Asks for a full rebuild; several asks before it starts make one, under the first ask's reason.
    /// </summary>
    /// <param name="reason">Why.</param>
    public void RequestRebuild(IndexBuildReason reason)
    {
        if (_rebuilds.Writer.TryWrite(reason))
        {
            _logger.LogDebug("A rebuild of the Tag Cloud index was asked for ({Reason})", reason);
        }
        else
        {
            _logger.LogDebug("A rebuild of the Tag Cloud index was asked for ({Reason}); one is already waiting to run", reason);
        }
    }

    /// <summary>
    /// Waits for the next ask for a full rebuild.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>Why the rebuild was asked for.</returns>
    public async Task<IndexBuildReason> WaitForRebuildRequestAsync(CancellationToken cancellationToken)
        => await _rebuilds.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Builds the index in full and publishes it. A failure is not logged here but by the caller that handles it (the
    /// worker, or the kit's maintenance task); <see cref="LastFailure"/> says what the build was doing.
    /// </summary>
    /// <param name="reason">Why it runs, for the log.</param>
    /// <param name="cancellationToken">Stops the build; the last snapshot stays.</param>
    /// <returns>A task that completes when the new snapshot is published.</returns>
    public async Task BuildAsync(IndexBuildReason reason, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        var phase = ReadingTitles;
        var number = Interlocked.Increment(ref _buildsStarted);
        try
        {
            _stateName = IndexStates.Building;
            Volatile.Write(ref _done, 0);
            Volatile.Write(ref _total, 0);
            var sources = EnabledSources(_configuration.GetConfiguration());
            _logger.LogDebug("Building the Tag Cloud index ({Reason}); sources: {Sources}", reason, string.Join(", ", sources));
            var titles = _titles.ReadAll();
            var titlesMilliseconds = watch.ElapsedMilliseconds;
            Volatile.Write(ref _total, titles.Count);

            phase = Indexing;
            var state = new IndexState(sources);
            var ordinals = new Dictionary<Guid, int>(titles.Count);
            foreach (var title in titles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ordinal = state.Upsert(TitleReader.ToRecord(title));
                ordinals[title.Id] = ordinal;
                SetOwnWords(state, ordinal, title, sources);
                Interlocked.Increment(ref _done);
            }

            // A build without a people source reads no credits, and says so.
            var peoplePath = string.Empty;
            var peopleMilliseconds = 0L;
            if (sources.Any(PeopleReader.IsPeople))
            {
                phase = ReadingCredits;
                foreach (var (itemId, bySource) in _people.ReadAll(titles))
                {
                    if (!ordinals.TryGetValue(itemId, out var ordinal))
                    {
                        continue;
                    }

                    foreach (var (source, names) in bySource)
                    {
                        state.SetWords(ordinal, source, names);
                    }
                }

                peopleMilliseconds = (long)_people.LastDuration.TotalMilliseconds;
                peoplePath = _people.LastPath;
            }

            phase = Indexing;
            _state = state;
            _builtUtc = _time.GetUtcNow().UtcDateTime;
            _patched = 0;
            Publish();
            _buildMilliseconds = watch.ElapsedMilliseconds;
            _peopleMilliseconds = peopleMilliseconds;
            _peoplePath = peoplePath;
            _lastError = null;
            _failedPhase = null;
            _stateName = IndexStates.Ready;
            var current = _current!;
            _logger.LogInformation(
                "Tag Cloud index built ({Reason}): {Titles} titles, {Words} words in {Milliseconds} ms (titles {TitlesMilliseconds} ms; people {PeoplePath}, {PeopleMilliseconds} ms); generation {Generation}",
                reason,
                state.Count,
                current.Words.Values.Sum(w => w.Count),
                _buildMilliseconds,
                titlesMilliseconds,
                peoplePath.Length == 0 ? "not read" : peoplePath,
                peopleMilliseconds,
                current.Generation);
        }
        catch (OperationCanceledException)
        {
            _stateName = _current is null ? IndexStates.NotBuilt : IndexStates.Ready;
            _logger.LogDebug("Building the Tag Cloud index ({Reason}) was cancelled after {Milliseconds} ms while {Phase}", reason, watch.ElapsedMilliseconds, phase);
            throw;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _failedPhase = phase;
            _failedMilliseconds = watch.ElapsedMilliseconds;
            _stateName = IndexStates.Failed;
            throw;
        }
        finally
        {
            // Cancelled or not, this build is over: Recount waits for a build that started after it asked.
            Volatile.Write(ref _buildsFinished, number);
            _lock.Release();
        }
    }

    /// <summary>
    /// Patches the index for changed and removed titles: each changed one is read again, with its credits.
    /// Before the first build there is nothing to patch; the build reads them all.
    /// </summary>
    /// <remarks>
    /// Every patch that changes something, and every patch for a changed folder or library, publishes a new generation,
    /// so every viewer's kept list of visible titles is read again (Services/VisibilityMasks). A patch that fails partway
    /// publishes what it applied before it rethrows, and a new generation even when it applied nothing: the change it
    /// could not read may be one that hides a title from someone.
    /// </remarks>
    /// <param name="changed">Ids of titles added or updated.</param>
    /// <param name="removed">Ids of titles removed.</param>
    /// <param name="cancellationToken">Stops the patch.</param>
    /// <param name="foldersChanged">Whether a folder or a library changed too: their tags are part of what decides who
    /// sees the titles under them, so a new generation is published even when no title changed.</param>
    /// <returns>How many titles changed in the index.</returns>
    public async Task<int> PatchAsync(IReadOnlyCollection<Guid> changed, IReadOnlyCollection<Guid> removed, CancellationToken cancellationToken, bool foldersChanged = false)
    {
        ArgumentNullException.ThrowIfNull(changed);
        ArgumentNullException.ThrowIfNull(removed);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = _state;
            if (state is null)
            {
                _logger.LogDebug("Library changes ignored: the Tag Cloud index isn't built yet ({Changed} changed, {Removed} removed)", changed.Count, removed.Count);
                return 0;
            }

            var watch = Stopwatch.StartNew();
            var removedCount = 0;
            var gone = 0;
            var updated = 0;
            try
            {
                foreach (var id in removed)
                {
                    removedCount += state.Remove(id) ? 1 : 0;
                }

                var people = state.Sources.Any(PeopleReader.IsPeople);
                foreach (var id in changed.Except(removed))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var title = _titles.Read(id);
                    if (title is null)
                    {
                        // No longer a title (gone, virtual, or owned by another item now).
                        gone += state.Remove(id) ? 1 : 0;
                        continue;
                    }

                    var ordinal = state.Upsert(TitleReader.ToRecord(title));
                    SetOwnWords(state, ordinal, title, state.Sources);
                    if (people)
                    {
                        var credits = _people.ReadFor(title);
                        foreach (var source in state.Sources.Where(PeopleReader.IsPeople))
                        {
                            state.SetWords(ordinal, source, credits.Where(c => c.Source == source).Select(c => c.Name));
                        }
                    }

                    updated++;
                }
            }
            catch (Exception)
            {
                // The failure itself is logged by the kit's library-change monitor, which handles it.
                _patched += removedCount + gone + updated;
                Publish();
                _logger.LogDebug(
                    "Tag Cloud index patch stopped partway: published what it applied ({Changed} changed, {Removed} removed, {Gone} no longer titles), so every viewer's titles are read again; generation {Generation}",
                    updated,
                    removedCount,
                    gone,
                    _current!.Generation);
                throw;
            }

            var count = removedCount + gone + updated;
            if (count > 0 || foldersChanged)
            {
                _patched += count;
                Publish();
                _logger.LogDebug(
                    "Tag Cloud index patched: {Changed} changed, {Removed} removed, {Gone} no longer titles, folders changed: {FoldersChanged}, in {Milliseconds} ms; generation {Generation}",
                    updated,
                    removedCount,
                    gone,
                    foldersChanged,
                    watch.ElapsedMilliseconds,
                    _current!.Generation);
            }

            return count;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Describes the index for the admin.
    /// </summary>
    /// <returns>The status.</returns>
    public TagCloudStatusDto Describe()
    {
        var current = _current;
        return new TagCloudStatusDto
        {
            State = _stateName,
            Done = Done,
            Total = Total,
            Titles = current?.TitleCount ?? 0,
            Words = current?.CountWords() ?? new Dictionary<string, int>(),
            BuiltUtc = current?.BuiltUtc,
            BuildMilliseconds = _buildMilliseconds,
            PeopleMilliseconds = _peopleMilliseconds,
            PeoplePath = _peoplePath,
            Generation = current?.Generation ?? 0,
            Patched = _patched,
            LastError = _lastError,
            BuildsStarted = Volatile.Read(ref _buildsStarted),
            BuildsFinished = Volatile.Read(ref _buildsFinished)
        };
    }

    /// <inheritdoc />
    public void Dispose() => _lock.Dispose();

    private static void SetOwnWords(IndexState state, int ordinal, BaseItem title, IEnumerable<TagCloudSource> sources)
    {
        foreach (var source in sources.Where(s => !PeopleReader.IsPeople(s)))
        {
            state.SetWords(ordinal, source, TitleReader.WordsOf(title, source));
        }
    }

    // Every publish is a new generation, which makes every viewer's kept list of visible titles be read again.
    private void Publish() => _current = _state!.ToSnapshot(Interlocked.Increment(ref _generation), _builtUtc);
}
