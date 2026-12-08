using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// Whether playback sessions use an item now, from Jellyfin's session manager: a file must not be written while it
/// plays or is transcoded (spike TR-S3: mkvpropedit writes while ffmpeg reads the file). Jellyfin 12.4 gives a session
/// its transcoding info as soon as ffmpeg starts, but its playing item only once the client reports playback, so a
/// transcode without a playing item can't be told to be of another file: it counts as possible use while the session
/// was active in the last <see cref="RecentActivity"/>. Jellyfin keeps a session's transcoding info after the transcode
/// ends, so an older one would block every write; on Windows the open file (<see cref="FileUse.OpenAlone"/>) is the
/// check that counts, and the writers look again right before writing.
/// </summary>
internal static class PlaybackUse
{
    /// <summary>How recently a session transcoding without a playing item must have been active to count.</summary>
    public static readonly TimeSpan RecentActivity = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Counts the sessions playing an item (one version), those of them that transcode it, and the sessions that
    /// transcode something they haven't said (a transcode without a playing item, active in the last
    /// <see cref="RecentActivity"/>). A session's media source names the version it plays (an alternate version plays
    /// under its primary item); without one, its playing item.
    /// </summary>
    /// <param name="sessions">The sessions.</param>
    /// <param name="itemId">The item.</param>
    /// <param name="nowUtc">The time now.</param>
    /// <returns>How many play it, how many of those transcode it, and how many transcode an unknown file.</returns>
    public static (int Playing, int Transcoding, int Unknown) Of(IEnumerable<SessionInfo>? sessions, Guid itemId, DateTime nowUtc)
    {
        int playing = 0, transcoding = 0, unknown = 0;
        foreach (var session in sessions ?? [])
        {
            if (session is null)
            {
                continue;
            }

            if (session.NowPlayingItem is null && session.FullNowPlayingItem is null)
            {
                if (session.TranscodingInfo is not null && nowUtc - session.LastActivityDate <= RecentActivity)
                {
                    unknown++;
                }

                continue;
            }

            var plays = Guid.TryParse(session.PlayState?.MediaSourceId, out var source)
                ? source == itemId
                : session.NowPlayingItem?.Id == itemId || session.FullNowPlayingItem?.Id == itemId;
            if (!plays)
            {
                continue;
            }

            playing++;
            if (session.TranscodingInfo is not null || session.PlayState?.PlayMethod == PlayMethod.Transcode)
            {
                transcoding++;
            }
        }

        return (playing, transcoding, unknown);
    }
}
