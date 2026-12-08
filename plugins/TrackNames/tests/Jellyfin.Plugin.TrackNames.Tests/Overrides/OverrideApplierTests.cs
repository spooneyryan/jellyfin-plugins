using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Overrides.OverrideFixture;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// The applier against a repository that keeps rows as Jellyfin's does and real files: a rename, Jellyfin's probe
/// through the decorator (no window), the fallback after the save, a replaced file, the length checked after the save,
/// resets, items that go and come back or move, the startup and daily passes, and one item at a time.
/// </summary>
public sealed class OverrideApplierTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private const string Russell = "Commentary with Russell Crowe";
    private readonly OverrideFixture _f = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rename_KeepsTheNames_TheRecordBeforeTheRows()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        _f.Repository.OnSave = id => Assert.NotNull(_f.Store.Find(id));

        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Titles(movie.Id));
        var record = await _f.RecordAsync(movie.Id);
        Assert.Equal(new FileIdentity(movie.Path, 4096, Written) { Sample = FileSample.Of(movie.Path) }, record!.File);
        Assert.StartsWith("sha256:", record.File.Sample, StringComparison.Ordinal);
        Assert.Equal("Gladiator", record.Name);
        Assert.All(record.Tracks, t => Assert.Equal(("ENG - DOLBY", OverrideState.Applied, OverrideSources.Manual, "commentary"), (t.FileTitle, t.State, t.Source, t.Kind)));
        var tracks = _f.Applier.ReadTracks(movie);
        Assert.Equal((Ridley, "ENG - DOLBY", true), (tracks.Tracks[1].StoredTitle, tracks.Tracks[1].FileTitle, tracks.Tracks[1].HasStoredName));
    }

    [Fact]
    public async Task Rename_OfARenamedTrack_KeepsTheFilesOwnTitle()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var first = (await _f.RecordAsync(movie.Id))!.Track(2)!;

        await _f.RenameAsync(movie, (2, "Commentary with Ridley Scott (2005)"));

        var second = (await _f.RecordAsync(movie.Id))!.Track(2)!;
        Assert.Equal("ENG - DOLBY", second.FileTitle);
        Assert.True(second.ChangedUtc > first.ChangedUtc);
        Assert.Equal("Commentary with Ridley Scott (2005)", _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task Rename_ToTheFilesOwnTitle_TakesTheKeptNameAway()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        await _f.RenameAsync(movie, (2, "ENG - DOLBY"));

        Assert.Equal([3], (await _f.RecordAsync(movie.Id))!.Tracks.Select(t => t.AudioPosition));
        Assert.Equal(new string?[] { null, "ENG - DOLBY", Russell }, _f.Titles(movie.Id));
    }

    [Fact]
    public async Task Rename_OfAPositionTheFileDoesntHave_Is400_AndSavesNothing()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());

        var error = await Assert.ThrowsAsync<PluginException>(() => _f.RenameAsync(movie, (2, Ridley), (4, "Nope")));

        Assert.Equal(PluginErrorKind.Invalid, error.Kind);
        Assert.Contains("it has 3", error.Message, StringComparison.Ordinal);
        Assert.Null(await _f.RecordAsync(movie.Id));
        Assert.Equal(0, _f.Repository.Saves);
    }

    [Fact]
    public async Task Probe_ThroughTheDecorator_SavesTheNames_TheFilesNeverStored()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        var before = _f.Repository.Saves;

        _f.Probe(movie, OverrideRulesTests.Base());

        Assert.Equal(before + 1, _f.Repository.Saves);
        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Repository.Saved[^1].Titles);
        Assert.Equal((1L, 1L, 0L), (_f.Status.Saves, _f.Status.Rewritten, _f.Status.Errors));
        Assert.Empty(_f.Applier.PendingChecks);
    }

    [Fact]
    public void Probe_OfAnItemWithoutNames_PassesUntouched()
    {
        var movie = _f.AddMovie("Alien", OverrideRulesTests.Base());

        _f.Probe(movie, OverrideRulesTests.Base());

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
        Assert.Equal(0L, _f.Status.Saves);
    }

    [Fact]
    public async Task Probe_NeverThrows_LeavesTheStreamsAsTheFileHasThem_AndLogsOncePerItem()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        _f.LibraryFails = new InvalidOperationException("the library is down");

        _f.Probe(movie, OverrideRulesTests.Base());
        _f.Probe(movie, OverrideRulesTests.Base());

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
        Assert.Equal(2L, _f.Status.Errors);
        Assert.Single(_f.Logger.At(LogLevel.Warning));
    }

    [Fact]
    public void Decorator_PassesTheStreamsOn_WhatEverTheApplierDoes()
    {
        var status = DecoratorStatus.Active();
        var decorator = new MediaStreamRepositoryDecorator(_f.Repository, status, () => throw new InvalidOperationException("broken"));
        var id = Guid.NewGuid();

        decorator.SaveMediaStreams(id, OverrideRulesTests.Base(), CancellationToken.None);

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(id));
        Assert.Equal(1L, status.Errors);
        Assert.True(status.InUse);
        Assert.Equal(_f.Repository.GetMediaStreams(new() { ItemId = id }).Count, decorator.GetMediaStreams(new() { ItemId = id }).Count);
    }

    [Fact]
    public async Task Decorator_SavesAnyway_WhenTheStreamsThemselvesThrowAtTheApplier()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var streams = new FirstReadThrows(OverrideRulesTests.Base());

        _f.Decorator.SaveMediaStreams(movie.Id, streams, CancellationToken.None);

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
        Assert.Equal(1L, _f.Status.Errors);
    }

    [Fact]
    public async Task ReplacedBySwappedCopy_TheNamesGoStale_AndTheFilesNamesAreSaved()
    {
        // The two commentaries are alike but for their place; the new file has them swapped.
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 4096, Written.AddHours(1), content: 1);

        _f.Probe(movie, Gladiator());
        _f.Probe(movie, Gladiator());
        await _f.Store.FlushAsync();
        movie.DateModified = Written.AddHours(1);
        _f.Applier.OnItemUpdated(movie);

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
        var record = await _f.RecordAsync(movie.Id);
        Assert.All(record!.Tracks, t => Assert.Equal((OverrideState.Stale, StaleReasons.Ambiguous), (t.State, t.StaleReason)));
        Assert.Contains(_f.Logger.At(LogLevel.Information), e => e.Message.Contains("track 2 of item", StringComparison.Ordinal) && e.Message.Contains("Ambiguous", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangedFile_WithARealNameOfItsOwn_GoesStale_FileNamed()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 8192, Written);

        _f.Probe(movie, OverrideRulesTests.Base(second: "Director's Commentary"));

        Assert.Equal(new string?[] { null, "Director's Commentary", Russell }, _f.Titles(movie.Id));
        var record = await _f.RecordAsync(movie.Id);
        Assert.Equal((OverrideState.Stale, StaleReasons.FileNamed), (record!.Track(2)!.State, record.Track(2)!.StaleReason));
        Assert.Equal(OverrideState.Applied, record.Track(3)!.State);
    }

    [Fact]
    public async Task WrittenFile_ThatSaysTheName_DropsTheKeptName()
    {
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 4096, Written.AddMinutes(5), content: 1);

        _f.Probe(movie, Gladiator(second: Ridley, third: Russell));

        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Titles(movie.Id));
        Assert.Null(await _f.RecordAsync(movie.Id));
    }

    [Fact]
    public async Task ChangedFile_OfAnotherLength_IsCheckedAfterTheSave_AndTheFilesTitleComesBack()
    {
        // During the probe the item's run time can't be trusted, so the name is put back; once Jellyfin saved the item
        // with its new length, the check finds another cut and puts the file's title back.
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        WriteFile(movie.Path, 8192, Written.AddDays(1));

        _f.Probe(movie, OverrideRulesTests.Base(second: "English"));
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
        Assert.Contains(movie.Id, _f.Applier.PendingChecks);

        movie.Size = 8192;
        movie.DateModified = Written.AddDays(1);
        movie.RunTimeTicks = 60_000_000_000;
        _f.Applier.OnItemUpdated(movie);

        Assert.Equal(new string?[] { null, "English", "ENG - DOLBY" }, _f.Titles(movie.Id));
        var record = await _f.RecordAsync(movie.Id);
        Assert.Equal((OverrideState.Stale, StaleReasons.TrackChanged), (record!.Track(2)!.State, record.Track(2)!.StaleReason));
        Assert.Contains("DurationMs", record.Track(2)!.StaleDetail!, StringComparison.Ordinal);
        Assert.Empty(_f.Applier.PendingChecks);
    }

    [Fact]
    public async Task ChangedFile_OfTheSameLength_KeepsTheName_AndTakesTheNewFile()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        WriteFile(movie.Path, 8192, Written.AddDays(1));

        _f.Probe(movie, OverrideRulesTests.Base());
        movie.Size = 8192;
        movie.DateModified = Written.AddDays(1);
        _f.Applier.OnItemUpdated(movie);

        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
        var record = await _f.RecordAsync(movie.Id);
        Assert.Equal(new FileIdentity(movie.Path, 8192, Written.AddDays(1)) { Sample = FileSample.Of(movie.Path) }, record!.File);
        Assert.Equal(OverrideState.Applied, record.Track(2)!.State);
    }

    [Fact]
    public async Task Fallback_PutsTheNamesBackAfterTheSave_WhenTheDecoratorIsntThere()
    {
        using var f = new OverrideFixture(decorator: false);
        var movie = f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await f.RenameAsync(movie, (2, Ridley), (3, Russell));

        f.Probe(movie, OverrideRulesTests.Base(), throughDecorator: false);
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, f.Titles(movie.Id));
        f.Applier.OnItemUpdated(movie);

        Assert.Equal(new string?[] { null, Ridley, Russell }, f.Titles(movie.Id));
        Assert.False(f.Status.IsActive);
    }

    [Fact]
    public async Task Fallback_OnlyReads_WhenTheRowsShowTheNames()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        _f.Probe(movie, OverrideRulesTests.Base());
        var saves = _f.Repository.Saves;

        _f.Applier.OnItemUpdated(movie);
        _f.Applier.OnItemUpdated(_f.AddMovie("Unnamed"));

        Assert.Equal(saves, _f.Repository.Saves);
    }

    [Fact]
    public async Task Reset_PutsTheFilesTitleBack_ThenRemovesTheRecord()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 2, null, Ct));
        Assert.False(await _f.Applier.ResetAsync(movie.Id, movie, 2, null, Ct));
        Assert.False(await _f.Applier.ResetAsync(movie.Id, movie, 1, null, Ct));

        Assert.Equal(new string?[] { null, "ENG - DOLBY", Russell }, _f.Titles(movie.Id));
        Assert.Equal([3], (await _f.RecordAsync(movie.Id))!.Tracks.Select(t => t.AudioPosition));

        // A probe afterwards keeps the file's own title for track 2.
        _f.Probe(movie, OverrideRulesTests.Base());
        Assert.Equal(new string?[] { null, "ENG - DOLBY", Russell }, _f.Titles(movie.Id));

        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 3, null, Ct));
        Assert.Null(await _f.RecordAsync(movie.Id));
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
    }

    [Fact]
    public async Task Reset_OfAnItemNoLongerInTheLibrary_RemovesTheRecordOnly()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var saves = _f.Repository.Saves;

        Assert.True(await _f.Applier.ResetAsync(movie.Id, null, 2, null, Ct));

        Assert.Null(await _f.RecordAsync(movie.Id));
        Assert.Equal(saves, _f.Repository.Saves);
    }

    [Fact]
    public async Task OneItemAtATime_AProbeWaitsForTheItemsLock_AnotherItemsDoesNot()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        var other = _f.AddMovie("Alien", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        await _f.RenameAsync(other, (2, Ridley));

        var held = await _f.Locks.LockAsync(movie.Id, Ct);
        var probe = Task.Run(() => _f.Probe(movie, OverrideRulesTests.Base()), Ct);
        await Task.Run(() => _f.Probe(other, OverrideRulesTests.Base()), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await Task.Delay(300, Ct);
        Assert.False(probe.IsCompleted);

        held.Dispose();
        await probe.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
        Assert.Equal(0, _f.Locks.Count);
    }

    [Fact]
    public async Task OneItemAtATime_RenamesAndProbesOfOneItem_NeverWriteItsRowsTogether()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        var inside = 0;
        var most = 0;
        _f.Repository.OnSave = _ =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref most, now);
            Thread.Sleep(5);
            Interlocked.Decrement(ref inside);
        };

        var work = Enumerable.Range(0, 20).Select(i => i % 2 == 0
            ? _f.RenameAsync(movie, (2, "Name " + i))
            : Task.Run(() => _f.Probe(movie, OverrideRulesTests.Base()), Ct));
        await Task.WhenAll(work);

        Assert.Equal(1, most);
        var record = await _f.RecordAsync(movie.Id);
        _f.Probe(movie, OverrideRulesTests.Base());
        Assert.Equal(record!.Track(2)!.Name, _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task ItemRemoved_KeepsTheRecordOrphaned_AndTheSameIdTakesItBack()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));

        _f.Remove(movie.Id);
        _f.Applier.OnItemRemoved(movie);
        Assert.Equal(_f.Time.GetUtcNow().UtcDateTime, (await _f.RecordAsync(movie.Id))!.OrphanedUtc);

        // The drive is back: the same path, the same id.
        _f.Put(movie);
        _f.Applier.OnItemAdded(movie);
        Assert.Null((await _f.RecordAsync(movie.Id))!.OrphanedUtc);
        _f.Probe(movie, OverrideRulesTests.Base());
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task MovedFile_TheNewItemTakesTheRecord_InsideItsFirstSave()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        var moved = Move(movie, out var newItem);

        _f.Applier.OnItemRemoved(movie);
        await _f.Store.FlushAsync();
        _f.Applier.OnItemAdded(newItem);
        Assert.Equal(movie.Id, _f.Applier.PendingMoves[newItem.Id]);
        _f.Probe(newItem, OverrideRulesTests.Base());

        Assert.Equal(new string?[] { null, Ridley, Russell }, _f.Repository.Saved[^1].Titles);
        Assert.Null(await _f.RecordAsync(movie.Id));
        var record = await _f.RecordAsync(newItem.Id);
        Assert.Equal(moved, record!.File.Path);
        Assert.Null(record.OrphanedUtc);
        Assert.Empty(_f.Applier.PendingMoves);
    }

    [Fact]
    public async Task MovedFile_BeforeTheOldItemIsRemoved_IsTakenToo()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        Move(movie, out var newItem);

        _f.Applier.OnItemAdded(newItem);
        _f.Probe(newItem, OverrideRulesTests.Base());

        Assert.NotNull(await _f.RecordAsync(newItem.Id));
        Assert.Null(await _f.RecordAsync(movie.Id));
    }

    [Fact]
    public async Task CopiedFile_DoesntTakeTheRecord()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var copy = Path.Combine(_f.Folder, "copy", "Gladiator.mkv");
        WriteFile(copy, 4096, Written);
        var newItem = new Movie { Id = Guid.NewGuid(), Name = "Gladiator", Path = copy, Size = 4096, DateModified = Written, RunTimeTicks = movie.RunTimeTicks, Container = "mkv" };
        _f.Put(newItem);
        _f.Repository.Set(newItem.Id, []);

        _f.Applier.OnItemAdded(newItem);
        _f.Probe(newItem, OverrideRulesTests.Base());

        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(newItem.Id));
        Assert.NotNull(await _f.RecordAsync(movie.Id));
        Assert.Null(await _f.RecordAsync(newItem.Id));
    }

    [Fact]
    public async Task MovedFile_WithoutTheDecorator_IsTakenAfterTheSave()
    {
        using var f = new OverrideFixture(decorator: false);
        var movie = f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await f.RenameAsync(movie, (2, Ridley));
        var target = Path.Combine(f.Folder, "moved", "Gladiator.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(movie.Path, target);
        var newItem = new Movie { Id = Guid.NewGuid(), Name = "Gladiator", Path = target, RunTimeTicks = movie.RunTimeTicks, Container = "mkv" };
        f.Put(newItem);
        f.Remove(movie.Id);
        f.Applier.OnItemRemoved(movie);
        f.Applier.OnItemAdded(newItem);

        f.Applier.OnItemUpdated(newItem);
        Assert.Contains(newItem.Id, f.Applier.PendingMoves.Keys);
        f.Probe(newItem, OverrideRulesTests.Base(), throughDecorator: false);
        f.Applier.OnItemUpdated(newItem);

        Assert.Equal(Ridley, f.Titles(newItem.Id)[1]);
        Assert.NotNull(await f.RecordAsync(newItem.Id));
    }

    [Fact]
    public async Task Pass_PutsBackWhatTheRowsLost_OrphansWhatIsGone_AndPrunesOldOrphans()
    {
        var lost = _f.AddMovie("Lost", OverrideRulesTests.Base());
        var gone = _f.AddMovie("Gone", OverrideRulesTests.Base());
        var kept = _f.AddMovie("Kept", OverrideRulesTests.Base());
        await _f.RenameAsync(lost, (2, Ridley));
        await _f.RenameAsync(gone, (2, Ridley));
        await _f.RenameAsync(kept, (2, Ridley));
        var old = Guid.NewGuid();
        await _f.Store.UpdateAsync(d => d.WithItem(old, d.Items[kept.Id] with { OrphanedUtc = _f.Time.GetUtcNow().UtcDateTime.AddDays(-31) }), Ct);
        _f.Repository.Set(lost.Id, OverrideRulesTests.Base());
        _f.Remove(gone.Id);
        var saves = _f.Repository.Saves;

        var result = await _f.Applier.RunPassAsync("Daily", prune: true, null, Ct);

        Assert.Equal((3, 1, 1, 1, 0, "Completed"), (result.Items, result.Rewritten, result.Orphaned, result.Pruned, result.Skipped, result.Outcome));
        Assert.Equal(saves + 1, _f.Repository.Saves);
        Assert.Equal(Ridley, _f.Titles(lost.Id)[1]);
        Assert.NotNull((await _f.RecordAsync(gone.Id))!.OrphanedUtc);
        Assert.Null(await _f.RecordAsync(old));
        Assert.Same(result, _f.Applier.LastPass);
    }

    [Fact]
    public async Task Pass_FindsAChangeJellyfinReadWithoutThePlugin_AndMarksIt()
    {
        // The file was swapped and Jellyfin read it while the plugin wasn't looking: the rows have the new file's titles
        // and the item its new time.
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 4096, Written.AddHours(2), content: 1);
        movie.DateModified = Written.AddHours(2);
        _f.Repository.Set(movie.Id, Gladiator());

        var result = await _f.Applier.RunPassAsync("Startup", prune: false, null, Ct);

        Assert.Equal((2, 0), (result.Stale, result.Rewritten));
        Assert.All((await _f.RecordAsync(movie.Id))!.Tracks, t => Assert.Equal(StaleReasons.Ambiguous, t.StaleReason));
        Assert.Equal(new string?[] { null, "ENG - DOLBY", "ENG - DOLBY" }, _f.Titles(movie.Id));
    }

    [Fact]
    public async Task Pass_SkipsAnItemWhoseFileCantBeTold()
    {
        // Jellyfin doesn't know the file's size, and the file on disk isn't the recorded one: the rows may be of either.
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        movie.Size = 0;
        WriteFile(movie.Path, 1, Written.AddDays(3));
        _f.Repository.Set(movie.Id, OverrideRulesTests.Base());

        var result = await _f.Applier.RunPassAsync("Daily", prune: false, null, Ct);

        Assert.Equal((1, 0), (result.Skipped, result.Rewritten));
        Assert.Equal("ENG - DOLBY", _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task Pass_IsCancelledBetweenItems()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _f.Applier.RunPassAsync("Daily", prune: false, null, cancelled.Token));

        Assert.Equal("Cancelled", _f.Applier.LastPass!.Outcome);
    }

    [Fact]
    public async Task TheTitleSource_GivesTheFilesTitle_OnlyForARowThatShowsTheName()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));

        Assert.True(_f.Store.TryGetFileTitle(movie.Id, 2, Ridley, out var title));
        Assert.Equal("ENG - DOLBY", title);
        Assert.False(_f.Store.TryGetFileTitle(movie.Id, 2, "ENG - DOLBY", out _));
        Assert.False(_f.Store.TryGetFileTitle(movie.Id, 3, Ridley, out _));
        Assert.False(_f.Store.TryGetFileTitle(Guid.NewGuid(), 2, Ridley, out _));
    }

    public void Dispose() => _f.Dispose();

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    // Library Maintenance's move: the same file (size and time) at another path is a new item.
    private string Move(Movie movie, out Movie newItem)
    {
        var target = Path.Combine(_f.Folder, "moved", "Gladiator (2000).mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(movie.Path, target);
        newItem = new Movie { Id = Guid.NewGuid(), Name = "Gladiator", Path = target, RunTimeTicks = movie.RunTimeTicks, Container = "mkv" };
        _f.Put(newItem);
        _f.Remove(movie.Id);
        _f.Repository.Set(newItem.Id, []);
        return target;
    }

    /// <summary>A stream list whose first enumeration throws, as a list another plugin wraps might.</summary>
    private sealed class FirstReadThrows(MediaStream[] streams) : IReadOnlyList<MediaStream>
    {
        private int _reads;

        public int Count => streams.Length;

        public MediaStream this[int index] => streams[index];

        public IEnumerator<MediaStream> GetEnumerator()
            => Interlocked.Increment(ref _reads) == 1 ? throw new InvalidOperationException("read once") : ((IEnumerable<MediaStream>)streams).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
