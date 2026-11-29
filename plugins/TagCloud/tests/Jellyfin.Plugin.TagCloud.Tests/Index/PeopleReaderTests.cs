using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.DbConfiguration;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Plugin.Kit.TestSupport.Library;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TagCloud.Api.Models;
using Jellyfin.Plugin.TagCloud.Index;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.TagCloud.Tests.Index;

/// <summary>
/// The people of a build: one grouped read of the server's database (here core's own model on SQLite), or, when that
/// can't run, one read per title, which says so once.
/// </summary>
public sealed class PeopleReaderTests : IDisposable
{
    private static readonly Guid Movie = Guid.NewGuid();
    private static readonly Guid Show = Guid.NewGuid();
    private static readonly Guid Episode = Guid.NewGuid();
    private static readonly Guid NotIndexed = Guid.NewGuid();

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Factory _factory;

    public PeopleReaderTests()
    {
        _connection.Open();
        _factory = new Factory(new DbContextOptionsBuilder<JellyfinDbContext>().UseSqlite(_connection).Options);
        using var context = _factory.CreateDbContext();
        context.Database.EnsureCreated();
        var items = new Dictionary<Guid, BaseItemEntity>
        {
            [Movie] = Item(Movie, typeof(Movie).FullName!, "Heat"),
            [Show] = Item(Show, typeof(Series).FullName!, "The Wire"),
            [Episode] = Item(Episode, typeof(Episode).FullName!, "Pilot"),
            [NotIndexed] = Item(NotIndexed, typeof(Movie).FullName!, "Not in this build")
        };
        context.BaseItems.AddRange(items.Values);
        var people = new Dictionary<string, People>(StringComparer.Ordinal);
        People Person(string name, string? type)
        {
            var key = name + "|" + type;
            if (!people.TryGetValue(key, out var person))
            {
                person = new People { Id = Guid.NewGuid(), Name = name, PersonType = type };
                people[key] = person;
                context.Peoples.Add(person);
            }

            return person;
        }

        void Credit(Guid item, string name, string? type)
        {
            var person = Person(name, type);
            context.PeopleBaseItemMap.Add(new PeopleBaseItemMap { ItemId = item, Item = items[item], PeopleId = person.Id, People = person, Role = string.Empty });
        }

        Credit(Movie, "Al Pacino", "Actor");
        Credit(Movie, "Michael Mann", "Director");
        Credit(Movie, "Michael Mann", "Writer");
        Credit(Movie, "Someone", "Producer");
        Credit(Movie, "Nobody", null);
        Credit(Show, "Dominic West", "Actor");
        Credit(Episode, "Episode Actor", "Actor");
        Credit(NotIndexed, "Elsewhere", "Actor");
        context.SaveChanges();
    }

    [Fact]
    public void TheDatabaseRead_GivesTheActorsDirectorsAndWritersOfTheTitlesAskedFor()
    {
        var log = new ListLogger();
        var reader = new PeopleReader(new FakeLibrary().Object, () => _factory, log);

        var credits = reader.ReadAll([Title<Movie>(Movie), Title<Series>(Show)]);

        Assert.Equal(PeopleReader.DatabasePath, reader.LastPath);
        Assert.Equal(new[] { Movie, Show }.Order(), credits.Keys.Order());
        Assert.Equal(["Al Pacino"], credits[Movie][TagCloudSource.Actors]);
        Assert.Equal(["Michael Mann"], credits[Movie][TagCloudSource.Directors]);
        Assert.Equal(["Michael Mann"], credits[Movie][TagCloudSource.Writers]);
        Assert.Equal([TagCloudSource.Actors, TagCloudSource.Directors, TagCloudSource.Writers], credits[Movie].Keys.Order());
        Assert.Equal(["Dominic West"], credits[Show][TagCloudSource.Actors]);
        Assert.DoesNotContain(log.Entries, e => e.Level > LogLevel.Debug);
    }

    [Fact]
    public void TheDatabaseRead_AndTheReadPerTitle_GiveTheSameCredits()
    {
        var library = new FakeLibrary();
        library.Mock.Setup(l => l.GetPeople(It.IsAny<BaseItem>())).Returns((BaseItem item) => item.Id == Movie
            ? [Info("Al Pacino", PersonKind.Actor), Info("Michael Mann", PersonKind.Director), Info("Michael Mann", PersonKind.Writer), Info("Someone", PersonKind.Producer)]
            : [Info("Dominic West", PersonKind.Actor)]);
        var titles = new BaseItem[] { Title<Movie>(Movie), Title<Series>(Show) };

        var fromDatabase = new PeopleReader(library.Object, () => _factory, NullLogger.Instance).ReadAll(titles);
        var perTitle = new PeopleReader(library.Object, () => null, NullLogger.Instance).ReadAll(titles);

        Assert.Equal(Flatten(fromDatabase), Flatten(perTitle));
    }

