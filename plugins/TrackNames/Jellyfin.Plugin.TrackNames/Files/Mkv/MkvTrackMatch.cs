using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// The rules that tie an MKV file's tracks (<c>mkvmerge -J</c>) to the streams Jellyfin stored from its last reading of
/// the file, before anything is written (a damaged TrackEntry can make mkvmerge skip the video
/// track without a word, and mkvpropedit then wrote the header without it). The file must read cleanly as Matroska, and
/// have the same video, audio and subtitle tracks, in the same order, with the same codecs, channels, languages and
/// names; otherwise nothing is written.
/// </summary>
/// <remarks>
/// A track-level <c>TITLE</c> tag replaces the track's name in ffprobe and so in Jellyfin, and
/// mkvpropedit can only replace all of a track's tags at once (<c>--tags track:=&lt;uid&gt;:file.xml</c>), which would
/// drop the others (the statistics tags, an encoder's). So a track with a <c>TITLE</c> tag is refused
/// (<see cref="TitleTag"/>): Track Names never rewrites tags.
/// </remarks>
internal static class MkvTrackMatch
{
    /// <summary>The file doesn't read cleanly as Matroska.</summary>
    public const string NotMatroska = "NotMatroska";

    /// <summary>The file's tracks aren't the ones Jellyfin stored.</summary>
    public const string TracksDiffer = "TracksDiffer";

    /// <summary>The track has a <c>TITLE</c> tag, which players show instead of its name.</summary>
    public const string TitleTag = "TitleTag";

