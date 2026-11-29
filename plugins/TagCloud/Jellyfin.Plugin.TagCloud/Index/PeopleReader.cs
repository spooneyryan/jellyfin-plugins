using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.TagCloud.Api.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TagCloud.Index;

/// <summary>
/// Reads who is credited on the titles: one read-only query of <c>PeopleBaseItemMap</c> joined to <c>Peoples</c> through
/// the server's <see cref="IDbContextFactory{TContext}"/>, and, when that can't run (no factory, or the query throws: a
/// schema change, a lock), the library's <c>GetPeople(item)</c> for each title, which is slower but uses only the public
/// API.
/// </summary>
/// <remarks>
/// <para>The same file is built for Jellyfin 10.11 and 12: both lines have the tables this reads (a <c>Peoples</c> row per
/// name and <c>PersonType</c>, "Actor", "Director", "Writer" among them, and the <c>PeopleBaseItemMap</c> rows joining
/// people to items, <c>JellyfinDbContext.Peoples</c> and <c>PeopleBaseItemMap</c>).</para>
/// <para><see cref="LastPath"/> and <see cref="LastDuration"/> are written by <see cref="ReadAll"/>, which only
/// <see cref="TagCloudIndex"/> calls, under its lock.</para>
/// </remarks>
internal sealed class PeopleReader
{
    /// <summary>The path name of the database read.</summary>
    public const string DatabasePath = "Database";

    /// <summary>The path name of the per-title fallback.</summary>
    public const string PerItemPath = "PerItem";

    /// <summary>
    /// The largest share of the titles whose credits the fallback may fail to read before the build fails. A title or two
    /// that can't be read (a damaged row) are counted without people; more than this is a server that can't read credits
    /// at the moment (a locked database), and empty people clouds published as ready would replace a good index until
    /// the next build, so the build fails and the index there is stays in use.
    /// </summary>
    public const double MaxFailedShare = 0.1;

    private static readonly string[] RoleNames = [nameof(PersonKind.Actor), nameof(PersonKind.Director), nameof(PersonKind.Writer)];
    private static readonly string[] TitleTypes = [typeof(Movie).FullName!, typeof(Series).FullName!];

    private readonly ILibraryManager _library;
    private readonly Func<IDbContextFactory<JellyfinDbContext>?> _database;
    private readonly ILogger _logger;
    private int _fallbacks;

    /// <summary>
    /// Initializes a new instance of the <see cref="PeopleReader"/> class.
    /// </summary>
    /// <param name="library">The library manager, for the fallback and for one title's patch.</param>
    /// <param name="database">The server's database context factory, or null when there is none.</param>
    /// <param name="logger">The logger.</param>
    public PeopleReader(ILibraryManager library, Func<IDbContextFactory<JellyfinDbContext>?> database, ILogger logger)
    {
        _library = library;
        _database = database;
        _logger = logger;
    }

    /// <summary>Gets the path the last full read took: <see cref="DatabasePath"/> or <see cref="PerItemPath"/>.</summary>
    public string LastPath { get; private set; } = string.Empty;

    /// <summary>Gets how long the last full read took.</summary>
    public TimeSpan LastDuration { get; private set; }

    /// <summary>
    /// Gets the source a credit counts in.
    /// </summary>
    /// <param name="kind">The person's kind on the title.</param>
    /// <returns>Actors, Directors or Writers; null for any other kind.</returns>
    public static TagCloudSource? SourceOf(PersonKind kind) => kind switch
    {
        PersonKind.Actor => TagCloudSource.Actors,
        PersonKind.Director => TagCloudSource.Directors,
        PersonKind.Writer => TagCloudSource.Writers,
        _ => null
    };

    /// <summary>
    /// Gets whether a source is one of people.
    /// </summary>
    /// <param name="source">The source.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsPeople(TagCloudSource source) => source is TagCloudSource.Actors or TagCloudSource.Directors or TagCloudSource.Writers;

