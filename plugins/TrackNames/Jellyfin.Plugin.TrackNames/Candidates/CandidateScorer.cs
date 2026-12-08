using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// The local check: which of a file's audio tracks look like an unnamed commentary, audio description or isolated score.
/// It reads only what Jellyfin stores, plus the flags a probe of the file found (<see cref="FileFlags"/>), when given.
/// </summary>
/// <remarks>
/// <para>A track can be a candidate when it isn't the file's first audio track and its current name (what Jellyfin
/// shows) is empty, generic, or only says its kind (<see cref="TrackNameWords"/>).</para>
/// <para>Its score adds up what raises the suspicion (<see cref="CandidateReasons"/>): stereo or mono behind a first track
/// of more channels, at most half its bit rate, its language, a name that says the kind, and the file's commentary or
/// visually-impaired flag. The kind is recorded only when the evidence names one kind: the name's words or a flag;
/// otherwise it is unknown (null). Nothing is guessed from channels or bit rate.</para>
/// <para>It is listed only when the evidence supports it:</para>
/// <list type="bullet">
/// <item>its score is above 0;</item>
/// <item>a track of another known language than the first track's is a dub, unless its name says its kind or a flag
/// does;</item>
/// <item>a track of more than 2 channels with an empty or generic name is another format of the film's sound (a 5.1
/// core behind a 7.1 track, say), unless a flag says what it is.</item>
/// </list>
/// </remarks>
internal static class CandidateScorer
{
    /// <summary>
    /// Gets whether a file is worth probing for its flags: it has a track after the first whose name looks unnamed, so a
    /// flag could make it a candidate.
    /// </summary>
    /// <param name="item">The file's tracks.</param>
    /// <param name="words">The generic words.</param>
    /// <returns>Whether to probe it.</returns>
    public static bool MayHaveCandidates(ItemTracks item, TrackNameWords words)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(words);
        return item.Tracks.Count >= 2 && item.Tracks.Skip(1).Any(t => words.Classify(t.StoredTitle).LooksUnnamed);
    }

    /// <summary>
    /// Scores a file's tracks.
    /// </summary>
    /// <param name="item">The file's tracks.</param>
    /// <param name="words">The generic words.</param>
    /// <param name="flags">The flags a probe of the file found; null when it wasn't probed.</param>
    /// <returns>The candidate tracks, by position; empty when there are none.</returns>
    public static IReadOnlyList<ScoredTrack> Score(ItemTracks item, TrackNameWords words, FileFlags? flags = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(words);
        if (item.Tracks.Count < 2)
        {
            return [];
        }

        var first = item.Tracks[0];
        var firstLanguage = TrackFingerprint.NormalizeLanguage(first.Language);
        var result = new List<ScoredTrack>();
        foreach (var track in item.Tracks.Skip(1))
        {
            var verdict = words.Classify(track.StoredTitle);
            if (!verdict.LooksUnnamed)
            {
                continue;
            }

            var reasons = new List<CandidateReason>();
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            var score = 0;
            switch (verdict.Class)
            {
                case NameClass.Empty:
                    reasons.Add(new(CandidateReasons.EmptyName, CandidateReasons.EmptyNameText()));
                    break;
                case NameClass.Generic:
                    reasons.Add(new(CandidateReasons.GenericName, CandidateReasons.GenericNameText(track.StoredTitle)));
                    break;
                default:
                    reasons.Add(new(CandidateReasons.KindOnlyName, CandidateReasons.KindOnlyNameText(track.StoredTitle)));
                    score += CandidateReasons.KindOnlyNameWeight;
                    kinds.Add(verdict.Kind!);
                    break;
            }

            if (track.Channels is { } channels and > 0 and <= 2 && first.Channels is { } firstChannels && channels < firstChannels)
            {
                reasons.Add(new(CandidateReasons.FewerChannels, CandidateReasons.FewerChannelsText(channels, firstChannels)));
                score++;
            }

            if (track.BitRate is { } bitRate and > 0 && first.BitRate is { } firstBitRate and > 0 && bitRate <= firstBitRate * CandidateReasons.LowBitRateShare)
            {
                reasons.Add(new(CandidateReasons.LowerBitRate, CandidateReasons.LowerBitRateText(bitRate, firstBitRate)));
                score++;
            }

            var language = TrackFingerprint.NormalizeLanguage(track.Language);
            if (language is not null && string.Equals(language, firstLanguage, StringComparison.Ordinal))
            {
                reasons.Add(new(CandidateReasons.SameLanguage, CandidateReasons.SameLanguageText(language)));
                score++;
            }

            if (flags?.Commentary.Contains(track.AudioPosition) == true)
            {
                reasons.Add(new(CandidateReasons.CommentFlag, CandidateReasons.CommentFlagText()));
                score += CandidateReasons.FlagWeight;
                kinds.Add(TrackKinds.Commentary);
            }

            if (flags?.VisualImpaired.Contains(track.AudioPosition) == true)
            {
                reasons.Add(new(CandidateReasons.VisualImpairedFlag, CandidateReasons.VisualImpairedFlagText()));
                score += CandidateReasons.FlagWeight;
                kinds.Add(TrackKinds.AudioDescription);
            }

            var flagged = reasons.Any(r => r.Code is CandidateReasons.CommentFlag or CandidateReasons.VisualImpairedFlag);
            var kindWord = verdict.Class == NameClass.KindOnly;
            var otherLanguage = language is not null && firstLanguage is not null && !string.Equals(language, firstLanguage, StringComparison.Ordinal);
            var moreThanStereo = track.Channels is > 2;
            if (score <= 0 || (otherLanguage && !kindWord && !flagged) || (moreThanStereo && !kindWord && !flagged))
            {
                continue;
            }

            result.Add(new ScoredTrack(track, score, kinds.Count == 1 ? kinds.Single() : null, reasons));
        }

        return result;
    }
}