    // ISO 639-2 bibliographic codes and their terminology twins: either may be stored.
    private static readonly Dictionary<string, string> LanguageTwins = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["chi"] = "zho", ["cze"] = "ces", ["dut"] = "nld",
        ["fre"] = "fra", ["geo"] = "kat", ["ger"] = "deu", ["gre"] = "ell", ["ice"] = "isl", ["mac"] = "mkd", ["mao"] = "mri",
        ["may"] = "msa", ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["tib"] = "bod", ["wel"] = "cym"
    };

    /// <summary>
    /// Gets the ffprobe codec name (as Jellyfin stores it) of a Matroska codec id, for the audio codecs; null for one
    /// the rules don't know, which isn't compared.
    /// </summary>
    /// <param name="codecId">The codec id ("A_AC3").</param>
    /// <returns>The name ("ac3"), or null.</returns>
    public static string? AudioCodecName(string? codecId)
    {
        if (string.IsNullOrWhiteSpace(codecId))
        {
            return null;
        }

        var id = codecId.Trim().ToUpperInvariant();
        if (id.StartsWith("A_AC3", StringComparison.Ordinal))
        {
            return "ac3";
        }

        if (id.StartsWith("A_DTS", StringComparison.Ordinal))
        {
            return "dts";
        }

        if (id.StartsWith("A_AAC", StringComparison.Ordinal))
        {
            return "aac";
        }

        if (id.StartsWith("A_PCM", StringComparison.Ordinal))
        {
            return "pcm";
        }

        return id switch
        {
            "A_EAC3" => "eac3",
            "A_TRUEHD" => "truehd",
            "A_MLP" => "mlp",
            "A_FLAC" => "flac",
            "A_OPUS" => "opus",
            "A_VORBIS" => "vorbis",
            "A_MPEG/L3" => "mp3",
            "A_MPEG/L2" => "mp2",
            "A_MPEG/L1" => "mp1",
            "A_ALAC" => "alac",
            "A_TTA1" => "tta",
            "A_WAVPACK4" => "wavpack",
            _ => null
        };
    }

    /// <summary>
    /// Gets whether a Matroska codec id and the codec Jellyfin stored are the same codec; a codec either side doesn't
    /// know counts as the same.
    /// </summary>
    /// <param name="codecId">The codec id.</param>
    /// <param name="stored">Jellyfin's codec.</param>
    /// <returns>Whether they agree.</returns>
    public static bool SameAudioCodec(string? codecId, string? stored)
    {
        var file = AudioCodecName(codecId);
        var known = TrackFingerprint.NormalizeCodec(stored);
        if (file is null || known is null)
        {
            return true;
        }

        return file == "pcm" ? known.StartsWith("pcm", StringComparison.Ordinal) : string.Equals(file, known, StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets whether the file's language and the one Jellyfin stored agree: both unknown counts as the same, as does a
    /// bibliographic code and its terminology twin (<c>ger</c>, <c>deu</c>); a language only one side knows counts as the
    /// same too.
    /// </summary>
    /// <param name="track">The file's track.</param>
    /// <param name="stored">Jellyfin's language.</param>
    /// <returns>Whether they agree.</returns>
    public static bool SameLanguage(MkvTrack track, string? stored)
    {
        ArgumentNullException.ThrowIfNull(track);
        return SameLanguage(track.Language, stored);
    }

    /// <summary>
    /// Gets whether a file's language and the one Jellyfin stored agree, by the rule of
    /// <see cref="SameLanguage(MkvTrack, string?)"/>.
    /// </summary>
    /// <param name="language">The file's language.</param>
    /// <param name="stored">Jellyfin's language.</param>
    /// <returns>Whether they agree.</returns>
    public static bool SameLanguage(string? language, string? stored)
    {
        var file = TrackFingerprint.NormalizeLanguage(language);
        var known = TrackFingerprint.NormalizeLanguage(stored);
        if (file is null || known is null)
        {
            return true;
        }

        return string.Equals(Twin(file), Twin(known), StringComparison.Ordinal);
    }

    /// <summary>
    /// Gets the name Jellyfin reads for a track: its <c>TITLE</c> tag when it has one, else its name.
    /// </summary>
    /// <param name="track">The track.</param>
    /// <returns>The name; null for none.</returns>
    public static string? ShownName(MkvTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return track.TagTitle ?? track.Name;
    }

    /// <summary>
    /// Checks the file's tracks against the streams Jellyfin stored: the same video, audio and subtitle tracks in the
    /// same order, each audio track with the same codec, channels, language and name (the file's own name, given by
    /// <paramref name="fileTitles"/> by audio position, since a name kept in Jellyfin replaces the stored title).
    /// </summary>
    /// <param name="file">The file's tracks.</param>
    /// <param name="stored">Jellyfin's stored streams of the item.</param>
    /// <param name="fileTitles">The file's own name of each audio track Jellyfin read, by audio position.</param>
    /// <returns>Null when they agree; otherwise why not.</returns>
    public static FileRefusal? Compare(MkvTrackList file, IReadOnlyList<MediaStream> stored, IReadOnlyDictionary<int, string?> fileTitles)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(fileTitles);
        if (!file.ReadsCleanly)
        {
            // Decided by the container mkvmerge reads, never by the name: an MP4 or a transport stream named .mkv.
            if (file.Recognized && file.ContainerType is { Length: > 0 } type && !string.Equals(type, "Matroska", StringComparison.Ordinal))
            {
                return new FileRefusal(
                    NotMatroska,
                    "The file isn't a Matroska file, whatever its name says: MKVToolNix reads it as " + type + ". Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed.");
            }

            return new FileRefusal(
                NotMatroska,
                "MKVToolNix doesn't read the file as a whole Matroska file" + (file.Errors.Count > 0 ? " (" + string.Join("; ", file.Errors) + ")" : string.Empty) + ". Nothing was changed.");
        }

        var own = stored.Where(s => s is not null && !s.IsExternal).ToList();
        var video = own.Count(s => s.Type == MediaStreamType.Video);
        var subtitles = own.Count(s => s.Type == MediaStreamType.Subtitle);
        var audio = TrackReader.OwnAudio(own);
        var fileVideo = file.Tracks.Count(t => t.Type == MkvTrackList.Video);
        var fileSubtitles = file.Tracks.Count(t => t.Type == MkvTrackList.Subtitles);
        var fileAudio = file.AudioTracks;

        if (fileVideo != video || fileAudio.Count != audio.Count || fileSubtitles != subtitles)
        {
            return Differ(Say($"MKVToolNix reads {fileVideo} video, {fileAudio.Count} audio and {fileSubtitles} subtitle tracks in the file, and Jellyfin {video}, {audio.Count} and {subtitles}"));
        }

        for (var i = 0; i < audio.Count; i++)
        {
            var position = i + 1;
            var track = fileAudio[i];
            var row = audio[i];
            if (!SameAudioCodec(track.CodecId, row.Codec))
            {
                return Differ(Say($"audio track {position} is {track.Codec ?? track.CodecId} in the file and {row.Codec} in Jellyfin"));
            }

            if (track.Channels is { } channels && row.Channels is { } known && channels != known)
            {
                return Differ(Say($"audio track {position} has {channels} channels in the file and {known} in Jellyfin"));
            }

            if (!SameLanguage(track, row.Language))
            {
                return Differ(Say($"audio track {position}'s language is {track.Language} in the file and {row.Language} in Jellyfin"));
            }

            var title = fileTitles.TryGetValue(position, out var t) ? t : row.Title;
            if (!string.Equals(Blank(ShownName(track)), Blank(title), StringComparison.Ordinal))
            {
                return Differ(Say($"the file names audio track {position} \"{ShownName(track)}\" and Jellyfin read \"{title}\""));
            }
        }

        return null;
    }

    /// <summary>
    /// Gets the refusal for a track with a <c>TITLE</c> tag, or null.
    /// </summary>
    /// <param name="position">The track's audio position.</param>
    /// <param name="track">The track.</param>
    /// <returns>The refusal, or null.</returns>
    public static FileRefusal? CheckTitleTag(int position, MkvTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        return track.TagTitle is null
            ? null
            : new FileRefusal(
                TitleTag,
                Say($"The file gives audio track {position} a title tag (\"{track.TagTitle}\"), which players and Jellyfin show instead of the track's name, and Track Names doesn't change tags. Keep the name in Jellyfin, or remove the tag with MKVToolNix first. Nothing was changed."));
    }

    private static FileRefusal Differ(string what)
        => new(TracksDiffer, "The file's tracks aren't the ones Jellyfin read: " + what + ". Refresh the item's metadata so Jellyfin reads the file again, then try again. Nothing was changed.");

    private static string Twin(string code) => LanguageTwins.TryGetValue(code, out var twin) ? twin : code;

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
