using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Api.Models;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.History;
using Jellyfin.Plugin.TrackNames.Jobs;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// The names kept in Jellyfin for the API (<see cref="ITrackNamesTrackNames"/>), and the Diagnostics entry: checks what
/// comes in (<see cref="TrackNameRules"/>) and hands it to <see cref="OverrideApplier"/>.
/// </summary>
internal sealed class TrackNamesService : ITrackNamesTrackNames
{
    /// <summary>The target that keeps a name in Jellyfin only.</summary>
    public const string TargetJellyfin = "jellyfin";

    /// <summary>The target that writes a name into the file.</summary>
    public const string TargetFile = "file";

    private readonly OverrideApplier _applier;
    private readonly Func<ILibraryManager?> _library;
    private readonly FileWriteCheck? _files;
    private readonly FileJobsService? _fileJobs;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNamesService"/> class.
    /// </summary>
    /// <param name="applier">The applier.</param>
    /// <param name="library">Gets Jellyfin's library.</param>
    /// <param name="files">What writing into the file could do, for the tracks' answer; none in some tests.</param>
    /// <param name="fileJobs">The writes into files (the <c>file</c> target); none in some tests.</param>
    public TrackNamesService(OverrideApplier applier, Func<ILibraryManager?> library, FileWriteCheck? files = null, FileJobsService? fileJobs = null)
    {
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(library);
        _applier = applier;
        _library = library;
        _files = files;
        _fileJobs = fileJobs;
    }

    /// <summary>
    /// Gets the writes into files, when they are on.
    /// </summary>
    internal FileJobsService? FileJobs => _fileJobs;

    /// <inheritdoc />
    public Task<TrackNamesItemTracksDto> GetTracksAsync(Guid itemId, CancellationToken cancellationToken)
        => DescribeAsync(Video(itemId), cancellationToken);

    /// <inheritdoc />
    public async Task<TrackNamesItemTracksDto> SaveAsync(Guid itemId, TrackNamesTrackNamesDto? names, Guid? changedBy, CancellationToken cancellationToken)
    {
        var entries = names?.Tracks;
        if (entries is null || entries.Count == 0)
        {
            throw PluginException.Invalid("Give at least one track's name in Tracks.");
        }

        var changes = new List<TrackNameChange>();
        var positions = new HashSet<int>();
        string? requestTarget = null;
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                throw PluginException.Invalid("Tracks can't hold an empty entry.");
            }

            var at = string.Create(CultureInfo.InvariantCulture, $"Track {entry.AudioPosition}: ");
            if (entry.AudioPosition < 1)
            {
                throw PluginException.Invalid("AudioPosition starts at 1.");
            }

            if (!positions.Add(entry.AudioPosition))
            {
                throw PluginException.Invalid(at + "it is given twice.");
            }

            var target = entry.Target?.Trim();
            if (!string.IsNullOrEmpty(target) && !string.Equals(target, TargetJellyfin, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target, TargetFile, StringComparison.OrdinalIgnoreCase))
            {
                throw PluginException.Invalid(at + "the target must be \"jellyfin\" or \"file\".");
            }

            target = string.Equals(target, TargetFile, StringComparison.OrdinalIgnoreCase) ? TargetFile : TargetJellyfin;
            if (requestTarget is not null && !string.Equals(requestTarget, target, StringComparison.Ordinal))
            {
                throw PluginException.Invalid(at + "one request's tracks all go to the same target; send the others in another request.");
            }

            requestTarget = target;
            if (target == TargetFile && _fileJobs is null)
            {
                throw PluginException.Invalid(at + "writing a name into the file isn't available. Use the target \"jellyfin\".");
            }

            if (TrackNameRules.CheckName(entry.Name, out var name) is { } nameProblem)
            {
                throw PluginException.Invalid(at + nameProblem);
            }

            if (TrackNameRules.CheckKind(entry.Kind, out var kind) is { } kindProblem)
            {
                throw PluginException.Invalid(at + kindProblem);
            }

            if (name is null && kind is not null)
            {
                throw PluginException.Invalid(at + "a kind needs a name.");
            }

