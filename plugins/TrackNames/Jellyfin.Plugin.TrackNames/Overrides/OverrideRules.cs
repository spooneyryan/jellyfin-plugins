using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// The rules for kept names, without any I/O: what becomes of them when Jellyfin reads a file again
/// (<see cref="Decide"/>), how the record changes (<see cref="Commit"/>, <see cref="Reattach"/>), and writing them into
/// a list of streams (<see cref="ApplyTitles"/>).
/// </summary>
internal static class OverrideRules
{
    /// <summary>How long a record waits for its item to come back after it left the library: 30 days.</summary>
    public const int OrphanDays = 30;

    /// <summary>
    /// Decides each kept name of an item against the file's tracks now.
    /// </summary>
    /// <remarks>
    /// <para>A name that is stale stays stale and isn't put back; the user decides. Only when the file was written to
    /// and now gives its track this very name does the stale name go, as an applied one would.</para>
    /// <para>For an applied name, <see cref="TrackFingerprint.Check"/> on the recorded file and track:</para>
    /// <list type="bullet">
    /// <item><see cref="TrackMatch.Same"/>: put back.</item>
    /// <item><see cref="TrackMatch.SameTrackNewTitle"/>: the file's title changed. When it is the kept name itself and the
    /// file was written to (<see cref="FileIdentityMatch.Changed"/>), the file says it now and the kept name goes (checked
    /// first, so an alike sibling doesn't make it <see cref="TrackMatch.Ambiguous"/>: the name itself tells the track); the
    /// same title on an unchanged file is the stored rows coming back (a shortcut Jellyfin doesn't probe), and the name
    /// stays. A title that says nothing (<see cref="TrackNameWords"/>: empty, generic or only a kind) doesn't count
    /// against the name: it is put back, and the record keeps the new title as the file's. A real name of the file's
    /// own makes it stale (<see cref="StaleReasons.FileNamed"/>): the user chooses.</item>
    /// <item><see cref="TrackMatch.Different"/>: stale, <see cref="StaleReasons.TrackChanged"/>.</item>
    /// <item><see cref="TrackMatch.Ambiguous"/>: stale, <see cref="StaleReasons.Ambiguous"/>.</item>
    /// </list>
    /// </remarks>
    /// <param name="itemId">The item.</param>
    /// <param name="record">Its record.</param>
    /// <param name="current">The file's tracks now, with the file's own titles and the file's identity now
    /// (<see cref="ItemTracks.File"/>).</param>
    /// <param name="words">The name rules, made only when a title changed.</param>
    /// <returns>The decision.</returns>
    public static OverrideDecision Decide(Guid itemId, OverrideItemRecord record, ItemTracks current, Func<TrackNameWords> words)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(words);
        var file = FileIdentity.Compare(record.File, current.File);
        TrackNameWords? rules = null;
        var decisions = new List<TrackDecision>(record.Tracks.Count);
        foreach (var kept in record.Tracks.OrderBy(t => t.AudioPosition))
        {
            var track = kept.AudioPosition >= 1 && kept.AudioPosition <= current.Tracks.Count ? current.Tracks[kept.AudioPosition - 1] : null;
            if (kept.State == OverrideState.Stale)
            {
                var says = track is not null && file == FileIdentityMatch.Changed && string.Equals(track.FileTitle, kept.Name, StringComparison.Ordinal);
                decisions.Add(new TrackDecision(kept, TrackMatch.Different, says ? TrackAction.Drop : TrackAction.Keep, track));
                continue;
            }

            if (file == FileIdentityMatch.Changed && track is not null && string.Equals(track.FileTitle, kept.Name, StringComparison.Ordinal)
                && TrackFingerprint.Match(kept.Fingerprint, current.Fingerprint(kept.AudioPosition)) != TrackMatch.Different)
            {
                // The written file gives the track at the name's position this very name: that tells the track, even
                // beside an alike sibling, and the file says it now.
                decisions.Add(new TrackDecision(kept, TrackMatch.SameTrackNewTitle, TrackAction.Drop, track));
                continue;
            }

            var match = TrackFingerprint.Check(record.File, kept.Fingerprint, current);
            switch (match)
            {
                case TrackMatch.Same:
                    decisions.Add(new TrackDecision(kept, match, TrackAction.Apply, track));
                    break;
                case TrackMatch.SameTrackNewTitle:
                    var title = track!.FileTitle;
                    if (string.Equals(title, kept.Name, StringComparison.Ordinal))
                    {
                        decisions.Add(new TrackDecision(kept, match, file == FileIdentityMatch.Changed ? TrackAction.Drop : TrackAction.Apply, track));
                    }
                    else if ((rules ??= words()).Classify(title).Class is NameClass.Empty or NameClass.Generic or NameClass.KindOnly)
                    {
                        decisions.Add(new TrackDecision(kept, match, TrackAction.Apply, track, NewFileTitle: title ?? string.Empty));
                    }
                    else
                    {
                        decisions.Add(new TrackDecision(kept, match, TrackAction.Stale, track, StaleReasons.FileNamed, title));
                    }

                    break;
                case TrackMatch.Ambiguous:
                    var alike = current.Tracks
                        .Where(t => t.AudioPosition != kept.AudioPosition
                            && TrackFingerprint.Differences(kept.Fingerprint with { AudioPosition = t.AudioPosition }, TrackFingerprint.Of(current, t)).Count == 0)
                        .Select(t => t.AudioPosition.ToString(CultureInfo.InvariantCulture));
                    decisions.Add(new TrackDecision(kept, match, TrackAction.Stale, track, StaleReasons.Ambiguous, "Alike: track " + string.Join(", ", alike)));
                    break;
                default:
                    var now = current.Fingerprint(kept.AudioPosition);
                    var detail = now is null
                        ? string.Create(CultureInfo.InvariantCulture, $"The file has {current.Tracks.Count} audio tracks")
                        : "Differs in " + string.Join(", ", TrackFingerprint.Differences(kept.Fingerprint, now));
                    decisions.Add(new TrackDecision(kept, TrackMatch.Different, TrackAction.Stale, track, StaleReasons.TrackChanged, detail));
                    break;
            }
        }

