using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.Kit.TestSupport.Time;
using Jellyfin.Plugin.TrackNames.History;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.History;

/// <summary>
/// <c>history.json</c>: its shape, entries recorded in order (many in one write, a failure logged and never thrown), the
/// 365 days it keeps, and a file it can't read; and the version names it keeps.
/// </summary>
public sealed class AuditLogTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private readonly TempDirectory _temp = new();
    private readonly ListLogger _logger = new();
    private readonly ManualTimeProvider _time = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Record_AppendsInOrder_AndTheFileHoldsEachField()
    {
        var log = NewLog();

        Assert.True(await log.Record([Entry("first"), Entry("second")]));
        Assert.True(await log.Record([Entry("third")]));

        Assert.Equal(["first", "second", "third"], NewLog().Current().Entries.Select(e => e.NewName));
        var json = await File.ReadAllTextAsync(log.Documents.FilePath, Ct);
        foreach (var field in new[] { "\"Version\": 1", "\"Entries\"", "\"ChangedUtc\"", "\"Source\": \"manual\"", "\"Kind\": \"rename\"", "\"Where\": \"jellyfin\"", "\"ItemName\": \"Gladiator\"", "\"VersionName\"", "\"AudioPosition\": 2", "\"OldName\": \"ENG - DOLBY\"" })
        {
            Assert.Contains(field, json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ManyRecords_Waiting_GoIntoOneWrite()
    {
        var log = NewLog();
        using var gate = new ManualResetEventSlim();
        var blocked = log.UpdateAsync(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, Ct);
        await Task.Delay(100, Ct);
        var waiting = Enumerable.Range(0, 30).Select(i => log.Record([Entry("n" + i)])).ToList();

        gate.Set();
        await blocked;
        Assert.All(await Task.WhenAll(waiting), Assert.True);

        Assert.Equal(2, log.Batches);
        Assert.Equal(30, log.Current().Entries.Count);
    }

    [Fact]
    public async Task Prune_RemovesWhatIsOlderThan365Days_Only()
    {
        var log = NewLog();
        await log.Record([Entry("old") with { ChangedUtc = Now.UtcDateTime.AddDays(-366) }, Entry("year") with { ChangedUtc = Now.UtcDateTime.AddDays(-365) }, Entry("new")]);

        Assert.Equal(1, await log.PruneAsync(Ct));
        Assert.Equal(0, await log.PruneAsync(Ct));

        Assert.Equal(["year", "new"], NewLog().Current().Entries.Select(e => e.NewName));
        Assert.Contains(_logger.At(LogLevel.Information), e => e.Message.Contains("older than 365 days", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnreadableFile_LeavesTheLogReadOnly_RecordNeverThrows_AndTheApiIs503()
    {
        Directory.CreateDirectory(_temp.Combine("data"));
        await File.WriteAllTextAsync(_temp.Combine("data", AuditLog.FileName), "{ not json", Encoding.UTF8, Ct);
        var log = NewLog();

        Assert.False(await log.Record([Entry("lost")]));
        Assert.Equal(-1, await log.PruneAsync(Ct));

        Assert.Equal(PluginErrorKind.Unavailable, Assert.Throws<PluginException>(() => log.Current()).Kind);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(_temp.Combine("data", AuditLog.FileName), Ct));
        Assert.Contains(_logger.At(LogLevel.Warning), e => e.Message.Contains("its history", StringComparison.Ordinal));
        var described = log.Describe();
        Assert.True(described.ContainsKey("StoreMessage"));
        Assert.False(described.ContainsKey("Entries"));
    }

    [Fact]
    public async Task MarkUndone_MarksOneEntry()
    {
        var log = NewLog();
        var entry = Entry("named");
        await log.Record([entry, Entry("other")]);
        var undo = Guid.NewGuid();

        await log.UpdateAsync(d => d.MarkUndone(entry.Id, undo), Ct);

        Assert.Equal(undo, log.Find(entry.Id)!.UndoneBy);
        Assert.False(log.Find(entry.Id)!.Undoable);
        Assert.Null(log.Current().Entries[1].UndoneBy);
        Assert.Null(log.Find(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(@"C:\media\Gladiator (2000)\Gladiator (2000).mkv", "Gladiator (2000)")]
    [InlineData(@"C:\media\Gladiator (2000)\Gladiator (2000) - Extended Edition.mkv", "Extended Edition")]
    [InlineData(@"C:\media\Gladiator (2000)\gladiator (2000)-4K.mp4", "4K")]
    [InlineData(@"C:\media\Gladiator (2000)\Gladiator (2000) - .mkv", "Gladiator (2000) - ")]
    [InlineData(@"C:\media\Movies\Gladiator.mkv", "Gladiator")]
    [InlineData(@"C:\media\Gladiator (2000)\VIDEO_TS\", "VIDEO_TS")]
    [InlineData("", null)]
    public void VersionName_IsWhatJellyfinCallsTheFile(string path, string? name)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() || path.Length == 0, "Windows paths: a backslash is a character of a name on Linux (the Linux rows are below).");
        Assert.Equal(name, VersionNames.Of(path));
    }

    // The same with Linux's paths, which Windows reads too.
    [Theory]
    [InlineData("/media/Gladiator (2000)/Gladiator (2000).mkv", "Gladiator (2000)")]
    [InlineData("/media/Gladiator (2000)/Gladiator (2000) - Extended Edition.mkv", "Extended Edition")]
    [InlineData("/media/Gladiator (2000)/gladiator (2000)-4K.mp4", "4K")]
    [InlineData("/media/Gladiator (2000)/Gladiator (2000) - .mkv", "Gladiator (2000) - ")]
    [InlineData("/media/Movies/Gladiator.mkv", "Gladiator")]
    [InlineData("/media/Gladiator (2000)/VIDEO_TS/", "VIDEO_TS")]
    [InlineData("/Gladiator.mkv", "Gladiator")]
    public void VersionName_IsWhatJellyfinCallsTheFile_OnLinux(string path, string? name)
    {
        Assert.Equal(name, VersionNames.Of(path));
    }

    public void Dispose() => _temp.Dispose();

    private static HistoryEntry Entry(string name) => new()
    {
        Id = Guid.NewGuid(),
        ChangedUtc = Now.UtcDateTime,
        Source = HistorySources.Manual,
        Kind = HistoryKinds.Rename,
        Where = HistoryWhere.Jellyfin,
        ItemId = Guid.NewGuid(),
        ItemName = "Gladiator",
        VersionName = "Gladiator (2000)",
        AudioPosition = 2,
        OldName = "ENG - DOLBY",
        NewName = name
    };

    private AuditLog NewLog() => new(_temp.Combine("data", AuditLog.FileName), _logger, _time);
}
