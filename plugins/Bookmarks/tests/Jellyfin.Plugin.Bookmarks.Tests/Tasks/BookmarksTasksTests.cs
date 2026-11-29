using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Bookmarks.Configuration;
using Jellyfin.Plugin.Bookmarks.Library;
using Jellyfin.Plugin.Bookmarks.Services;
using Jellyfin.Plugin.Bookmarks.Tasks;
using Jellyfin.Plugin.Bookmarks.Tests.TestSupport;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Library;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Library;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Tasks;

/// <summary>
/// Bookmarks' two tasks on the registrator's own services, as the build ships them (with the developer demos only in a
/// build that has them): the daily maintenance at 03:10 runs every step with no failure and creates every owner; the
/// post-scan task flushes the registered library-change monitor as one full pass per scan, and on a Jellyfin line this
/// build isn't for it returns at once.
/// </summary>
public sealed class BookmarksTasksTests : IDisposable
{
    private readonly FakeLibrary _library = new();
    private readonly TempDirectory _directory = new();
    private readonly Mock<IServerApplicationHost> _host = new();
    private readonly Mock<IUserManager> _users = new();

    public BookmarksTasksTests()
    {
        _host.SetupGet(h => h.ApplicationVersion).Returns(JellyfinLine.Server);
        _host.SetupGet(h => h.CoreStartupHasCompleted).Returns(true);
        _host.SetupGet(h => h.SystemId).Returns("sandbox");
        var admin = new User("admin", "DefaultAuthenticationProvider", "DefaultPasswordResetProvider") { Id = Guid.NewGuid() };
        _users.Setup(m => m.GetUserById(admin.Id)).Returns(admin);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task TheMaintenanceTask_IsBookmarksAt0310_AndRunsTheKitsSteps()
    {
        var task = new BookmarksMaintenanceTask(new ServiceCollection().BuildServiceProvider());
        Assert.Equal(("Bookmarks: Maintenance", "BookmarksMaintenance", "Bookmarks"), (task.Name, task.Key, task.Category));
        var trigger = Assert.Single(task.GetDefaultTriggers());
        Assert.Equal((TaskTriggerInfoType.DailyTrigger, new TimeSpan(3, 10, 0).Ticks), (trigger.Type, trigger.TimeOfDayTicks));

        // With the registrator's services: every step runs, and none fails.
        await using var provider = Services().BuildServiceProvider();

        await new BookmarksMaintenanceTask(provider).ExecuteAsync(new Progress<double>(), Ct);

        var run = (IDictionary<string, object?>)provider.GetRequiredService<KitMaintenance>().Describe()["LastRun"]!;
        var steps = (IEnumerable<IDictionary<string, object?>>)run["Steps"]!;
        Assert.True(Equals(0, run["Failed"]), string.Join("; ", steps.Select(s => string.Join(", ", s.Select(e => $"{e.Key}={e.Value}")))));
        Assert.Equal(
            new[] { "Snapshots", "Archive", "Users", "VerifySweep", "ResolveDetached", "Reattach", "ClipFiles", "MissingClips", "ClipArtwork" },
            steps.Select(s => (string)s["Name"]!));

        // The missing-clip sweep, the last step, ran on the registrator's services, and Diagnostics' ClipSweep entry has
        // its run; ClipRoots describes the facade (not answering here: its hosted service didn't start).
        var sources = provider.GetServices<Kit.Diagnostics.IKitDiagnosticsSource>().ToDictionary(s => s.Key, StringComparer.Ordinal);
        var sweep = Assert.IsAssignableFrom<IDictionary<string, object?>>(sources["ClipSweep"].Describe());
        Assert.Equal((30, 0), ((int)sweep["RetentionDays"]!, (int)sweep["MarkedMissing"]!));
        Assert.Null(((IDictionary<string, object?>)sweep["LastRun"]!)["Skipped"]);
        var facade = Assert.IsAssignableFrom<IDictionary<string, object?>>(sources["ClipRoots"].Describe());
        Assert.Equal("Jellyfin.Plugin.Bookmarks.Integration.ClipRootsV1.Get", facade["Facade"]);

        // Every owner could be created: the bookmarks' (and, in a build with the developer demos, the demos').
        var created = KitComponents.CreateAll<IAttachedRecordOwner>(provider, NullLogger.Instance);
        var owners = KitComponents.CreateAll<Kit.Users.IUserDataOwner>(provider, NullLogger.Instance);
#if KIT_DEMOS
        const int Expected = 2;
#else
        const int Expected = 1;
        Assert.IsType<BookmarkIdentityService>(Assert.Single(created));
        Assert.IsType<BookmarkUserDataOwner>(Assert.Single(owners));
#endif
        Assert.True(created.Count == Expected, string.Join("; ", KitComponents.Problems<IAttachedRecordOwner>(provider).Select(p => $"{p["Name"]}: {p["Problem"]}")));
        Assert.True(owners.Count == Expected, string.Join("; ", KitComponents.Problems<Kit.Users.IUserDataOwner>(provider).Select(p => $"{p["Name"]}: {p["Problem"]}")));
        Assert.Empty(KitComponents.Problems<IAttachedRecordOwner>(provider));
        Assert.Empty(KitComponents.Problems<Kit.Users.IUserDataOwner>(provider));
    }

    [Fact]
    public async Task BookmarksPostScanTask_FlushesTheRegisteredMonitor_AsOneFullPassPerScan()
    {
        var services = Services();
        var seen = new RecordingConsumer();
        services.AddSingleton(seen).AddKitLibraryConsumer<RecordingConsumer>();
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<LibraryChangeMonitor>().Subscribe();
        var task = new BookmarksPostScanTask(provider);
        var movie = _library.AddMovie("Heat", 1995, TimeSpan.FromMinutes(170));

        _library.IsScanRunning = true;
        _library.RaiseAdded(movie);
        await task.Run(new Progress<double>(), Ct);
        await task.Run(new Progress<double>(), Ct);

        Assert.Equal(2, seen.Batches.Count);
        Assert.All(seen.Batches, b => Assert.True(b.FullPass && b.DuringPostScan));
        Assert.Equal(movie.Id, Assert.Single(seen.Batches[0].Added).ItemId);
        Assert.Empty(seen.Batches[1].Added);

        // The bookmarks' own consumer, the identity service, was created and took the passes.
        Assert.Contains(KitComponents.CreateAll<ILibraryChangeConsumer>(provider, NullLogger.Instance), c => c is BookmarkIdentityService);
        Assert.Empty(KitComponents.Problems<ILibraryChangeConsumer>(provider));
    }

    [Fact]
    public async Task BookmarksPostScanTask_OnTheOtherLine_ReturnsAtOnce()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.ApplicationVersion).Returns(Version.Parse(JellyfinLine.OtherLineVersion));
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, host.Object);
        await using var provider = services.BuildServiceProvider();

        await new BookmarksPostScanTask(provider).Run(new Progress<double>(), Ct);

        Assert.False(KitAbiGuard.IsActive(provider));
        Assert.Null(provider.GetService<LibraryChangeMonitor>());
    }

    // The registrator's services with the server's own the plugin needs here, the settings at their defaults.
    private ServiceCollection Services()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(_directory.Path);
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, _host.Object);
        services.AddSingleton(_host.Object)
            .AddSingleton(paths.Object)
            .AddSingleton(_library.Object)
            .AddSingleton(_users.Object)
            .AddSingleton(Mock.Of<IUserDataManager>())
            .AddSingleton(Mock.Of<MediaBrowser.Controller.Providers.IProviderManager>())
            .AddSingleton(Mock.Of<MediaBrowser.Model.IO.IFileSystem>())
            .AddSingleton(TestData.ConfigurationProvider(new PluginConfiguration()))
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        return services;
    }

    // A consumer of every change, beside the plugin's own, that keeps the batches it got.
    private sealed class RecordingConsumer : ILibraryChangeConsumer
    {
        public List<LibraryChangeBatch> Batches { get; } = [];

        public string Name => "Recording";

        public LibraryChangeFilter Filter { get; } = new();

        public Task HandleAsync(LibraryChangeBatch batch, CancellationToken cancellationToken)
        {
            lock (Batches)
            {
                Batches.Add(batch);
            }

            return Task.CompletedTask;
        }
    }
}
