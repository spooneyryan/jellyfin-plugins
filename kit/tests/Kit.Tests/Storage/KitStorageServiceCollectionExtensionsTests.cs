using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Hosting;
using Jellyfin.Plugin.Kit.Storage;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.Kit.Tests.TestHosting;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Storage;

/// <summary>
/// The daily snapshot step of a JSON store (<see cref="KitStorageServiceCollectionExtensions.AddKitJsonStoreSnapshots"/>):
/// first among the maintenance's steps, in the store's own snapshot folder, with <c>SnapshotsToKeep</c> read at every
/// run and held to its range, and the result Diagnostics <c>Maintenance</c> shows.
/// </summary>
public sealed class KitStorageServiceCollectionExtensionsTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ListLogger _logger = new();
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 3, 1, 3, 0, 0, TimeSpan.Zero));
    private int _keep = 2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StoreFile => _directory.Combine("kittest", "notes.json");

    private string Snapshots => _directory.Combine("kittest", "snapshots");

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task TheStep_RunsFirst_WritesOneSnapshotInTheStoresOwnFolder_AndKeepsTheSettingsNumber()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d.Add(FxNote.Create(1)), Ct);
        await using var provider = Provider(services => services
            .AddKitMaintenanceStep("Later", KitMaintenanceOrder.Plugin, static (_, _) => Task.FromResult<IDictionary<string, object?>?>(null))
            .AddKitJsonStoreSnapshots(_ => store, _ => _keep));
        var maintenance = provider.GetRequiredService<KitMaintenance>();
        Assert.Equal([KitStorageServiceCollectionExtensions.SnapshotsStep, "Later"], maintenance.Steps.Select(s => s.Name));
        Assert.Equal(KitMaintenanceOrder.Snapshots, maintenance.Steps[0].Order);

        for (var day = 0; day < 3; day++)
        {
            var result = (await maintenance.Steps[0].RunAsync(Ct))!;
            Assert.Equal(["Keep", "Skipped", "Snapshot"], result.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(2, result["Keep"]);
            Assert.Null(result["Skipped"]);
            Assert.StartsWith("notes-2026030", Assert.IsType<string>(result["Snapshot"]), StringComparison.Ordinal);
            _time.Advance(TimeSpan.FromDays(1));
        }

        Assert.Equal(Snapshots, store.SnapshotDirectory);
        Assert.Equal(["notes-20260302-030000.json", "notes-20260303-030000.json"], Directory.GetFiles(Snapshots).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public async Task TheSetting_IsReadAtEveryRun_AndZeroTakesNoSnapshot()
    {
        using var store = CreateStore();
        await store.UpdateAsync(d => d.Add(FxNote.Create(1)), Ct);
        await using var provider = Provider(services => services.AddKitJsonStoreSnapshots(_ => store, _ => _keep));
        var step = provider.GetRequiredService<KitMaintenance>().Steps.Single();

        _keep = 0;
        var off = (await step.RunAsync(Ct))!;
        _keep = 1;
        var on = (await step.RunAsync(Ct))!;

        Assert.Equal((0, null, KitStorageServiceCollectionExtensions.SkippedOff), (off["Keep"], off["Snapshot"], off["Skipped"]));
        Assert.Equal("SnapshotsToKeep is 0", off["Skipped"]);
        Assert.Equal((1, null), (on["Keep"], on["Skipped"]));
        Assert.Single(Directory.GetFiles(Snapshots));
    }

    [Theory]
    [InlineData(5000, SnapshotRotation.MaxDailySnapshots, 365)]
    [InlineData(366, SnapshotRotation.MaxDailySnapshots, 365)]
    [InlineData(101, 100, 100)]
    [InlineData(int.MaxValue, 100, 100)]
    [InlineData(-3, SnapshotRotation.MaxDailySnapshots, 0)]
    public async Task ASettingOutsideItsRange_IsHeldToIt_NamedInTheResult_AndLoggedAsAWarning(int configured, int max, int kept)
    {
        // A value saved straight through Jellyfin's plugin configuration endpoint passes no settings page.
        using var store = CreateStore();
        await store.UpdateAsync(d => d.Add(FxNote.Create(1)), Ct);
        _keep = configured;
        await using var provider = Provider(services => services.AddKitJsonStoreSnapshots(_ => store, _ => _keep, maxToKeep: max));

        var result = (await provider.GetRequiredService<KitMaintenance>().Steps.Single().RunAsync(Ct))!;

        Assert.Equal((kept, configured), (result["Keep"], result["Configured"]));
        Assert.Equal(kept == 0 ? KitStorageServiceCollectionExtensions.SkippedOff : null, result["Skipped"]);
        var warning = Assert.Single(_logger.At(LogLevel.Warning));
        Assert.Contains($"SnapshotsToKeep is {configured}, outside 0 to {max}", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 7)]
    [InlineData(365, 365)]
    [InlineData(366, 365)]
    [InlineData(-1, 0)]
    public void DailySnapshotsToKeep_HoldsTheSettingToAYearOfSnapshots(int configured, int kept)
        => Assert.Equal(kept, SnapshotRotation.DailySnapshotsToKeep(configured));

    [Fact]
    public async Task AReadOnlyStore_GetsNoSnapshot_AndTheResultSaysSo()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StoreFile)!);
        await File.WriteAllTextAsync(StoreFile, """{ "Version": 4, "Notes": [] }""", Ct);
        using var store = CreateStore();
        await using var provider = Provider(services => services.AddKitJsonStoreSnapshots(_ => store, _ => _keep));

        var result = (await provider.GetRequiredService<KitMaintenance>().Steps.Single().RunAsync(Ct))!;

        Assert.Equal(StoreStatus.ReadOnlyNewerVersion, store.Status);
        Assert.Equal((2, null, "ReadOnly"), (result["Keep"], result["Snapshot"], result["Skipped"]));
        Assert.False(Directory.Exists(Snapshots));
    }

    [Fact]
    public async Task APluginWithTwoStores_RegistersAStepForEach_UnderItsOwnName()
    {
        using var notes = CreateStore();
        using var more = new JsonDocumentStore<FxNotesDocument>(_directory.Combine("kittest", "more.json"), FxNotesDocument.CurrentVersion, FxNotesDocument.CreateEmpty, FxNotesDocument.Migrations, _logger, timeProvider: _time);
        await notes.UpdateAsync(d => d.Add(FxNote.Create(1)), Ct);
        await more.UpdateAsync(d => d.Add(FxNote.Create(2)), Ct);
        await using var provider = Provider(services => services
            .AddKitJsonStoreSnapshots(_ => notes, _ => _keep)
            .AddKitJsonStoreSnapshots(_ => more, _ => _keep, "MoreSnapshots"));

        var run = await provider.GetRequiredService<KitMaintenance>().RunAsync(null, Ct);

        var steps = Assert.IsAssignableFrom<IEnumerable<IDictionary<string, object?>>>(run["Steps"]).ToList();
        Assert.Equal(["MoreSnapshots", "Snapshots"], steps.Select(s => s["Name"]));
        Assert.All(steps, s => Assert.Equal("Done", s["Outcome"]));
        Assert.Equal(["more-20260301-030000.json", "notes-20260301-030000.json"], Directory.GetFiles(Snapshots).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TwoStoresReadingOneSettingOutsideItsRange_GiveOneWarningPerRun_AndEachNamesItInItsResult()
    {
        using var notes = CreateStore();
        using var more = new JsonDocumentStore<FxNotesDocument>(_directory.Combine("kittest", "more.json"), FxNotesDocument.CurrentVersion, FxNotesDocument.CreateEmpty, FxNotesDocument.Migrations, _logger, timeProvider: _time);
        await notes.UpdateAsync(d => d.Add(FxNote.Create(1)), Ct);
        await more.UpdateAsync(d => d.Add(FxNote.Create(2)), Ct);
        _keep = 5000;
        await using var provider = Provider(services => services
            .AddKitJsonStoreSnapshots(_ => notes, _ => _keep)
            .AddKitJsonStoreSnapshots(_ => more, _ => _keep, "MoreSnapshots"));
        var maintenance = provider.GetRequiredService<KitMaintenance>();

        var run = await maintenance.RunAsync(null, Ct);
        var warning = Assert.Single(_logger.At(LogLevel.Warning));
        await maintenance.RunAsync(null, Ct);

        Assert.Equal("SnapshotsToKeep is 5000, outside 0 to 365; the daily snapshots keep 365", warning.Message);
        Assert.Equal(2, _logger.At(LogLevel.Warning).Count());
        var steps = Assert.IsAssignableFrom<IEnumerable<IDictionary<string, object?>>>(run["Steps"]).ToList();
        Assert.All(steps, s => Assert.Equal(5000, Assert.IsAssignableFrom<IDictionary<string, object?>>(s["Result"])["Configured"]));
        Assert.Equal(4, _logger.At(LogLevel.Debug).Count(e => e.Message.StartsWith("The daily snapshot of ", StringComparison.Ordinal)));
    }

    private JsonDocumentStore<FxNotesDocument> CreateStore()
        => new(StoreFile, FxNotesDocument.CurrentVersion, FxNotesDocument.CreateEmpty, FxNotesDocument.Migrations, _logger, timeProvider: _time);

    private ServiceProvider Provider(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(_directory.Path);
        var loggers = new Mock<ILoggerFactory>();
        loggers.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(_logger);
        services.AddSingleton(paths.Object);
        services.AddSingleton(Mock.Of<IServerApplicationHost>());
        services.AddSingleton(loggers.Object);
        services.AddKit(WebKit.Options());
        services.AddKitMaintenance();
        register(services);
        return services.BuildServiceProvider();
    }
}
