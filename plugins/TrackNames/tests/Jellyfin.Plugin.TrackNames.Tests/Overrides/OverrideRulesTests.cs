using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Overrides;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Model.Entities;
using Xunit;
using static Jellyfin.Plugin.TrackNames.Tests.Overrides.OverrideFixture;

namespace Jellyfin.Plugin.TrackNames.Tests.Overrides;

/// <summary>
/// What becomes of a kept name when Jellyfin reads its file again, branch by branch, and how the record
/// changes.
/// </summary>
public sealed class OverrideRulesTests
{
    private static readonly Guid ItemId = new("11111111-2222-3333-4444-555555555555");
    private static readonly DateTime Named = new(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
    private static readonly FileIdentity Recorded = new(@"C:\media\Gladiator.mkv", 31_457_280_000, Written);
    private static readonly Func<TrackNameWords> Words = () => new TrackNameWords(PluginConfiguration.DefaultGenericNameWords);

    [Fact]
    public void Same_PutsTheNameBack()
    {
        var decision = Decide(Record(), Base(), Recorded);

        Assert.Equal(FileIdentityMatch.Same, decision.File);
        Assert.Equal([TrackAction.Apply, TrackAction.Apply], decision.Tracks.Select(t => t.Action));
        Assert.Equal(new Dictionary<int, string> { [2] = "Commentary with Ridley Scott", [3] = "Commentary with Russell Crowe" }, decision.Titles);
        Assert.False(decision.ChangesRecord);
    }

    [Fact]
    public void SameTrackNewTitle_TheNameItself_OnAWrittenFile_DropsTheKeptName()
    {
        // Part 2 (or the user) wrote the name into the file: the file says it now.
        var decision = Decide(Record(), Base(second: "Commentary with Ridley Scott"), Recorded with { Size = Recorded.Size + 4096 });

        Assert.Equal(FileIdentityMatch.Changed, decision.File);
        Assert.Equal(TrackAction.Drop, decision.Tracks[0].Action);
        Assert.Equal(TrackAction.Apply, decision.Tracks[1].Action);
        var document = OverrideRules.Commit(Document(), decision, Named, takeChangedFile: true, clearOrphan: false);
        Assert.Equal([3], document.Items[ItemId].Tracks.Select(t => t.AudioPosition));
    }

    [Fact]
    public void SameTrackNewTitle_TheNameItself_OnTheSameFile_IsTheStoredRows_AndKeepsTheName()
    {
        // A shortcut Jellyfin doesn't probe hands its stored rows (with the kept names) back to the save.
        var decision = Decide(Record(), Base("Commentary with Ridley Scott", "Commentary with Russell Crowe"), Recorded);

        Assert.All(decision.Tracks, t => Assert.Equal(TrackAction.Apply, t.Action));
        Assert.False(decision.ChangesRecord);
    }

    [Theory]
    [InlineData("English")]
    [InlineData("Stereo 2.0")]
    [InlineData("")]
    [InlineData("Commentary")]
    public void SameTrackNewTitle_ThatSaysNothing_PutsTheNameBack_AndKeepsTheFilesNewTitle(string title)
    {
        var decision = Decide(Record(), Base(second: title), Recorded with { LastWriteUtc = Written.AddDays(1) });

        Assert.Equal(TrackAction.Apply, decision.Tracks[0].Action);
        Assert.Equal(title, decision.Tracks[0].NewFileTitle);
        var document = OverrideRules.Commit(Document(), decision, Named, takeChangedFile: false, clearOrphan: false);
        Assert.Equal(title, document.Items[ItemId].Track(2)!.FileTitle);
        Assert.Equal(Recorded, document.Items[ItemId].File);
    }

    [Fact]
    public void SameTrackNewTitle_ARealNameOfTheFilesOwn_GoesStale_FileNamed()
    {
        var decision = Decide(Record(), Base(second: "Director's Commentary"), Recorded with { LastWriteUtc = Written.AddDays(1) });

        var stale = decision.Tracks[0];
        Assert.Equal((TrackAction.Stale, StaleReasons.FileNamed, "Director's Commentary"), (stale.Action, stale.StaleReason, stale.StaleDetail));
        Assert.DoesNotContain(2, decision.Titles.Keys);
        var document = OverrideRules.Commit(Document(), decision, Named, takeChangedFile: true, clearOrphan: false);
        var track = document.Items[ItemId].Track(2)!;
        Assert.Equal((OverrideState.Stale, StaleReasons.FileNamed, (DateTime?)Named), (track.State, track.StaleReason, track.StaleUtc));
    }

    [Fact]
    public void Different_GoesStale_TrackChanged_WithTheFields()
    {
        var replaced = Base();
        replaced[2] = Streams.Audio(2, "ENG - DOLBY", "eac3", 6, "eng", 640_000);

        var decision = Decide(Record(), replaced, Recorded with { Size = 1 });

        var stale = decision.Tracks[0];
        Assert.Equal((TrackAction.Stale, StaleReasons.TrackChanged), (stale.Action, stale.StaleReason));
        Assert.Contains("Codec", stale.StaleDetail!, StringComparison.Ordinal);
        Assert.Contains("Channels", stale.StaleDetail!, StringComparison.Ordinal);
    }

    [Fact]
    public void Different_WhenTheFileHasNoSuchTrack()
    {
        var decision = Decide(Record(), [Streams.Video(0), Streams.Audio(1, null, "truehd", 8)], Recorded with { Size = 1 });

        Assert.All(decision.Tracks, t => Assert.Equal((TrackAction.Stale, StaleReasons.TrackChanged), (t.Action, t.StaleReason)));
        Assert.Equal("The file has 1 audio tracks", decision.Tracks[0].StaleDetail);
        Assert.Empty(decision.Titles);
    }

    [Fact]
    public void SiblingSwap_OnAChangedFile_IsAmbiguous_AndStaysStale()
    {
        // The two commentaries are alike in everything but their place: after the file changed, nothing tells them apart.
        var swapped = Recorded with { LastWriteUtc = Written.AddHours(1) };
        var decision = OverrideRules.Decide(ItemId, Record(alike: true), Tracks(Gladiator(), swapped), Words);

        Assert.All(decision.Tracks, t => Assert.Equal((TrackAction.Stale, StaleReasons.Ambiguous), (t.Action, t.StaleReason)));
        Assert.Equal("Alike: track 3", decision.Tracks[0].StaleDetail);
        Assert.Empty(decision.Titles);

        // Committed, then read again (the next probe of the same file): stale names are never put back by themselves.
        var document = OverrideRules.Commit(Document(alike: true), decision, Named, takeChangedFile: true, clearOrphan: false);
        var again = OverrideRules.Decide(ItemId, document.Items[ItemId], Tracks(Gladiator(), swapped), Words);
        Assert.Equal(FileIdentityMatch.Same, again.File);
        Assert.All(again.Tracks, t => Assert.Equal(TrackAction.Keep, t.Action));
        Assert.Empty(again.Titles);
    }

    [Fact]
    public void SiblingsAlike_OnTheSameFile_AreToldApartByPosition()
    {
        var decision = OverrideRules.Decide(ItemId, Record(alike: true), Tracks(Gladiator(), Recorded), Words);

        Assert.All(decision.Tracks, t => Assert.Equal((TrackMatch.Same, TrackAction.Apply), (t.Match, t.Action)));
    }

    [Fact]
    public void SiblingsAlike_OnAWrittenFile_ThatSaysTheName_DropIt_RatherThanGoStale()
    {
        // The file's title at the name's position is the kept name itself: that tells the track, alike sibling or not.
        var written = Recorded with { Size = Recorded.Size + 4096 };
        var decision = OverrideRules.Decide(ItemId, Record(alike: true), Tracks(Gladiator(second: "Commentary with Ridley Scott"), written), Words);

        Assert.Equal(TrackAction.Drop, decision.Tracks[0].Action);
        Assert.Equal((TrackAction.Stale, StaleReasons.Ambiguous), (decision.Tracks[1].Action, decision.Tracks[1].StaleReason));
    }

    [Fact]
    public void Moved_PutsTheNamesBack_AndTheRecordFollowsThePath()
    {
        var moved = Recorded with { Path = @"D:\other\Gladiator.mkv" };
        var decision = Decide(Record(), Base(), moved);

        Assert.Equal(FileIdentityMatch.Moved, decision.File);
        Assert.Equal(2, decision.Titles.Count);
        var document = OverrideRules.Commit(Document(), decision, Named, takeChangedFile: false, clearOrphan: false);
        Assert.Equal(moved, document.Items[ItemId].File);
    }

    [Fact]
    public void AMovedFile_KeepsTheRecordedSample_InCommitAndReattach()
    {
        var sampled = Record() with { File = Recorded with { Sample = "sha256:abc" } };
        var moved = Recorded with { Path = @"D:\other\Gladiator.mkv" };
        var decision = OverrideRules.Decide(ItemId, sampled, Tracks(Base(), moved), Words);

        var committed = OverrideRules.Commit(OverridesDocument.CreateEmpty().WithItem(ItemId, sampled), decision, Named, takeChangedFile: false, clearOrphan: false);
        Assert.Equal(moved with { Sample = "sha256:abc" }, committed.Items[ItemId].File);

        var newId = Guid.NewGuid();
        var orphan = OverridesDocument.CreateEmpty().WithItem(ItemId, sampled with { OrphanedUtc = Named });
        var reattached = OverrideRules.Reattach(orphan, ItemId, OverrideRules.Decide(newId, orphan.Items[ItemId], Tracks(Base(), moved), Words));
        Assert.Equal("sha256:abc", reattached.Items[newId].File.Sample);
    }

    [Fact]
    public void Retime_TakesTheNewTime_OnlyWhileTheRecordHasTheFileThatWasChecked()
    {
        var sampled = Recorded with { Sample = "sha256:abc" };
        var document = OverridesDocument.CreateEmpty().WithItem(ItemId, Record() with { File = sampled });
        var touched = sampled with { LastWriteUtc = Written.AddHours(1) };

        var after = OverrideRules.Retime(document, ItemId, sampled, touched);

        Assert.Equal(touched, after.Items[ItemId].File);
        Assert.Same(after, OverrideRules.Retime(after, ItemId, sampled, touched with { LastWriteUtc = Written.AddHours(2) }));
        Assert.Same(document, OverrideRules.Retime(document, Guid.NewGuid(), sampled, touched));
    }

    [Fact]
    public void AStaleName_IsKept_EvenWhenItsTrackMatchesAgain()
    {
        var record = Record(staleSecond: true);

        var decision = Decide(record, Base(), Recorded);

        Assert.Equal(TrackAction.Keep, decision.Tracks[0].Action);
        Assert.Equal(TrackAction.Apply, decision.Tracks[1].Action);
        Assert.Equal([3], decision.Titles.Keys);
    }

    [Fact]
    public void AStaleName_Goes_WhenAWrittenFileSaysIt()
    {
        var decision = Decide(Record(staleSecond: true), Base(second: "Commentary with Ridley Scott"), Recorded with { Size = 2 });

        Assert.Equal(TrackAction.Drop, decision.Tracks[0].Action);
    }

    [Fact]
    public void Commit_TakesAChangedFile_OnlyWhenAsked_WithItsFingerprints()
    {
        var changed = Recorded with { Size = Recorded.Size + 1 };
        var tracks = Base();
        tracks[2].BitRate = 200_000;
        var decision = Decide(Record(sameAsSecond: false), tracks, changed);

        var kept = OverrideRules.Commit(Document(sameAsSecond: false), decision, Named, takeChangedFile: false, clearOrphan: false);
        var taken = OverrideRules.Commit(Document(sameAsSecond: false), decision, Named, takeChangedFile: true, clearOrphan: false);

        Assert.Equal(Recorded, kept.Items[ItemId].File);
        Assert.Equal(changed, taken.Items[ItemId].File);
        Assert.Equal(200_000, taken.Items[ItemId].Track(2)!.Fingerprint.BitRate);
        Assert.Equal("ENG - DOLBY", taken.Items[ItemId].Track(2)!.FileTitle);
    }

    [Fact]
    public void Commit_NeverChangesALaterNaming()
    {
        // A stale mark decided against the first naming must not land on a rename made since.
        var decision = Decide(Record(), Base(second: "Director's Commentary"), Recorded with { Size = 3 });
        var renamed = Document().WithItem(ItemId, Record().WithTrack(2, Record().Track(2)! with { Name = "Newer", ChangedUtc = Named.AddMinutes(1) }));

        var document = OverrideRules.Commit(renamed, decision, Named, takeChangedFile: false, clearOrphan: false);

        Assert.Equal(OverrideState.Applied, document.Items[ItemId].Track(2)!.State);
        Assert.Equal("Newer", document.Items[ItemId].Track(2)!.Name);
    }

    [Fact]
    public void Commit_ClearsTheOrphanMark_WhenAsked()
    {
        var orphaned = Document().WithItem(ItemId, Record() with { OrphanedUtc = Named });
        var decision = OverrideRules.Decide(ItemId, orphaned.Items[ItemId], Tracks(Base(), Recorded), Words);

        Assert.Null(OverrideRules.Commit(orphaned, decision, Named, takeChangedFile: false, clearOrphan: true).Items[ItemId].OrphanedUtc);
        Assert.Same(orphaned, OverrideRules.Commit(orphaned, decision, Named, takeChangedFile: false, clearOrphan: false));
    }

    [Fact]
    public void Commit_RemovesTheItem_WhenItsLastNameGoes()
    {
        var single = Document().WithItem(ItemId, Record().WithTrack(3, null));
        var decision = OverrideRules.Decide(ItemId, single.Items[ItemId], Tracks(Base(second: "Commentary with Ridley Scott"), Recorded with { Size = 9 }), Words);

        Assert.Empty(OverrideRules.Commit(single, decision, Named, takeChangedFile: true, clearOrphan: false).Items);
    }

    [Fact]
    public void OrphanAndUnorphan_MarkOnce()
    {
        var orphaned = OverrideRules.Orphan(Document(), ItemId, Named);
        Assert.Equal(Named, orphaned.Items[ItemId].OrphanedUtc);
        Assert.Same(orphaned, OverrideRules.Orphan(orphaned, ItemId, Named.AddDays(1)));
        Assert.Same(orphaned, OverrideRules.Orphan(orphaned, Guid.NewGuid(), Named));
        Assert.Null(OverrideRules.Unorphan(orphaned, ItemId).Items[ItemId].OrphanedUtc);
    }

    [Fact]
    public void Prune_RemovesOrphansOlderThan30Days_Only()
    {
        var young = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var document = Document()
            .WithItem(ItemId, Record() with { OrphanedUtc = Named.AddDays(-31) })
            .WithItem(young, Record() with { OrphanedUtc = Named.AddDays(-29) })
            .WithItem(attached, Record());

        var pruned = OverrideRules.Prune(document, Named, out var gone);

        Assert.Equal([ItemId], gone);
        Assert.Equal(new[] { young, attached }.Order(), pruned.Items.Keys.Order());
        Assert.Same(pruned, OverrideRules.Prune(pruned, Named, out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void Reattach_MovesTheRecordToTheNewItem_WithTheNewFile()
    {
        var newId = Guid.NewGuid();
        var document = Document().WithItem(ItemId, Record() with { OrphanedUtc = Named });
        var moved = Recorded with { Path = @"D:\moved\Gladiator.mkv" };
        var decision = OverrideRules.Decide(newId, document.Items[ItemId], Tracks(Base(), moved), Words);

        Assert.True(decision.AllApplied);
        var after = OverrideRules.Reattach(document, ItemId, decision);

        Assert.False(after.Items.ContainsKey(ItemId));
        Assert.Equal(moved, after.Items[newId].File);
        Assert.Null(after.Items[newId].OrphanedUtc);
        var taken = document.WithItem(newId, Record());
        Assert.Same(taken, OverrideRules.Reattach(taken, ItemId, decision));
    }

    [Fact]
    public void Reattach_DoesNothing_WhenTheRecordChangedSince()
    {
        var newId = Guid.NewGuid();
        var document = Document();
        var decision = OverrideRules.Decide(newId, document.Items[ItemId], Tracks(Base(), Recorded with { Path = @"D:\x.mkv" }), Words);
        var changed = document.WithItem(ItemId, Record().WithTrack(3, null));

        Assert.Same(changed, OverrideRules.Reattach(changed, ItemId, decision));
    }

    [Fact]
    public void ApplyTitles_CountsTheFilesOwnAudio_AfterExternalStreams()
    {
        // External subtitles and audio are numbered first; the positions are the file's own audio tracks.
        MediaStream[] streams = [Streams.ExternalSubtitle(0), Streams.ExternalAudio(1, "Commentary file"), .. Base().Select(s => { s.Index += 2; return s; })];

        var changed = OverrideRules.ApplyTitles(streams, new Dictionary<int, string?> { [2] = "Named", [9] = "Nowhere" });

        Assert.Equal(1, changed);
        Assert.Equal("Named", streams[4].Title);
        Assert.Equal("Commentary file", streams[1].Title);
        Assert.Equal(0, OverrideRules.ApplyTitles(streams, new Dictionary<int, string?> { [2] = "Named" }));
    }

    [Fact]
    public void ShowsNames_LooksAtTheAppliedNamesOnly()
    {
        var rows = Base("Commentary with Ridley Scott", "ENG - DOLBY");

        Assert.False(OverrideRules.ShowsNames(rows, Record()));
        Assert.True(OverrideRules.ShowsNames(rows, Record() with { Tracks = [Record().Track(2)!, Record().Track(3)! with { State = OverrideState.Stale }] }));
    }

    /// <summary>Gets the classic file with its two commentaries told apart by bit rate (the second at 96 kb/s).</summary>
    internal static MediaStream[] Base(string? second = "ENG - DOLBY", string? third = "ENG - DOLBY")
    {
        var streams = Gladiator(second, third);
        streams[3].BitRate = 96_000;
        return streams;
    }

    internal static OverrideItemRecord Record(bool staleSecond = false, bool sameAsSecond = true, bool alike = false)
    {
        var tracks = Tracks(alike ? Gladiator() : Base(), Recorded);
        return new OverrideItemRecord
        {
            Name = "Gladiator",
            File = Recorded,
            Tracks =
            [
                Track(tracks, 2, "Commentary with Ridley Scott") with { State = staleSecond ? OverrideState.Stale : OverrideState.Applied, StaleReason = staleSecond ? StaleReasons.Ambiguous : null },
                .. sameAsSecond ? [Track(tracks, 3, "Commentary with Russell Crowe")] : Array.Empty<OverrideTrackRecord>(),
            ]
        };
    }

    private static OverrideTrackRecord Track(ItemTracks tracks, int position, string name) => new()
    {
        AudioPosition = position,
        Fingerprint = tracks.Fingerprint(position)!,
        Name = name,
        Kind = TrackKinds.Commentary,
        ChangedUtc = Named
    };

    private static OverridesDocument Document(bool sameAsSecond = true, bool alike = false) => OverridesDocument.CreateEmpty().WithItem(ItemId, Record(sameAsSecond: sameAsSecond, alike: alike));

    private static ItemTracks Tracks(MediaStream[] streams, FileIdentity file)
        => TrackReader.FromStreams(ItemId, file, 93_000_000_000, "mkv", streams, NoStoredNames.Instance);

    private static OverrideDecision Decide(OverrideItemRecord record, MediaStream[] streams, FileIdentity file)
        => OverrideRules.Decide(ItemId, record, Tracks(streams, file), Words);
}
