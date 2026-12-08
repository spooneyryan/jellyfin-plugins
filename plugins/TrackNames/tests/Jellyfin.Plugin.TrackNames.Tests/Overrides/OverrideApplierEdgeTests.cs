using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Overrides.OverrideFixture;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// The applier where timing and identity get hard: a rename that meets a save of the file, a file whose time alone
/// changed (its content sample tells it from a remux of the same size), a Blu-ray or DVD folder, a failure after a
/// title was already changed, and a moved file that two records could claim.
/// </summary>
public sealed class OverrideApplierEdgeTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private const string Russell = "Commentary with Russell Crowe";
    private readonly OverrideFixture _f = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARename_ThatMeetsASaveOfANewFile_NeverWritesTheOldRowsBack()
    {
        // The rename holds the item's lock and waits for the store; a probe that gave up waiting for the lock saves
        // the new file's streams (a fourth audio track) meanwhile.
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        using var gate = new ManualResetEventSlim();
        var blocked = _f.Store.Enqueue(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, "block");
        var rename = _f.RenameAsync(movie, (2, Ridley));
        await WaitForLockAsync(movie.Id);
        MediaStream[] newFile = [.. OverrideRulesTests.Base().Take(4), Streams.Audio(5, "ENG - DOLBY", "ac3", 2, "eng", 96_000), Streams.Subtitle(6)];
        _f.Repository.SaveMediaStreams(movie.Id, newFile.Select(RowRepository.Copy).ToList(), CancellationToken.None);

        gate.Set();
        await rename;
        await blocked;

        Assert.Equal(4, _f.Titles(movie.Id).Length);
        Assert.Equal("ENG - DOLBY", _f.Titles(movie.Id)[1]);
        var record = await _f.RecordAsync(movie.Id);
        Assert.Equal((OverrideState.Stale, StaleReasons.TrackChanged), (record!.Track(2)!.State, record.Track(2)!.StaleReason));
        Assert.Contains(_f.Logger.At(LogLevel.Information), e => e.Message.Contains("while its track names were saved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARename_ThatMeetsASaveOfTheSameFile_WritesTheNamesIntoTheNewRows()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        using var gate = new ManualResetEventSlim();
        _ = _f.Store.Enqueue(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, "block");
        var rename = _f.RenameAsync(movie, (2, Ridley));
        await WaitForLockAsync(movie.Id);
        var again = OverrideRulesTests.Base().Select(RowRepository.Copy).Append(Streams.Subtitle(9)).ToList();
        _f.Repository.SaveMediaStreams(movie.Id, again, CancellationToken.None);

        gate.Set();
        await rename;

        Assert.Equal(new string?[] { null, Ridley, "ENG - DOLBY" }, _f.Titles(movie.Id));
        Assert.Contains(_f.Repository.GetMediaStreams(new() { ItemId = movie.Id }), s => s.Index == 9);
    }

    [Fact]
    public async Task ASaveCheck_ThatWaitedForARename_NeverPutsTheOldNamesBack()
    {
        // Jellyfin's ItemUpdated arrives while a rename holds the item's lock; the check waits for the lock and must
        // compare the rows with the record as the rename left it, not as it was before the wait.
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        using var gate = new ManualResetEventSlim();
        _ = _f.Store.Enqueue(d => { gate.Wait(TimeSpan.FromSeconds(10)); return d; }, "block");
        var rename = _f.RenameAsync(movie, (2, Russell));
        await WaitForLockAsync(movie.Id);
        var updated = Task.Run(() => _f.Applier.OnItemUpdated(movie), Ct);
        await Task.Delay(300, Ct);

        gate.Set();
        await rename;
        await updated;

        Assert.Equal(new string?[] { null, Russell, "ENG - DOLBY" }, _f.Titles(movie.Id));
        Assert.Equal(Russell, (await _f.RecordAsync(movie.Id))!.Track(2)!.Name);
    }

    [Fact]
    public async Task ATouchedFile_WithAlikeTracks_KeepsItsNames_AndTheRecordTakesTheNewTime()
    {
        var movie = _f.AddMovie("Gladiator", Gladiator());
        WriteFile(movie.Path, 4096, Written, content: 3);
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        var sample = (await _f.RecordAsync(movie.Id))!.File.Sample;
        File.SetLastWriteTimeUtc(movie.Path, Written.AddHours(1));

        _f.Probe(movie, Gladiator());
        movie.DateModified = Written.AddHours(1);
        _f.Applier.OnItemUpdated(movie);

        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Repository.Saved[^1].Titles);
        var record = await _f.RecordAsync(movie.Id);
        Assert.All(record!.Tracks, t => Assert.Equal(OverrideState.Applied, t.State));
        Assert.Equal(new FileIdentity(movie.Path, 4096, Written.AddHours(1)) { Sample = sample }, record.File);
        var pass = await _f.Applier.RunPassAsync("Daily", prune: false, null, Ct);
        Assert.Equal((0, 0), (pass.Stale, pass.Skipped));
    }

    [Fact]
    public async Task ATouchedFile_ReadWithoutThePlugin_IsPutBackByThePass_NotMadeStale()
    {
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        File.SetLastWriteTimeUtc(movie.Path, Written.AddHours(2));
        movie.DateModified = Written.AddHours(2);
        _f.Repository.Set(movie.Id, Gladiator());

        var result = await _f.Applier.RunPassAsync("Startup", prune: false, null, Ct);

        Assert.Equal((0, 1), (result.Stale, result.Rewritten));
        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Titles(movie.Id));
    }

    [Fact]
    public async Task ARemuxOfTheSameSize_WithAlikeTracks_StillGoesStale()
    {
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 4096, Written.AddHours(1), content: 9);

        _f.Probe(movie, Gladiator());

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Repository.Saved[^1].Titles);
        Assert.All((await _f.RecordAsync(movie.Id))!.Tracks, t => Assert.Equal(StaleReasons.Ambiguous, t.StaleReason));
    }

    [Fact]
    public async Task ARecordWithoutASample_OnATouchedFile_StaysAmbiguous()
    {
        // A record made before the file could be sampled (or a folder's): no content check, so no guess.
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        await _f.Store.UpdateAsync(d => d.WithItem(movie.Id, d.Items[movie.Id] with { File = d.Items[movie.Id].File with { Sample = null } }), Ct);
        File.SetLastWriteTimeUtc(movie.Path, Written.AddHours(1));

        _f.Probe(movie, Gladiator());

        Assert.All((await _f.RecordAsync(movie.Id))!.Tracks, t => Assert.Equal(StaleReasons.Ambiguous, t.StaleReason));
    }

    [Fact]
    public async Task ADiscFolder_IsTheItemsFolder_SoAReprobeKeepsAlikeTracksNamed()
    {
        // A Blu-ray folder: no file to look at, so the item's own view (the folder's time, the probe's size).
        var folder = Path.Combine(_f.Folder, "media", "Gladiator (2000)");
        Directory.CreateDirectory(Path.Combine(folder, "BDMV", "STREAM"));
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Gladiator", Path = folder, Size = 31_000_000_000, DateModified = Written, RunTimeTicks = 93_000_000_000, Container = "bluray", VideoType = VideoType.BluRay };
        _f.Put(movie);
        _f.Repository.Set(movie.Id, Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        _f.Probe(movie, Gladiator());

        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Repository.Saved[^1].Titles);
        var record = await _f.RecordAsync(movie.Id);
        Assert.All(record!.Tracks, t => Assert.Equal(OverrideState.Applied, t.State));
        Assert.Null(record.File.Sample);

        movie.DateModified = Written.AddDays(1);
        _f.Probe(movie, Gladiator());

        Assert.All((await _f.RecordAsync(movie.Id))!.Tracks, t => Assert.Equal(StaleReasons.Ambiguous, t.StaleReason));
    }

    [Fact]
    public async Task AFailure_AfterATitleWasChanged_PutsTheFilesTitlesBack_BeforeJellyfinSaves()
    {
        // Track 2 is put back, track 3 changed in the file and goes stale; logging that fails, so OnSaving fails after
        // it wrote track 2's name into the streams.
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        var logger = new ThrowingLogger();
        var applier = new OverrideApplier(_f.Store, new StreamRows(_f.Repository), _f.Locks, _f.Status, _f.Configuration, () => _f.Library.Object, logger);
        var decorator = new MediaStreamRepositoryDecorator(_f.Repository, _f.Status, () => applier);
        var streams = OverrideRulesTests.Base().Select(RowRepository.Copy).ToList();
        streams[3].Codec = "eac3";

        decorator.SaveMediaStreams(movie.Id, streams, CancellationToken.None);

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Repository.Saved[^1].Titles);
        Assert.Equal(1L, _f.Status.Errors);
        Assert.Single(logger.At(LogLevel.Warning));
    }

    [Fact]
    public async Task AMovedFile_ThatTwoOrphansCouldClaim_IsTakenByNeither()
    {
        var (a, b) = (_f.AddMovie("Copy A"), _f.AddMovie("Copy B"));
        await _f.RenameAsync(a, (2, Ridley));
        await _f.RenameAsync(b, (2, Russell));
        _f.Applier.OnItemRemoved(a);
        _f.Applier.OnItemRemoved(b);
        await _f.Store.FlushAsync();
        var newItem = NewItemAt("Copy C");

        _f.Applier.OnItemAdded(newItem);

        Assert.Empty(_f.Applier.PendingMoves);
    }

    [Fact]
    public async Task AMovedFile_ThatAnOrphanAndALiveRecordCouldClaim_GoesToTheOrphan()
    {
        var (a, b) = (_f.AddMovie("Copy A"), _f.AddMovie("Copy B"));
        await _f.RenameAsync(a, (2, Ridley));
        await _f.RenameAsync(b, (2, Russell));
        _f.Applier.OnItemRemoved(a);
        await _f.Store.FlushAsync();
        var newItem = NewItemAt("Copy C");

        _f.Applier.OnItemAdded(newItem);

        Assert.Equal(a.Id, Assert.Single(_f.Applier.PendingMoves).Value);
    }

    [Fact]
    public void Decorator_LogsOnce_WhenGettingTheApplierFails()
    {
        var logger = new ListLogger();
        var decorator = new MediaStreamRepositoryDecorator(_f.Repository, _f.Status, () => throw new InvalidOperationException("broken"), logger);

        decorator.SaveMediaStreams(Guid.NewGuid(), OverrideRulesTests.Base(), CancellationToken.None);
        decorator.SaveMediaStreams(Guid.NewGuid(), OverrideRulesTests.Base(), CancellationToken.None);

        Assert.Equal(2L, _f.Status.Errors);
        Assert.Single(logger.At(LogLevel.Warning));
        Assert.Equal(2, _f.Repository.Saves);
    }

    public void Dispose() => _f.Dispose();

    private Movie NewItemAt(string name)
    {
        var path = Path.Combine(_f.Folder, "moved", name, name + ".mkv");
        WriteFile(path, 4096, Written);
        var item = new Movie { Id = Guid.NewGuid(), Name = name, Path = path, RunTimeTicks = 93_000_000_000, Container = "mkv" };
        _f.Put(item);
        return item;
    }

    private async Task WaitForLockAsync(Guid itemId)
    {
        for (var i = 0; i < 200 && _f.Locks.Count == 0; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.Equal(1, _f.Locks.Count);
        await Task.Delay(100, Ct);
        Assert.Null(_f.Locks.TryLock(itemId, TimeSpan.Zero));
    }

    // Fails on every Information entry (the stale log line inside the save), keeps the rest.
    private sealed class ThrowingLogger : ListLogger, ILogger<OverrideApplier>
    {
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
            {
                throw new InvalidOperationException("the log is down");
            }

            Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