    /// <summary>
    /// Reads the credits of every title.
    /// </summary>
    /// <param name="titles">The titles.</param>
    /// <returns>For each title with credits, the names in each people source.</returns>
    public IReadOnlyDictionary<Guid, Dictionary<TagCloudSource, List<string>>> ReadAll(IReadOnlyCollection<BaseItem> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
        var watch = Stopwatch.StartNew();
        var wanted = titles.Select(t => t.Id).ToHashSet();
        Dictionary<Guid, Dictionary<TagCloudSource, List<string>>> result;
        try
        {
            result = ReadFromDatabase(wanted, out var rows);
            LastPath = DatabasePath;
            _logger.LogDebug("Read {Rows} credits of {Titles} titles in one database read in {Milliseconds} ms", rows, result.Count, watch.ElapsedMilliseconds);
        }
#pragma warning disable CA1031 // Any failure of the database read falls back to the public API, which reads the same credits.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // A server where the read can't run fails it at every build: the first time is worth a Warning with the
            // exception, the later ones only a Debug line.
            if (Interlocked.Increment(ref _fallbacks) == 1)
            {
                _logger.LogWarning(ex, "Reading the credits in one database read failed; reading them title by title instead, which is slower. Later builds say so at Debug level");
            }
            else
            {
                _logger.LogDebug(ex, "Reading the credits in one database read failed again; reading them title by title");
            }

            result = ReadEachTitle(titles, watch);
            LastPath = PerItemPath;
        }

        LastDuration = watch.Elapsed;
        return result;
    }

    /// <summary>
    /// Reads one title's credits through the library (a patch).
    /// </summary>
    /// <param name="title">The title.</param>
    /// <returns>The names in each people source.</returns>
    public IReadOnlyList<(TagCloudSource Source, string Name)> ReadFor(BaseItem title)
        => _library.GetPeople(title)
            .Select(p => (Source: SourceOf(p.Type), p.Name))
            .Where(p => p.Source is not null && !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => (p.Source!.Value, p.Name))
            .ToList();

    private static void Add(Dictionary<Guid, Dictionary<TagCloudSource, List<string>>> result, Guid itemId, TagCloudSource source, string name)
    {
        if (!result.TryGetValue(itemId, out var bySource))
        {
            result[itemId] = bySource = [];
        }

        if (!bySource.TryGetValue(source, out var names))
        {
            bySource[source] = names = [];
        }

        names.Add(name);
    }

    // The fallback: one GetPeople per title. A title whose credits can't be read is counted without them rather than failing
    // the whole build, unless more than MaxFailedShare of them fail.
    private Dictionary<Guid, Dictionary<TagCloudSource, List<string>>> ReadEachTitle(IReadOnlyCollection<BaseItem> titles, Stopwatch watch)
    {
        var started = watch.ElapsedMilliseconds;
        var result = new Dictionary<Guid, Dictionary<TagCloudSource, List<string>>>();
        var failed = 0;
        Exception? first = null;
        foreach (var title in titles)
        {
            IReadOnlyList<(TagCloudSource Source, string Name)> credits;
            try
            {
                credits = ReadFor(title);
            }
#pragma warning disable CA1031 // One title's credits that can't be read leave that title without people, not the index.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failed++;
                first ??= ex;
                _logger.LogDebug(ex, "The credits of {ItemId} couldn't be read", title.Id);
                continue;
            }

            foreach (var (source, name) in credits)
            {
                Add(result, title.Id, source, name);
            }
        }

        var elapsed = watch.ElapsedMilliseconds - started;
        if (failed > titles.Count * MaxFailedShare)
        {
            // The build fails with this, and its caller logs it.
            throw new InvalidOperationException(
                string.Format(CultureInfo.InvariantCulture, "The credits of {0:N0} of {1:N0} titles couldn't be read: {2}", failed, titles.Count, first!.Message),
                first);
        }

        if (failed > 0)
        {
            _logger.LogWarning("Read the credits of {Titles} titles one by one in {Milliseconds} ms; {Failed} of them couldn't be read and are counted without people", titles.Count, elapsed, failed);
        }
        else
        {
            _logger.LogDebug("Read the credits of {Titles} titles one by one in {Milliseconds} ms", titles.Count, elapsed);
        }

        return result;
    }

    private Dictionary<Guid, Dictionary<TagCloudSource, List<string>>> ReadFromDatabase(HashSet<Guid> wanted, out int rowsRead)
    {
        var factory = _database() ?? throw new InvalidOperationException("The server has no database context factory.");
        using var context = factory.CreateDbContext();
        var rows = context.PeopleBaseItemMap.AsNoTracking()
            .Where(m => TitleTypes.Contains(m.Item.Type) && m.People.PersonType != null && RoleNames.Contains(m.People.PersonType))
            .Select(m => new { m.ItemId, m.People.Name, m.People.PersonType })
            .ToList();

        rowsRead = rows.Count;
        var result = new Dictionary<Guid, Dictionary<TagCloudSource, List<string>>>();
        foreach (var row in rows)
        {
            if (wanted.Contains(row.ItemId) && Enum.TryParse<PersonKind>(row.PersonType, out var kind) && SourceOf(kind) is { } source && !string.IsNullOrWhiteSpace(row.Name))
            {
                Add(result, row.ItemId, source, row.Name);
            }
        }

        return result;
    }
}
