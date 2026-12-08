using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// An MKV file's tracks as <c>mkvmerge -J</c> tells them: whether mkvmerge recognized the file as Matroska, its errors,
/// and each track's id, type, codec, UID, name, channels, language, commentary flag and track-level <c>TITLE</c> tag.
/// </summary>
/// <param name="Recognized">Whether mkvmerge recognized and supports the file.</param>
/// <param name="ContainerType">The container's type ("Matroska").</param>
/// <param name="Errors">mkvmerge's errors about the file.</param>
/// <param name="Tracks">The tracks, in the file's order (mkvmerge's ids).</param>
internal sealed record MkvTrackList(bool Recognized, string? ContainerType, IReadOnlyList<string> Errors, IReadOnlyList<MkvTrack> Tracks)
{
    /// <summary>mkvmerge's type of an audio track.</summary>
    public const string Audio = "audio";

    /// <summary>mkvmerge's type of a video track.</summary>
    public const string Video = "video";

    /// <summary>mkvmerge's type of a subtitle track.</summary>
    public const string Subtitles = "subtitles";

    /// <summary>Gets the audio tracks, in the file's order: the n-th is the track at audio position n.</summary>
    [JsonIgnore]
    public IReadOnlyList<MkvTrack> AudioTracks => Tracks.Where(t => t.Type == Audio).ToList();

    /// <summary>
    /// Gets a value indicating whether the file reads as a whole Matroska file: recognized, of type Matroska, and without errors.
    /// </summary>
    [JsonIgnore]
    public bool ReadsCleanly => Recognized && Errors.Count == 0 && string.Equals(ContainerType, "Matroska", StringComparison.Ordinal);

    /// <summary>
    /// Reads <c>mkvmerge -J</c>'s JSON, from its first <c>{</c>: a line before it (a locale warning some systems print)
    /// is skipped.
    /// </summary>
    /// <param name="json">The output.</param>
    /// <returns>The tracks; null when the output isn't mkvmerge's JSON.</returns>
    public static MkvTrackList? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var start = json.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json.AsMemory(start));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var container = root.TryGetProperty("container", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            var recognized = container.ValueKind == JsonValueKind.Object
                && Bool(container, "recognized") == true
                && Bool(container, "supported") == true;
            var type = container.ValueKind == JsonValueKind.Object ? Text(container, "type") : null;
            var errors = root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? string.Empty : x.GetRawText()).ToList()
                : [];
            var tracks = new List<MkvTrack>();
            if (root.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Array)
            {
                foreach (var track in t.EnumerateArray())
                {
                    if (track.ValueKind == JsonValueKind.Object)
                    {
                        tracks.Add(Track(track));
                    }
                }
            }

            return new MkvTrackList(recognized, type, errors, tracks.OrderBy(x => x.Id).ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static MkvTrack Track(JsonElement track)
    {
        var properties = track.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        bool has = properties.ValueKind == JsonValueKind.Object;
        return new MkvTrack
        {
            Id = track.TryGetProperty("id", out var id) && id.TryGetInt32(out var number) ? number : -1,
            Type = Text(track, "type") ?? string.Empty,
            Codec = Text(track, "codec"),
            CodecId = has ? Text(properties, "codec_id") : null,
            Uid = has ? Uid(properties) : null,
            Name = has ? Text(properties, "track_name") : null,
            Channels = has && properties.TryGetProperty("audio_channels", out var ch) && ch.TryGetInt32(out var channels) ? channels : null,
            Language = has ? Text(properties, "language") : null,
            LanguageIetf = has ? Text(properties, "language_ietf") : null,
            FlagCommentary = has ? Bool(properties, "flag_commentary") : null,
            TagTitle = has ? Text(properties, "tag_title") : null
        };
    }

    // A UID is a 64-bit unsigned number; kept as its decimal text, as mkvpropedit's track:=<uid> takes it.
    private static string? Uid(JsonElement properties)
    {
        if (!properties.TryGetProperty("uid", out var uid))
        {
            return null;
        }

        return uid.ValueKind switch
        {
            JsonValueKind.Number when uid.TryGetUInt64(out var value) => value.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.String when ulong.TryParse(uid.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) => value.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
