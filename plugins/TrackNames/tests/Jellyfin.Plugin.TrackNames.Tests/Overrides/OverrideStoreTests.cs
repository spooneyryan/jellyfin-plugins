using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// <c>overrides.json</c>: its shape, the queue of changes (in order, off the caller's thread, failures logged
/// or thrown), the lookups the hot path uses, and a file it can't read.
/// </summary>
public sealed class OverrideStoreTests : IDisposable
{
    private static readonly Guid ItemId = new("0f0e0d0c-0b0a-0908-0706-050403020100");
    private readonly TempDirectory _temp = new();
    private readonly ListLogger _logger = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFile_HoldsEachItemsFile_AndEachTracksFingerprintNameKindSourceWhoWhenAndState()
    {
        var store = NewStore();
        await store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record()), Ct);

        var json = await File.ReadAllTextAsync(store.Documents.FilePath, Ct);

        Assert.Contains("\"Version\": 1", json, StringComparison.Ordinal);
        Assert.Contains("\"0f0e0d0c-0b0a-0908-0706-050403020100\": {", json, StringComparison.Ordinal);
        foreach (var field in new[] { "\"File\"", "\"Path\"", "\"Size\"", "\"LastWriteUtc\"", "\"Fingerprint\"", "\"FileTitle\": \"ENG - DOLBY\"", "\"Name\": \"Commentary with Ridley Scott\"", "\"Kind\": \"commentary\"", "\"Source\": \"manual\"", "\"ChangedUtc\"", "\"State\": \"Applied\"" })
        {
            Assert.Contains(field, json, StringComparison.Ordinal);
        }

        var again = NewStore();
        Assert.Equal(OverrideRulesTests.Record().Tracks.Select(t => (t.Name, t.Fingerprint)), again.Find(ItemId)!.Tracks.Select(t => (t.Name, t.Fingerprint)));
    }

    [Fact]
    public async Task Enqueue_ReturnsAtOnce_AndWritesInOrder()
    {
        var store = NewStore();
        using var gate = new ManualResetEventSlim();

        var first = store.Enqueue(
            d =>
            {
                gate.Wait(TimeSpan.FromSeconds(10));
                return d.WithItem(ItemId, OverrideRulesTests.Record() with { Name = "Step 0" });
            },
            "test");
        var tasks = Enumerable.Range(1, 20).Select(i => store.Enqueue(d => d.WithItem(ItemId, OverrideRulesTests.Record() with { Name = "Step " + i }), "test")).ToList();
        Assert.False(first.IsCompleted);
        gate.Set();
        await Task.WhenAll(tasks.Prepend(first));

        Assert.Equal("Step 20", NewStore().Find(ItemId)!.Name);
    }

    [Fact]
    public async Task EveryChangeWaiting_GoesIntoOneWrite()
    {
        var store = NewStore();
        using var gate = new ManualResetEventSlim();
        var first = store.Enqueue(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, "block");
        await Task.Delay(100, Ct);
        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();
        var waiting = ids.Select(id => store.Enqueue(d => d.WithItem(id, OverrideRulesTests.Record()), "many")).ToList();
        var asked = store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record()), Ct);

        gate.Set();
        await Task.WhenAll(waiting.Cast<Task>().Append(first).Append(asked));

        Assert.Equal(2, store.Batches);
        Assert.Equal(51, NewStore().Documents.Current.Items.Count);
    }

    [Fact]
    public async Task AChangeThatThrows_InAWrite_FailsAlone()
    {
        var store = NewStore();
        using var gate = new ManualResetEventSlim();
        _ = store.Enqueue(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, "block");
        await Task.Delay(100, Ct);
        var bad = store.UpdateAsync(_ => throw new InvalidOperationException("no"), Ct);
        var good = store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record()), Ct);

        gate.Set();

        await Assert.ThrowsAsync<InvalidOperationException>(() => bad);
        Assert.True((await good).Items.ContainsKey(ItemId));
        Assert.Equal(2, store.Batches);
    }

    [Fact]
    public async Task Enqueue_LogsAFailure_AndTheQueueGoesOn()
    {
        var store = NewStore();

        await store.Enqueue(_ => throw new InvalidOperationException("broken change"), "a broken change");
        await store.Enqueue(d => d.WithItem(ItemId, OverrideRulesTests.Record()), "a good one");

        Assert.Contains(_logger.At(LogLevel.Warning), e => e.Message.Contains("a broken change", StringComparison.Ordinal));
        Assert.NotNull(store.Find(ItemId));
    }

    [Fact]
    public async Task UpdateAsync_ThrowsTheFailure_ToTheCaller()
    {
        var store = NewStore();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateAsync(_ => throw new InvalidOperationException("no"), Ct));
        await store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record()), Ct);
        Assert.NotNull(store.Find(ItemId));
    }

    [Fact]
    public async Task AnUnreadableFile_LeavesTheStoreReadOnly_NoNamesApplied_AndChangesRefused()
    {
        Directory.CreateDirectory(_temp.Combine("data"));
        await File.WriteAllTextAsync(_temp.Combine("data", OverrideStore.FileName), "{ not json", Encoding.UTF8, Ct);
        var store = NewStore();

        Assert.True(store.TryGetCurrent(out var document));
        Assert.Empty(document.Items);
        Assert.True(store.Documents.IsReadOnly);
        var error = await Assert.ThrowsAsync<PluginException>(() => store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record()), Ct));
        Assert.Equal(PluginErrorKind.Unavailable, error.Kind);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(_temp.Combine("data", OverrideStore.FileName), Ct));
    }

    [Fact]
    public void ALockedFile_IsNoName_NeverAThrow_AndIsLoggedOnce()
    {
        Directory.CreateDirectory(_temp.Combine("data"));
        var path = _temp.Combine("data", OverrideStore.FileName);
        File.WriteAllText(path, "{}");
        var store = NewStore();
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(store.TryGetCurrent(out var document));
            Assert.Empty(document.Items);
            Assert.Null(store.Find(ItemId));
            Assert.False(store.TryGetFileTitle(ItemId, 2, "x", out _));
            Assert.Null(store.Counts());
        }

        Assert.Single(_logger.At(LogLevel.Warning));
    }

    [Fact]
    public async Task FindByFile_FindsTheRecordsOfAFilesSizeAndSecond()
    {
        var store = NewStore();
        var record = OverrideRulesTests.Record();
        await store.UpdateAsync(d => d.WithItem(ItemId, record), Ct);

        var found = store.FindByFile(record.File with { Path = @"D:\elsewhere.mkv", LastWriteUtc = record.File.LastWriteUtc!.Value.AddMilliseconds(400) });

        Assert.Equal(ItemId, Assert.Single(found).Key);
        Assert.Empty(store.FindByFile(record.File with { Size = 1 }));
        Assert.Empty(store.FindByFile(record.File with { LastWriteUtc = null }));
        Assert.Empty(store.FindByFile(null));
    }

    [Fact]
    public async Task Counts_AreItemsAppliedStaleAndOrphaned()
    {
        var store = NewStore();
        await store.UpdateAsync(d => d.WithItem(ItemId, OverrideRulesTests.Record(staleSecond: true)).WithItem(Guid.NewGuid(), OverrideRulesTests.Record() with { OrphanedUtc = DateTime.UtcNow }), Ct);

        Assert.Equal((2, 3, 1, 1), store.Counts());
    }

    public void Dispose() => _temp.Dispose();

    private OverrideStore NewStore() => new(_temp.Combine("data", OverrideStore.FileName), _logger);
}
