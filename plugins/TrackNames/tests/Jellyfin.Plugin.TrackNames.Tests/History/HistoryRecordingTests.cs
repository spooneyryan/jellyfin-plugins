using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tests.Overrides;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Overrides.OverrideFixture;

namespace Jellyfin.Plugin.TrackNames.Tests.History;

/// <summary>
/// The audit log as the applier fills it: a rename, a rename of a renamed track, the same name again, a reset (also by
/// naming the file's own title, also of an item gone), and Track Names' own changes after Jellyfin read a file again
/// (a stale mark, a name the file now has); then Undo: what it puts back, and every way the track can have changed since.
/// </summary>
public sealed class HistoryRecordingTests : IDisposable
{
    private const string Ridley = "Commentary with Ridley Scott";
    private const string Russell = "Commentary with Russell Crowe";
    private static readonly Guid Admin = new("a0000000-0000-0000-0000-000000000001");
    private readonly OverrideFixture _f = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARename_IsOneEntryPerTrack_WithWhatShowedBefore_AndAfter()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());

        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        var entries = await _f.EntriesAsync();
        Assert.Equal([2, 3], entries.Select(e => e.AudioPosition!.Value));
        var entry = entries[0];
        Assert.Equal((HistoryKinds.Rename, HistorySources.Manual, HistoryWhere.Jellyfin), (entry.Kind, entry.Source, entry.Where));
        Assert.Equal((movie.Id, "Gladiator", "Gladiator", movie.Path), (entry.ItemId, entry.ItemName, entry.VersionName, entry.Path));
        Assert.Equal(("ENG - DOLBY", Ridley), (entry.OldName, entry.NewName));
        Assert.Null(entry.Before);
        Assert.Equal((Ridley, "commentary"), (entry.After!.Name, entry.After.Kind));
        Assert.Equal("ENG - DOLBY", entry.Fingerprint!.FileTitle);
        Assert.Equal(_f.Time.GetUtcNow().UtcDateTime, entry.ChangedUtc);
        Assert.Equal(Guid.Empty, entry.ChangedBy);
        Assert.True(entry.Undoable);
        Assert.NotEqual(entries[0].Id, entries[1].Id);
    }

    [Fact]
    public async Task ARenameOfARenamedTrack_KeepsTheFirstNameAsBefore_AndTheSameNameAgain_RecordsNothing()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var first = (await _f.RecordAsync(movie.Id))!.Track(2)!;
        _f.Time.Advance(TimeSpan.FromMinutes(1));

        await _f.RenameAsync(movie, (2, Ridley));
        Assert.Single(await _f.EntriesAsync());
        Assert.Equal(first, (await _f.RecordAsync(movie.Id))!.Track(2));

        await _f.RenameAsync(movie, (2, "Director's Commentary"));

        var second = (await _f.EntriesAsync())[1];
        Assert.Equal((Ridley, "Director's Commentary"), (second.OldName, second.NewName));
        Assert.Equal(first, second.Before);
    }

    [Fact]
    public async Task AReset_AndARenameToTheFilesOwnTitle_AreResets()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));

        await _f.RenameAsync(movie, (2, "ENG - DOLBY"));
        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 3, Admin, Ct));
        await _f.RenameAsync(movie, (2, "ENG - DOLBY"));

        var resets = (await _f.EntriesAsync()).Skip(2).ToList();
        Assert.Equal(2, resets.Count);
        Assert.All(resets, e => Assert.Equal((HistoryKinds.Reset, "ENG - DOLBY"), (e.Kind, e.NewName)));
        Assert.Equal((2, Ridley), (resets[0].AudioPosition!.Value, resets[0].OldName));
        Assert.Equal((3, Russell, Admin), (resets[1].AudioPosition!.Value, resets[1].OldName, resets[1].ChangedBy!.Value));
        Assert.All(resets, e => Assert.Null(e.After));
        Assert.Equal(Russell, resets[1].Before!.Name);
    }

    [Fact]
    public async Task AResetOfAnItemGone_TakesItsNameAndPathFromTheRecord()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));

        Assert.True(await _f.Applier.ResetAsync(movie.Id, null, 2, null, Ct));

        var reset = (await _f.EntriesAsync())[1];
        Assert.Equal((HistoryKinds.Reset, "Gladiator", movie.Path, Ridley, "ENG - DOLBY"), (reset.Kind, reset.ItemName, reset.Path, reset.OldName, reset.NewName));
        Assert.Null(reset.ChangedBy);
    }

    [Fact]
    public async Task ANameThatGoesStale_IsASystemEntry_Once_ThatCantBeUndone()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 8192, Written);

        _f.Probe(movie, OverrideRulesTests.Base(second: "Director's Commentary"));
        await _f.EntriesAsync();
        _f.Probe(movie, OverrideRulesTests.Base(second: "Director's Commentary"));

        var stale = Assert.Single((await _f.EntriesAsync()).Skip(2));
        Assert.Equal((HistoryKinds.Stale, HistorySources.System, 2), (stale.Kind, stale.Source, stale.AudioPosition!.Value));
        Assert.Null(stale.ChangedBy);
        Assert.Equal((Ridley, "Director's Commentary"), (stale.OldName, stale.NewName));
        Assert.StartsWith(StaleReasons.FileNamed, stale.Detail, StringComparison.Ordinal);
        Assert.Equal(OverrideState.Stale, stale.After!.State);
        Assert.False(stale.Undoable);
    }

    [Fact]
    public async Task ANameTheFileNowHas_IsADroppedEntry()
    {
        var movie = _f.AddMovie("Gladiator", Gladiator());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        WriteFile(movie.Path, 4096, Written.AddMinutes(5), content: 1);

        _f.Probe(movie, Gladiator(second: Ridley, third: Russell));

        var dropped = (await _f.EntriesAsync()).Skip(2).ToList();
        Assert.Equal([2, 3], dropped.Select(e => e.AudioPosition!.Value));
        Assert.All(dropped, e => Assert.Equal((HistoryKinds.Dropped, HistorySources.System), (e.Kind, e.Source)));
        Assert.All(dropped, e => Assert.Null(e.After));
    }

    [Fact]
    public async Task ANameThatStaysPutBack_RecordsNothing()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));

        _f.Probe(movie, OverrideRulesTests.Base());
        await _f.Applier.RunPassAsync("Test", prune: true, null, Ct);

        Assert.Single(await _f.EntriesAsync());
    }

    [Fact]
    public async Task Undo_OfARename_PutsTheFilesNameBack_AsAResetEntry()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley), (3, Russell));
        var rename = (await _f.EntriesAsync())[0];

        var undo = await _f.Applier.UndoAsync(movie, rename, Admin, Ct);

        Assert.Equal(new string?[] { null, "ENG - DOLBY", Russell }, _f.Titles(movie.Id));
        Assert.Null((await _f.RecordAsync(movie.Id))!.Track(2));
        Assert.Equal((HistoryKinds.Reset, rename.Id, Ridley, "ENG - DOLBY", Admin), (undo.Kind, undo.UndoOf!.Value, undo.OldName, undo.NewName, undo.ChangedBy!.Value));
        Assert.Equal(rename.After, undo.Before);
        Assert.Null(undo.After);
    }

    [Fact]
    public async Task Undo_OfASecondRename_PutsTheFirstNameBack_AsItWas_ThenTheFirstCanBeUndoneToo()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        await _f.RenameAsync(movie, (2, "Director's Commentary"));
        var entries = await _f.EntriesAsync();

        var undo = await _f.Applier.UndoAsync(movie, entries[1], null, Ct);

        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
        Assert.Equal(entries[0].After, (await _f.RecordAsync(movie.Id))!.Track(2));
        Assert.Equal((HistoryKinds.Rename, "Director's Commentary", Ridley), (undo.Kind, undo.OldName, undo.NewName));

        await _f.Applier.UndoAsync(movie, entries[0], null, Ct);
        Assert.Equal("ENG - DOLBY", _f.Titles(movie.Id)[1]);
        Assert.Null(await _f.RecordAsync(movie.Id));
    }

    [Fact]
    public async Task Undo_OfAReset_PutsTheNameBack_AndAnUndoOfTheUndo_TakesItAwayAgain()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 2, null, Ct));
        var reset = (await _f.EntriesAsync())[1];

        var undo = await _f.Applier.UndoAsync(movie, reset, null, Ct);

        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
        Assert.Equal(reset.Before, (await _f.RecordAsync(movie.Id))!.Track(2));

        // A probe afterwards keeps it: the record is the one it was.
        _f.Probe(movie, OverrideRulesTests.Base());
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);

        await _f.Applier.UndoAsync(movie, undo, null, Ct);
        Assert.Equal("ENG - DOLBY", _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task Undo_AfterALaterRename_OrReset_Is409_AndChangesNothing()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var rename = (await _f.EntriesAsync())[0];
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        await _f.RenameAsync(movie, (2, "Director's Commentary"));

        var later = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, rename, null, Ct));

        Assert.Equal((PluginErrorKind.Conflict, UndoRefusals.RenamedSince), (later.Kind, later.Code));
        Assert.Contains("Director's Commentary", later.Message, StringComparison.Ordinal);
        Assert.Equal("Director's Commentary", _f.Titles(movie.Id)[1]);

        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 2, null, Ct));
        var reset = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, rename, null, Ct));
        Assert.Equal(UndoRefusals.ResetSince, reset.Code);

        // An undo of a reset when the track was named again since.
        var resetEntry = (await _f.EntriesAsync())[2];
        await _f.RenameAsync(movie, (2, Russell));
        var renamed = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, resetEntry, null, Ct));
        Assert.Equal(UndoRefusals.RenamedSince, renamed.Code);
        Assert.Equal(Russell, _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task Undo_OfANameGoneStale_Is409_Stale()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var rename = (await _f.EntriesAsync())[0];
        WriteFile(movie.Path, 8192, Written);
        _f.Probe(movie, OverrideRulesTests.Base(second: "Director's Commentary"));
        await _f.EntriesAsync();

        var error = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, rename, null, Ct));

        Assert.Equal(UndoRefusals.Stale, error.Code);
        Assert.Contains("FileNamed", error.Message, StringComparison.Ordinal);
        Assert.Equal("Director's Commentary", _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public async Task Undo_WhenTheTrackIsAnotherNow_Is409_TrackChanged_OrFileTitleChanged()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var rename = (await _f.EntriesAsync())[0];

        // The rows say another codec at track 2, though the record wasn't checked against them yet.
        var rows = OverrideRulesTests.Base(second: Ridley);
        rows[2].Codec = "eac3";
        _f.Repository.Set(movie.Id, rows);
        var changed = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, rename, null, Ct));
        Assert.Equal(UndoRefusals.TrackChanged, changed.Code);
        Assert.Contains("Codec", changed.Message, StringComparison.Ordinal);
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);

        // An undo of a reset when the file names the track otherwise now.
        _f.Repository.Set(movie.Id, OverrideRulesTests.Base(second: Ridley));
        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 2, null, Ct));
        var reset = (await _f.EntriesAsync())[1];
        _f.Repository.Set(movie.Id, OverrideRulesTests.Base(second: "English"));
        var retitled = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, reset, null, Ct));
        Assert.Equal(UndoRefusals.FileTitleChanged, retitled.Code);
        Assert.Null(await _f.RecordAsync(movie.Id));
    }

    [Fact]
    public async Task Undo_OfASecondRename_WhenTheTrackChangedUnderTheFirst_PutsTheFirstBackStale_NeverShown()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));

        // The rows say another codec at track 2 (the file was replaced, nothing looked yet), and the track is named again.
        var rows = OverrideRulesTests.Base();
        rows[2].Codec = "eac3";
        _f.Repository.Set(movie.Id, rows);
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        await _f.RenameAsync(movie, (2, "Director's Commentary"));
        var second = (await _f.EntriesAsync())[1];
        Assert.Equal("Director's Commentary", _f.Titles(movie.Id)[1]);

        var undo = await _f.Applier.UndoAsync(movie, second, Admin, Ct);

        var kept = (await _f.RecordAsync(movie.Id))!.Track(2)!;
        Assert.Equal((Ridley, OverrideState.Stale, StaleReasons.TrackChanged), (kept.Name, kept.State, kept.StaleReason));
        Assert.Contains("Codec", kept.StaleDetail, StringComparison.Ordinal);
        Assert.Equal("ENG - DOLBY", _f.Titles(movie.Id)[1]);
        Assert.Equal(("ENG - DOLBY", second.Id), (undo.NewName, undo.UndoOf));
        Assert.Contains("isn't the track", undo.Detail, StringComparison.Ordinal);
        Assert.Contains("put back as a stale name", undo.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_OfAResetOfAStaleName_PutsTheStaleNameBack()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        WriteFile(movie.Path, 8192, Written);
        _f.Probe(movie, OverrideRulesTests.Base(second: "Director's Commentary"));
        Assert.Equal(OverrideState.Stale, (await _f.RecordAsync(movie.Id))!.Track(2)!.State);
        Assert.True(await _f.Applier.ResetAsync(movie.Id, movie, 2, Admin, Ct));
        var reset = (await _f.EntriesAsync()).Last();
        Assert.Equal(("reset", "Director's Commentary"), (reset.Kind, reset.Fingerprint!.FileTitle));

        var undo = await _f.Applier.UndoAsync(movie, reset, Admin, Ct);

        var kept = (await _f.RecordAsync(movie.Id))!.Track(2)!;
        Assert.Equal((Ridley, OverrideState.Stale, StaleReasons.FileNamed), (kept.Name, kept.State, kept.StaleReason));
        Assert.Equal("Director's Commentary", _f.Titles(movie.Id)[1]);
        Assert.Null(undo.Detail);
    }

    [Fact]
    public async Task Undo_WhenTheNameChangesBetweenTheCheckAndTheSave_IsRefused_AndKeepsTheNewName()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var rename = (await _f.EntriesAsync())[0];

        // A change that doesn't take the item's lock (a save that gave up waiting for it) lands after the first check:
        // the same name set again later, so the track and its titles still check.
        var later = _f.Time.GetUtcNow().UtcDateTime.AddMinutes(5);
        _f.Repository.OnRead = id =>
        {
            _f.Repository.OnRead = null;
            var record = _f.Store.Find(id)!;
            _f.Store.UpdateAsync(d => d.WithItem(id, record.WithTrack(2, record.Track(2)! with { ChangedUtc = later })), CancellationToken.None).GetAwaiter().GetResult();
        };

        var error = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(movie, rename, Admin, Ct));

        Assert.Equal(UndoRefusals.RenamedSince, error.Code);
        Assert.Equal(later, (await _f.RecordAsync(movie.Id))!.Track(2)!.ChangedUtc);
        Assert.Equal(Ridley, _f.Titles(movie.Id)[1]);
    }

    [Fact]
    public void TheList_IsNewestFirst_ByTime_ThenTheLaterWritten()
    {
        var at = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        HistoryEntry Entry(string kind, int minute) => new() { Id = Guid.NewGuid(), ChangedUtc = at.AddMinutes(minute), Kind = kind, Source = HistorySources.Manual, ItemId = Guid.Empty };
        var entries = new[] { Entry("a", 0), Entry("b", 2), Entry("c", 1), Entry("d", 2) };

        Assert.Equal(["d", "b", "c", "a"], HistoryService.NewestFirst(entries).Select(e => e.Kind));
    }

    [Fact]
    public async Task Undo_OfAnItemNoLongerInTheLibrary_Is409()
    {
        var movie = _f.AddMovie("Gladiator", OverrideRulesTests.Base());
        await _f.RenameAsync(movie, (2, Ridley));
        var rename = (await _f.EntriesAsync())[0];

        var error = await Assert.ThrowsAsync<PluginException>(() => _f.Applier.UndoAsync(null, rename, null, Ct));

        Assert.Equal(UndoRefusals.NotInLibrary, error.Code);
        Assert.NotNull((await _f.RecordAsync(movie.Id))!.Track(2));
    }

    public void Dispose() => _f.Dispose();
}
