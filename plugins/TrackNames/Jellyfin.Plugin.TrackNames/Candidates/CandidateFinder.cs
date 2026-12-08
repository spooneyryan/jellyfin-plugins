using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.TrackNames.Configuration;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The candidate scan: reads every library video's stored audio tracks, keeps the files with a track after the first that
/// looks unnamed (<see cref="CandidateScorer.MayHaveCandidates"/>), probes only those files for their commentary and
/// visually-impaired flags, scores them with the flags (<see cref="CandidateScorer"/>), and saves the candidates and the
/// probes in <c>candidates.json</c>.
/// </summary>
/// <remarks>
/// <para>It reads Jellyfin's database only (one stream query per file), plus one ffprobe per such file whose earlier
/// probe can't be reused: a file whose path, size and last-write time are those of its last good probe isn't probed
/// again, listed or not. Dismissed items are skipped before anything is read about them. One scan runs at a time.</para>
/// <para>A scan that is cancelled or fails saves only how it went: the earlier candidates stay.</para>
/// </remarks>
internal sealed class CandidateFinder : IDisposable
{
    private readonly ICandidateLibrary _library;
    private readonly TrackReader _reader;
    private readonly IDispositionProbe _probe;
    private readonly CandidateStore _store;
    private readonly IPluginConfigurationProvider _configuration;
    private readonly ILogger<CandidateFinder> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="CandidateFinder"/> class.
    /// </summary>
    /// <param name="library">The library's videos.</param>
    /// <param name="reader">The track reader.</param>
    /// <param name="probe">The flag probe.</param>
    /// <param name="store">The candidates' store.</param>
    /// <param name="configuration">The settings: the generic words.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="time">The clock.</param>
    public CandidateFinder(
        ICandidateLibrary library,
        TrackReader reader,
        IDispositionProbe probe,
        CandidateStore store,
        IPluginConfigurationProvider configuration,
        ILogger<CandidateFinder> logger,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _library = library;
        _reader = reader;
        _probe = probe;
        _store = store;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets a value indicating whether a scan is running.
    /// </summary>
    public bool IsRunning => _running.CurrentCount == 0;

    /// <summary>
    /// Gets a candidate record's item facts from its video.
    /// </summary>
    /// <param name="video">The video.</param>
    /// <returns>A record without tracks.</returns>
    public static CandidateRecord Describe(Video video)
    {
        ArgumentNullException.ThrowIfNull(video);
        var episode = video as Episode;
        Guid? primary = video.PrimaryVersionId is { } p && p != Guid.Empty ? p
            : video.OwnerId != Guid.Empty ? video.OwnerId
            : null;
        return new CandidateRecord
        {
            ItemId = video.Id,
            PrimaryItemId = primary,
            Type = video.GetBaseItemKind().ToString(),
            Name = video.Name,
            Year = video.ProductionYear,
            SeriesName = episode?.SeriesName,
            SeasonNumber = episode?.ParentIndexNumber,
            EpisodeNumber = episode?.IndexNumber,
            File = FileIdentity.FromItem(video),
            Container = video.Container,
            DurationMs = video.RunTimeTicks is > 0 ? video.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond : null,
            AddedUtc = video.DateCreated == DateTime.MinValue ? null : DateTime.SpecifyKind(video.DateCreated, DateTimeKind.Utc)
        };
    }

    /// <summary>
    /// Runs a scan.
    /// </summary>
    /// <param name="progress">Told the progress, from 0 to 100.</param>
    /// <param name="cancellationToken">Stops the scan between files and probes.</param>
    /// <returns>How it went.</returns>
    /// <exception cref="PluginException">409 when a scan is already running; 503 when the store can't be written.</exception>
    public async Task<CandidateScanRecord> RunAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (!await _running.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw PluginException.Conflict("A scan for unnamed commentary tracks is already running.");
        }

        try
        {
            return await ScanAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _running.Dispose();

    private static ProbeRecord ToRecord(Guid itemId, ProbeResult result, FileIdentity? file, DateTime now) => new()
    {
        ItemId = itemId,
        Outcome = result.Outcome,
        Commentary = [.. result.Flags?.Commentary ?? []],
        VisualImpaired = [.. result.Flags?.VisualImpaired ?? []],
        File = file,
        ProbedUtc = now,
        Detail = result.Detail
    };

    private static ProbeRecord? Reusable(ProbeRecord? earlier, FileIdentity? file)
        => earlier is { Outcome: ProbeOutcomes.Ok, File: { } probed } && file is not null && FileIdentity.Compare(probed, file) == FileIdentityMatch.Same ? earlier : null;

    private static CandidateRecord? Build(Pending pending, FileFlags? flags, ProbeRecord? probe, TrackNameWords words, DateTime now)
    {
        var scored = CandidateScorer.Score(pending.Tracks, words, flags);
        if (scored.Count == 0)
        {
            return null;
        }

        return pending.Record with
        {
            FoundUtc = now,
            AudioTracks = pending.Tracks.Tracks.Count,
            Score = scored.Count == 0 ? 0 : scored.Max(s => s.Score),
            Probe = probe,
            Tracks = scored.Select(s => new CandidateTrackRecord
            {
                AudioPosition = s.Track.AudioPosition,
                StreamIndex = s.Track.StreamIndex,
                Title = s.Track.StoredTitle,
                Codec = s.Track.Codec,
                Channels = s.Track.Channels,
                Language = s.Track.Language,
                BitRate = s.Track.BitRate,
                Score = s.Score,
                Kind = s.Kind,
                Reasons = s.Reasons
            }).ToList()
        };
    }

    private async Task<CandidateScanRecord> ScanAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var started = _time.GetUtcNow().UtcDateTime;
        var total = Stopwatch.StartNew();
        _store.ThrowIfReadOnly();
        var previous = _store.Current;
        var words = new TrackNameWords(_configuration.GetConfiguration().GenericNameWords);
        var dismissed = _store.Dismissals.Ids();
        var earlierProbes = previous.Probes.GroupBy(p => p.ItemId).ToDictionary(g => g.Key, g => g.First());
        var counts = new Counts();
        try
        {
            // 1. The library: ids, then items in chunks; each file's stored audio tracks; only the files that may have
            // candidates kept.
            var read = Stopwatch.StartNew();
            var ids = _library.VideoIds(cancellationToken);
            var pending = new List<Pending>();
            var chunks = (ids.Count + CandidateLibrary.ChunkSize - 1) / CandidateLibrary.ChunkSize;
            for (var chunk = 0; chunk < chunks; chunk++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slice = ids.Skip(chunk * CandidateLibrary.ChunkSize).Take(CandidateLibrary.ChunkSize).ToList();
                foreach (var video in _library.Videos(slice))
                {
                    if (dismissed.Contains(video.Id))
                    {
                        counts.Dismissed++;
                        continue;
                    }

                    ItemTracks tracks;
                    try
                    {
                        tracks = _reader.Read(video);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        counts.ReadErrors++;
                        _logger.LogDebug(ex, "Track Names couldn't read the streams of item {ItemId}", video.Id);
                        continue;
                    }

                    counts.Files++;
                    counts.Tracks += tracks.Tracks.Count;
                    if (CandidateScorer.MayHaveCandidates(tracks, words))
                    {
                        pending.Add(new Pending(Describe(video), tracks));
                    }
                }

                progress?.Report(70.0 * (chunk + 1) / chunks);
            }

            read.Stop();

            // 2. The flags of those files only: an unchanged file's earlier probe is used again. Then the scores.
            var probeTime = Stopwatch.StartNew();
            var now = _time.GetUtcNow().UtcDateTime;
            var results = new CandidateRecord?[pending.Count];
            var probes = new ProbeRecord[pending.Count];
            var done = 0;
            await Parallel.ForEachAsync(
                Enumerable.Range(0, pending.Count),
                new ParallelOptions { MaxDegreeOfParallelism = DispositionProbe.MaxConcurrent, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    var item = pending[index];
                    var file = item.Record.File;
                    var probe = Reusable(earlierProbes.GetValueOrDefault(item.Record.ItemId), file);
                    if (probe is not null)
                    {
                        Interlocked.Increment(ref counts.ProbesReused);
                    }
                    else
                    {
                        var result = await _probe.ProbeAsync(file?.Path, item.Tracks.Tracks.Count, token).ConfigureAwait(false);
                        probe = ToRecord(item.Record.ItemId, result, file, _time.GetUtcNow().UtcDateTime);
                        Interlocked.Increment(ref counts.Probed);
                        if (result.Outcome != ProbeOutcomes.Ok)
                        {
                            Interlocked.Increment(ref counts.ProbesWithoutFlags);
                        }
                    }

                    var flags = probe.Outcome == ProbeOutcomes.Ok ? new FileFlags(probe.Commentary, probe.VisualImpaired) : null;
                    probes[index] = probe;
                    results[index] = Build(item, flags, probe, words, now);
                    progress?.Report(70 + (29.0 * Interlocked.Increment(ref done) / pending.Count));
                }).ConfigureAwait(false);
            probeTime.Stop();

            // 3. Saved: dismissals made meanwhile are kept and win.
            var candidates = results.OfType<CandidateRecord>().ToList();
            var scan = new CandidateScanRecord
            {
                StartedUtc = started,
                FinishedUtc = _time.GetUtcNow().UtcDateTime,
                Outcome = CandidateScanRecord.Completed,
                Files = counts.Files,
                Tracks = counts.Tracks,
                Candidates = candidates.Count,
                CandidateTracks = candidates.Sum(r => r.Tracks.Count),
                Dismissed = counts.Dismissed,
                Probed = counts.Probed,
                ProbesReused = counts.ProbesReused,
                ProbesWithoutFlags = counts.ProbesWithoutFlags,
                ReadErrors = counts.ReadErrors,
                ReadMs = read.ElapsedMilliseconds,
                ProbeMs = probeTime.ElapsedMilliseconds,
                TotalMs = total.ElapsedMilliseconds
            };
            await _store.SaveScanAsync(candidates, probes, scan, cancellationToken).ConfigureAwait(false);
            progress?.Report(100);
            _logger.LogInformation(
                "Track Names' scan for unnamed commentary tracks read {Files} files ({Tracks} audio tracks) in {ReadMs} ms and found {Candidates} with {CandidateTracks} candidate tracks; {Probed} probed, {Reused} probes reused, {Without} without flags; {TotalMs} ms in all",
                scan.Files,
                scan.Tracks,
                scan.ReadMs,
                scan.Candidates,
                scan.CandidateTracks,
                scan.Probed,
                scan.ProbesReused,
                scan.ProbesWithoutFlags,
                scan.TotalMs);
            return scan;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await SaveUnfinishedAsync(started, total, counts, CandidateScanRecord.Cancelled, null).ConfigureAwait(false);
            _logger.LogInformation("Track Names' scan for unnamed commentary tracks was cancelled; the earlier candidates stay");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PluginException)
        {
            await SaveUnfinishedAsync(started, total, counts, CandidateScanRecord.Failed, ex.Message).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SaveUnfinishedAsync(DateTime started, Stopwatch total, Counts counts, string outcome, string? error)
    {
        try
        {
            await _store.SaveUnfinishedScanAsync(
                new CandidateScanRecord
                {
                    StartedUtc = started,
                    FinishedUtc = _time.GetUtcNow().UtcDateTime,
                    Outcome = outcome,
                    Files = counts.Files,
                    Tracks = counts.Tracks,
                    Dismissed = counts.Dismissed,
                    Probed = counts.Probed,
                    ProbesReused = counts.ProbesReused,
                    ProbesWithoutFlags = counts.ProbesWithoutFlags,
                    ReadErrors = counts.ReadErrors,
                    TotalMs = total.ElapsedMilliseconds,
                    Error = error
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PluginException or System.IO.IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Track Names couldn't record how its scan ended");
        }
    }

    private sealed record Pending(CandidateRecord Record, ItemTracks Tracks);

    private sealed class Counts
    {
#pragma warning disable SA1401, CA1051 // Fields, so the probes can count with Interlocked.
        public int Files;
        public int Tracks;
        public int Dismissed;
        public int ReadErrors;
        public int Probed;
        public int ProbesReused;
        public int ProbesWithoutFlags;
#pragma warning restore SA1401, CA1051
    }
}