            if (name is not null)
            {
                changes.Add(new TrackNameChange(entry.AudioPosition, name, kind));
            }
        }

        var video = Video(itemId);
        if (changes.Count > 0 && IsShortcut(video))
        {
            throw PluginException.Invalid("Track Names can't keep track names for a .strm file or another shortcut: Jellyfin doesn't read its tracks from a file of its own.");
        }

        if (requestTarget == TargetFile && changes.Count > 0)
        {
            return await WriteIntoFileAsync(video, changes, changedBy, cancellationToken).ConfigureAwait(false);
        }

        _fileJobs?.ThrowIfBusy(video.Id);
        if (changes.Count > 0)
        {
            await _applier.RenameAsync(video, changes, changedBy, cancellationToken).ConfigureAwait(false);
        }

        return await DescribeAsync(video, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ResetAsync(Guid itemId, int audioPosition, Guid? changedBy, CancellationToken cancellationToken)
    {
        _fileJobs?.ThrowIfBusy(itemId);
        var video = _library()?.GetItemById(itemId) as Video;
        if (!await _applier.ResetAsync(itemId, video, audioPosition, changedBy, cancellationToken).ConfigureAwait(false))
        {
            throw PluginException.NotFound("That track has no name kept in Jellyfin.");
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TrackNamesItemEligibilityDto> GetEligibility(IReadOnlyList<Guid> itemIds)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var library = _library();
        return itemIds.Select(id => Eligibility(id, library?.GetItemById(id))).ToList();
    }

    /// <summary>
    /// Undoes a change of a track's name in Jellyfin (History's Undo): the same way it was made, through the applier.
    /// </summary>
    /// <param name="entry">The change.</param>
    /// <param name="changedBy">The administrator; null for an API key.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>The undo's entry, not recorded yet.</returns>
    /// <exception cref="PluginException">409 when the track changed since; 503 when it can't be saved.</exception>
    internal Task<HistoryEntry> UndoAsync(HistoryEntry entry, Guid? changedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _applier.UndoAsync(_library()?.GetItemById(entry.ItemId) as Video, entry, changedBy, cancellationToken);
    }

    /// <summary>
    /// Gets the Diagnostics entry: the store's status, the decorator's, the counts and the last check.
    /// </summary>
    /// <returns>The entry.</returns>
    public IDictionary<string, object?> Describe()
    {
        var store = _applier.Store;
        var entry = new Dictionary<string, object?>
        {
            ["Decorator"] = _applier.Decorator.Describe()
        };
        try
        {
            entry["Store"] = store.Documents.Status.ToString();
            if (store.Documents.IsReadOnly)
            {
                entry["StoreMessage"] = store.Documents.StatusMessage;
            }
        }
        catch (Exception ex)
        {
            entry["Store"] = "Unavailable";
            entry["StoreMessage"] = ex.Message;
        }

        if (store.Counts() is { } counts)
        {
            entry["Items"] = counts.Items;
            entry["Applied"] = counts.Applied;
            entry["Stale"] = counts.Stale;
            entry["Orphaned"] = counts.Orphaned;
        }

        entry["PendingChecks"] = _applier.PendingChecks.Count;
        entry["PendingMoves"] = _applier.PendingMoves.Count;
        entry["LastCheck"] = _applier.LastPass;
        return entry;
    }

    // The file target: every guard checked first (409); a name that is the file's own already only takes a kept name
    // away (as in Jellyfin); the others go into the file by a job, whose state the answer carries.
    private async Task<TrackNamesItemTracksDto> WriteIntoFileAsync(Video video, IReadOnlyList<TrackNameChange> changes, Guid? changedBy, CancellationToken cancellationToken)
    {
        await _fileJobs!.CheckStartAsync(video, cancellationToken).ConfigureAwait(false);
        var tracks = _applier.ReadTracks(video).Tracks;
        var max = changes.Max(c => c.AudioPosition);
        if (max > tracks.Count)
        {
            throw PluginException.Invalid(string.Create(CultureInfo.InvariantCulture, $"Track {max}: the file has {tracks.Count} audio tracks."));
        }

        var inFile = changes.Where(c => FileJobRunner.SameName(tracks[c.AudioPosition - 1].FileTitle, c.Name)).ToList();
        var toWrite = changes.Except(inFile).ToList();
        if (inFile.Count > 0)
        {
            await _applier.RenameAsync(video, inFile, changedBy, cancellationToken).ConfigureAwait(false);
        }

        var job = toWrite.Count > 0 ? _fileJobs.StartWrite(video, toWrite, changedBy) : null;
        var answer = await DescribeAsync(video, cancellationToken).ConfigureAwait(false);
        if (job is not null)
        {
            answer.FileJob = _fileJobs.Get(job.Id);
        }

        return answer;
    }

    private Video Video(Guid itemId)
        => _library()?.GetItemById(itemId) as Video ?? throw PluginException.NotFound("There is no video with that id.");

    // A .strm or other shortcut: Jellyfin keeps its stored rows rather than reading a file (the candidate scan skips
    // them too).
    private static bool IsShortcut(Video video)
        => video.IsShortcut || string.Equals(System.IO.Path.GetExtension(video.Path), ".strm", StringComparison.OrdinalIgnoreCase);

    private TrackNamesItemEligibilityDto Eligibility(Guid id, BaseItem? item)
    {
        static TrackNamesItemEligibilityDto No(Guid id, string code, string reason) => new() { ItemId = id, Code = code, Reason = reason };
        if (item is null)
        {
            return No(id, EligibilityCodes.NotFound, "There is no such item.");
        }

        if (item is not Video video)
        {
            return No(id, EligibilityCodes.NotVideo, "Only a video's audio tracks can be renamed.");
        }

        if (video.IsVirtualItem || string.IsNullOrEmpty(video.Path))
        {
            return No(id, EligibilityCodes.NoFile, "This item has no file.");
        }

        if (IsShortcut(video))
        {
            return No(id, EligibilityCodes.Shortcut, "A .strm file or another shortcut has no audio tracks of its own to rename.");
        }

        var count = _applier.ReadTracks(video).Tracks.Count;
        return count == 0
            ? No(id, EligibilityCodes.NoAudio, "The file has no audio track.")
            : new TrackNamesItemEligibilityDto { ItemId = id, Eligible = true, AudioTracks = count };
    }

    private async Task<TrackNamesItemTracksDto> DescribeAsync(Video video, CancellationToken cancellationToken)
    {
        var tracks = _applier.ReadTracks(video);
        var record = _applier.Store.Find(video.Id);
        var list = tracks.Tracks.Select(t =>
        {
            var kept = record?.Track(t.AudioPosition);
            return new TrackNamesItemTrackDto
            {
                AudioPosition = t.AudioPosition,
                InFile = true,
                StreamIndex = t.StreamIndex,
                Codec = t.Codec,
                Profile = t.Profile,
                Channels = t.Channels,
                ChannelLayout = t.ChannelLayout,
                Language = t.Language,
                BitRate = t.BitRate,
                IsDefault = t.IsDefault,
                Title = t.StoredTitle,
                FileTitle = t.FileTitle,
                Name = kept?.Name,
                Kind = kept?.Kind,
                State = kept?.State.ToString(),
                StaleReason = kept?.StaleReason,
                StaleDetail = kept?.StaleDetail,
                Source = kept?.Source,
                ChangedBy = kept?.ChangedBy,
                ChangedUtc = kept?.ChangedUtc
            };
        }).ToList();
        foreach (var kept in record?.Tracks.Where(k => k.AudioPosition > tracks.Tracks.Count) ?? [])
        {
            list.Add(new TrackNamesItemTrackDto
            {
                AudioPosition = kept.AudioPosition,
                InFile = false,
                Codec = kept.Fingerprint.Codec,
                Channels = kept.Fingerprint.Channels,
                Language = kept.Fingerprint.Language,
                FileTitle = kept.FileTitle,
                Name = kept.Name,
                Kind = kept.Kind,
                State = kept.State.ToString(),
                StaleReason = kept.StaleReason,
                StaleDetail = kept.StaleDetail,
                Source = kept.Source,
                ChangedBy = kept.ChangedBy,
                ChangedUtc = kept.ChangedUtc
            });
        }

        var fileWrite = _files is null ? null : await _files.CheckSafelyAsync(video, cancellationToken).ConfigureAwait(false);
        if (fileWrite is not null && _fileJobs?.BackupKeptRefusal(video) is { } backupKept)
        {
            // An earlier write into the file keeps its backup: no other write until it is settled.
            fileWrite.Available = false;
            fileWrite.Refusals = [backupKept, .. fileWrite.Refusals];
        }

        return new TrackNamesItemTracksDto
        {
            Id = video.Id,
            Name = video.Name,
            Path = video.Path,
            Container = video.Container,
            FileWrite = fileWrite,
            FileJob = _fileJobs?.Active(video.Id),
            Tracks = list
        };
    }
}