    [Fact]
    public void WhenTheDatabaseReadCantRun_ThePerTitleReadIsUsed_AndTheWarningComesOnce()
    {
        var library = new FakeLibrary();
        library.Mock.Setup(l => l.GetPeople(It.IsAny<BaseItem>())).Returns((BaseItem item) => item.Id == Show
            ? throw new InvalidOperationException("Broken credits")
            : [Info("Al Pacino", PersonKind.Actor)]);
        var log = new ListLogger();
        var reader = new PeopleReader(library.Object, () => throw new InvalidOperationException("No database"), log);
        // One title in eleven fails: under PeopleReader.MaxFailedShare, so it is counted without people.
        var titles = new BaseItem[] { Title<Movie>(Movie), Title<Series>(Show) }.Concat(Enumerable.Range(0, 9).Select(_ => Title<Movie>(Guid.NewGuid()))).ToArray();

        var first = reader.ReadAll(titles);
        var second = reader.ReadAll(titles);

        Assert.Equal(PeopleReader.PerItemPath, reader.LastPath);
        Assert.Equal(["Al Pacino"], first[Movie][TagCloudSource.Actors]);
        Assert.False(first.ContainsKey(Show));
        Assert.Equal(Flatten(first), Flatten(second));

        // One Warning with the exception for the fallback, the first time only; each build says which titles were counted
        // without people.
        var warnings = log.At(LogLevel.Warning).ToList();
        Assert.Single(warnings, w => w.Exception?.Message == "No database");
        Assert.Equal(2, warnings.Count(w => w.Message.Contains("1 of them couldn't be read", StringComparison.Ordinal)));
        Assert.Contains(log.At(LogLevel.Debug), d => d.Exception?.Message == "No database");
    }

    [Fact]
    public async Task WhenMostTitlesCreditsCantBeReadEither_TheBuildFails_AndThePreviousIndexStays()
    {
        var library = new FakeLibrary();
        var movies = library.Add(new CollectionFolder { Name = "Movies", PhysicalFolderIds = [Guid.NewGuid()] });
        var titles = Enumerable.Range(0, 10).Select(n => library.AddMovie("Movie " + n, 2000 + n, TimeSpan.FromMinutes(90))).ToList();
        foreach (var title in titles)
        {
            title.SortName = title.Name;
            library.SetTopParent(title, movies.PhysicalFolderIds[0]);
        }

        var broken = false;
        library.Mock.Setup(l => l.GetPeople(It.IsAny<BaseItem>())).Returns((BaseItem item) => broken && item.Id != titles[0].Id
            ? throw new InvalidOperationException("database is locked")
            : [Info("Al Pacino", PersonKind.Actor)]);
        var log = new ListLogger();
        var reader = new PeopleReader(library.Object, () => null, log);
        var configuration = new Jellyfin.Plugin.TagCloud.Tests.TestSupport.FakeConfiguration();
        using var index = new TagCloudIndex(new TitleReader(library.Object), reader, configuration, log);
        await index.BuildAsync(IndexBuildReason.Startup, CancellationToken.None);
        var good = index.Current!;
        Assert.Equal(10, good.Words[TagCloudSource.Actors]["al pacino"].Ordinals.Count);

        // Nine of ten fail, as a locked database makes them.
        broken = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => index.BuildAsync(IndexBuildReason.Admin, CancellationToken.None));

        Assert.Equal("The credits of 9 of 10 titles couldn't be read: database is locked", failure.Message);
        Assert.Equal("database is locked", failure.InnerException!.Message);
        Assert.Same(good, index.Current);
        Assert.Equal(IndexStates.Failed, index.State);
        Assert.Equal(failure.Message, index.Describe().LastError);
        Assert.DoesNotContain(log.At(LogLevel.Warning), w => w.Message.Contains("couldn't be read and are counted without people", StringComparison.Ordinal));
    }

    public void Dispose() => _connection.Dispose();

    private static BaseItemEntity Item(Guid id, string type, string name) => new() { Id = id, Type = type, Name = name };

    private static T Title<T>(Guid id)
        where T : BaseItem, new()
        => new() { Id = id, Name = id.ToString() };

    private static PersonInfo Info(string name, PersonKind kind) => new() { Name = name, Type = kind };

    private static List<string> Flatten(IReadOnlyDictionary<Guid, Dictionary<TagCloudSource, List<string>>> credits)
        => credits.SelectMany(t => t.Value.SelectMany(s => s.Value.Select(n => t.Key + "|" + s.Key + "|" + n))).Order(StringComparer.Ordinal).ToList();

    private sealed class Factory(DbContextOptions<JellyfinDbContext> options) : IDbContextFactory<JellyfinDbContext>
    {
        public JellyfinDbContext CreateDbContext() => new(options, NullLogger<JellyfinDbContext>.Instance, new Provider(), new NoLocking());
    }

    // Core's SQLite provider adds nothing the people read depends on; the model is JellyfinDbContext's own.
    private sealed class Provider : IJellyfinDatabaseProvider
    {
        public IDbContextFactory<JellyfinDbContext>? DbContextFactory { get; set; }

        public void Initialise(DbContextOptionsBuilder options, DatabaseConfigurationOptions databaseConfiguration)
        {
        }

        public void OnModelCreating(ModelBuilder modelBuilder)
        {
        }

        public void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
        }

        public Task RunScheduledOptimisation(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RunShutdownTask(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string> MigrationBackupFast(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

        public Task RestoreBackupFast(string key, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteBackup(string key) => Task.CompletedTask;

        public Task PurgeDatabase(JellyfinDbContext dbContext, IEnumerable<string>? tableNames) => Task.CompletedTask;
    }

    private sealed class NoLocking : IEntityFrameworkCoreLockingBehavior
    {
        public void Initialise(DbContextOptionsBuilder optionsBuilder)
        {
        }

        public void OnSaveChanges(JellyfinDbContext context, Action saveChanges) => saveChanges();

        public Task OnSaveChangesAsync(JellyfinDbContext context, Func<Task> saveChanges) => saveChanges();
    }
}
