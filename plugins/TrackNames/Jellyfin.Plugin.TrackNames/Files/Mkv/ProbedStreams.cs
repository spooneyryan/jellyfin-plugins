using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// A file's streams as Jellyfin's ffprobe reads them: what Jellyfin itself would store after reading the file again. The
/// after-write check compares them with the ones before: the same streams, and the new names in the titles.
/// </summary>
/// <param name="Streams">The streams, in ffprobe's order.</param>
internal sealed record ProbedStreams(IReadOnlyList<ProbedStream> Streams)
{
    /// <summary>Gets the audio streams, in the file's order (the n-th is the track at audio position n).</summary>
    [JsonIgnore]
    public IReadOnlyList<ProbedStream> Audio => Streams.Where(s => string.Equals(s.CodecType, "audio", StringComparison.Ordinal)).ToList();

    /// <summary>
    /// Gets ffprobe's arguments: each stream's index, type, codec, channels, tags and two of its flags, as JSON.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The arguments.</returns>
    public static IReadOnlyList<string> Arguments(string path)
        =>
        [
            "-v", "error",
            "-show_entries", "stream=index,codec_type,codec_name,channels:stream_tags:stream_disposition=comment,attached_pic",
            "-of", "json",
            path
        ];

    /// <summary>
    /// Reads ffprobe's JSON.
    /// </summary>
    /// <param name="json">The output.</param>
    /// <returns>The streams; null when the output isn't ffprobe's.</returns>
    public static ProbedStreams? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("streams", out var streams)
                || streams.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var list = new List<ProbedStream>();
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var tags = new Dictionary<string, string>(StringComparer.Ordinal);
                if (stream.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object)
                {
                    foreach (var tag in t.EnumerateObject())
                    {
                        if (tag.Value.ValueKind == JsonValueKind.String)
                        {
                            tags[tag.Name] = tag.Value.GetString() ?? string.Empty;
                        }
                    }
                }

                var disposition = stream.TryGetProperty("disposition", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
                list.Add(new ProbedStream
                {
                    Index = stream.TryGetProperty("index", out var i) && i.TryGetInt32(out var index) ? index : -1,
                    CodecType = Text(stream, "codec_type"),
                    CodecName = Text(stream, "codec_name"),
                    Channels = stream.TryGetProperty("channels", out var c) && c.TryGetInt32(out var channels) ? channels : null,
                    Tags = tags,
                    Comment = Flag(disposition, "comment"),
                    AttachedPicture = Flag(disposition, "attached_pic")
                });
            }

            return new ProbedStreams(list);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement disposition, string name)
        => disposition.ValueKind == JsonValueKind.Object && disposition.TryGetProperty(name, out var value) && value.TryGetInt32(out var set) && set != 0;
}