        return new OverrideDecision(itemId, record, file, current, decisions);
    }

    /// <summary>
    /// Gets the document with a decision's changes to the item's record: names that go are removed, names that go stale
    /// are marked, a name put back keeps the file's title as it is now, and the record follows a moved file; a changed
    /// file is taken as the record's only with <paramref name="takeChangedFile"/>. A change decided for one naming of a
    /// track is never applied to a later one (<see cref="OverrideTrackRecord.SameNaming"/>).
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="decision">The decision.</param>
    /// <param name="nowUtc">The time, for a stale mark.</param>
    /// <param name="takeChangedFile">Whether a changed file becomes the record's file (its tracks' fingerprints too):
    /// only once every check of it is done, the length included.</param>
    /// <param name="clearOrphan">Whether the item is in the library again.</param>
    /// <returns>The new document, or the same instance when nothing changes.</returns>
    public static OverridesDocument Commit(OverridesDocument document, OverrideDecision decision, DateTime nowUtc, bool takeChangedFile, bool clearOrphan)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(decision);
        if (!document.Items.TryGetValue(decision.ItemId, out var record))
        {
            return document;
        }

        var changed = false;
        var takeFile = decision.File == FileIdentityMatch.Moved || (takeChangedFile && decision.File == FileIdentityMatch.Changed);
        foreach (var made in decision.Tracks)
        {
            var kept = record.Track(made.AudioPosition);
            if (kept is null || !kept.SameNaming(made.Record))
            {
                continue;
            }

            switch (made.Action)
            {
                case TrackAction.Drop:
                    record = record.WithTrack(made.AudioPosition, null);
                    changed = true;
                    break;
                case TrackAction.Stale when kept.State != OverrideState.Stale:
                    record = record.WithTrack(made.AudioPosition, kept with { State = OverrideState.Stale, StaleReason = made.StaleReason, StaleDetail = made.StaleDetail, StaleUtc = nowUtc });
                    changed = true;
                    break;
                case TrackAction.Apply when made.Current is not null && (made.NewFileTitle is not null || (takeFile && decision.File == FileIdentityMatch.Changed)):
                    var fingerprint = TrackFingerprint.Of(decision.Current, made.Current) with { FileTitle = made.NewFileTitle ?? kept.Fingerprint.FileTitle };
                    if (fingerprint != kept.Fingerprint)
                    {
                        record = record.WithTrack(made.AudioPosition, kept with { Fingerprint = fingerprint });
                        changed = true;
                    }

                    break;
            }
        }

        if (takeFile && decision.Current.File is { Size: not null, LastWriteUtc: not null } seen)
        {
            var file = Carried(seen, record.File, decision.File);
            if (file != record.File)
            {
                record = record with { File = file };
                changed = true;
            }
        }

        if (clearOrphan && record.OrphanedUtc is not null)
        {
            record = record with { OrphanedUtc = null };
            changed = true;
        }

        return changed ? document.WithItem(decision.ItemId, record) : document;
    }

    /// <summary>
    /// Gets the document with an item's record moved to the item its file now belongs to (a moved file is a new item),
    /// with the new file and no orphan mark. Nothing changes when the record no longer keeps the names decided on
    /// (<see cref="SameNames"/>), or the new item has a record of its own.
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="fromItemId">The item the record was for.</param>
    /// <param name="decision">The decision for the new item, made with the old record (<see cref="OverrideDecision.AllApplied"/>).</param>
    /// <returns>The new document, or the same instance.</returns>
    public static OverridesDocument Reattach(OverridesDocument document, Guid fromItemId, OverrideDecision decision)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(decision);
        if (!document.Items.TryGetValue(fromItemId, out var record)
            || !SameNames(record, decision.Record)
            || document.Items.ContainsKey(decision.ItemId)
            || decision.Current.File is not { Size: not null, LastWriteUtc: not null } file)
        {
            return document;
        }

        return document.WithItem(fromItemId, null).WithItem(decision.ItemId, record with { File = Carried(file, record.File, FileIdentityMatch.Moved), OrphanedUtc = null });
    }

    /// <summary>
    /// Gets the document with an item's recorded file taken to be another identity of the same content: a file whose
    /// last-write time alone changed, with the size and the content sample (<see cref="FileSample"/>) recorded. Nothing
    /// changes when the record's file is no longer the one checked.
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="checkedFile">The recorded file the check was made against.</param>
    /// <param name="file">The file now, with the recorded sample.</param>
    /// <returns>The new document, or the same instance.</returns>
    public static OverridesDocument Retime(OverridesDocument document, Guid itemId, FileIdentity checkedFile, FileIdentity file)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(checkedFile);
        ArgumentNullException.ThrowIfNull(file);
        return document.Items.TryGetValue(itemId, out var record) && record.File == checkedFile && file != checkedFile
            ? document.WithItem(itemId, record with { File = file })
            : document;
    }

    // A moved file is the recorded content at another path: it keeps the recorded sample.
    private static FileIdentity Carried(FileIdentity file, FileIdentity recorded, FileIdentityMatch match)
        => match == FileIdentityMatch.Moved && file.Sample is null && recorded.Sample is not null ? file with { Sample = recorded.Sample } : file;

    /// <summary>
    /// Gets whether two records keep the same namings (<see cref="OverrideTrackRecord.SameNaming"/>) for the same file;
    /// an orphan mark or a stale mark doesn't count.
    /// </summary>
    /// <param name="a">One record.</param>
    /// <param name="b">The other.</param>
    /// <returns>Whether they are the same names.</returns>
    public static bool SameNames(OverrideItemRecord a, OverrideItemRecord b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return a.File == b.File
            && a.Tracks.Count == b.Tracks.Count
            && a.Tracks.All(t => t.SameNaming(b.Track(t.AudioPosition)));
    }

    /// <summary>
    /// Gets the document with an item's record marked as left the library, unless it is already.
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="nowUtc">The time.</param>
    /// <returns>The new document, or the same instance.</returns>
    public static OverridesDocument Orphan(OverridesDocument document, Guid itemId, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Items.TryGetValue(itemId, out var record) && record.OrphanedUtc is null
            ? document.WithItem(itemId, record with { OrphanedUtc = nowUtc })
            : document;
    }

    /// <summary>
    /// Gets the document with an item's orphan mark taken off (it is in the library again), when it has one.
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>The new document, or the same instance.</returns>
    public static OverridesDocument Unorphan(OverridesDocument document, Guid itemId)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Items.TryGetValue(itemId, out var record) && record.OrphanedUtc is not null
            ? document.WithItem(itemId, record with { OrphanedUtc = null })
            : document;
    }

    /// <summary>
    /// Gets the document without the records that left the library more than <see cref="OrphanDays"/> days ago.
    /// </summary>
    /// <param name="document">The document now.</param>
    /// <param name="nowUtc">The time.</param>
    /// <param name="pruned">The items removed.</param>
    /// <returns>The new document, or the same instance.</returns>
    public static OverridesDocument Prune(OverridesDocument document, DateTime nowUtc, out IReadOnlyList<Guid> pruned)
    {
        ArgumentNullException.ThrowIfNull(document);
        var cutoff = nowUtc.AddDays(-OrphanDays);
        var gone = document.Items.Where(p => p.Value.OrphanedUtc is { } at && at < cutoff).Select(p => p.Key).ToList();
        pruned = gone;
        if (gone.Count == 0)
        {
            return document;
        }

        var items = new Dictionary<Guid, OverrideItemRecord>(document.Items);
        foreach (var id in gone)
        {
            items.Remove(id);
        }

        return document with { Items = items };
    }

    /// <summary>
    /// Writes titles into a list of an item's streams: the n-th of the file's own audio streams (by stream index, external
    /// ones left out, as <see cref="TrackReader"/> numbers them) gets the title for position n.
    /// </summary>
    /// <param name="streams">The streams; their titles are changed in place.</param>
    /// <param name="titles">The titles by audio position.</param>
    /// <returns>How many titles changed.</returns>
    public static int ApplyTitles(IEnumerable<MediaStream?> streams, IReadOnlyDictionary<int, string?> titles)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(titles);
        var own = TrackReader.OwnAudio(streams);
        var changed = 0;
        foreach (var (position, title) in titles)
        {
            if (position >= 1 && position <= own.Count && !string.Equals(own[position - 1].Title, title, StringComparison.Ordinal))
            {
                own[position - 1].Title = title;
                changed++;
            }
        }

        return changed;
    }

    /// <summary>
    /// Gets whether a list of streams shows every applied name of a record.
    /// </summary>
    /// <param name="streams">The streams.</param>
    /// <param name="record">The record.</param>
    /// <returns>Whether each applied name is the title at its position.</returns>
    public static bool ShowsNames(IEnumerable<MediaStream?> streams, OverrideItemRecord record)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(record);
        var own = TrackReader.OwnAudio(streams);
        return record.Tracks.Where(t => t.State == OverrideState.Applied)
            .All(t => t.AudioPosition >= 1 && t.AudioPosition <= own.Count && string.Equals(own[t.AudioPosition - 1].Title, t.Name, StringComparison.Ordinal));
    }
}
