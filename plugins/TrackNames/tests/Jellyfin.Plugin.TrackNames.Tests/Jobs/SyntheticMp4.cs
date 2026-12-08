using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.TrackNames.Files.Mp4;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// Files laid out as MP4 files (<c>ftyp</c>, <c>moov</c>, <c>mdat</c>) whose index box holds what ffprobe would read in
/// them, as ffprobe's JSON: <see cref="FakeFfmpeg"/> reads and copies them. The media data is a pattern of the size
/// asked, the same in a copy.
/// </summary>
internal static class SyntheticMp4
{
    /// <summary>
    /// Gets the model of a film like Gladiator's MP4: a video, three audio tracks (AAC 5.1 unnamed and default, two
    /// AC-3 "ENG - DOLBY"), a mov_text subtitle, two chapters (and their text track) and global tags.
    /// </summary>
    /// <returns>ffprobe's JSON.</returns>
    public static JsonObject Gladiator()
    {
        var streams = new JsonArray
        {
            Stream(0, "video", "h264", "avc1", tags: new JsonObject { ["handler_name"] = "VideoHandler", ["language"] = "und" }, frames: 2500, extra: s =>
            {
                s["profile"] = "High";
                s["width"] = 1920;
                s["height"] = 1080;
                s["pix_fmt"] = "yuv420p";
            }, isDefault: true),
            Stream(1, "audio", "aac", "mp4a", tags: new JsonObject { ["handler_name"] = "SoundHandler", ["language"] = "eng" }, frames: 4700, extra: Audio(6, "5.1"), isDefault: true),
            Stream(2, "audio", "ac3", "ac-3", tags: new JsonObject { ["handler_name"] = "SoundHandler", ["language"] = "eng", ["title"] = "ENG - DOLBY" }, frames: 3125, extra: Audio(2, "stereo")),
            Stream(3, "audio", "ac3", "ac-3", tags: new JsonObject { ["handler_name"] = "SoundHandler", ["language"] = "eng", ["title"] = "ENG - DOLBY" }, frames: 3125, extra: Audio(2, "stereo")),
            Stream(4, "subtitle", "mov_text", "tx3g", tags: new JsonObject { ["handler_name"] = "SubtitleHandler", ["language"] = "eng", ["title"] = "English" }, frames: 12),
            Stream(5, "data", null, "text", tags: new JsonObject { ["handler_name"] = "SubtitleHandler" }, frames: 2)
        };
        return new JsonObject
        {
            ["streams"] = streams,
            ["chapters"] = new JsonArray
            {
                new JsonObject { ["start_time"] = "0.000000", ["tags"] = new JsonObject { ["title"] = "Opening" } },
                new JsonObject { ["start_time"] = "50.000000", ["tags"] = new JsonObject { ["title"] = "Battle" } }
            },
            ["format"] = new JsonObject
            {
                ["format_name"] = "mov,mp4,m4a,3gp,3g2,mj2",
                ["duration"] = "100.000000",
                ["tags"] = new JsonObject { ["major_brand"] = "isom", ["minor_version"] = "512", ["compatible_brands"] = "isomiso2avc1mp41", ["title"] = "Gladiator", ["encoder"] = "Lavf61" }
            }
        };
    }

    /// <summary>
    /// Writes a file of the model: <c>ftyp</c>, then <c>moov</c> before <c>mdat</c> (<paramref name="fastStart"/>) or
    /// after it, and any other top-level boxes at the end.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="model">ffprobe's JSON for it.</param>
    /// <param name="mediaBytes">The media data's size.</param>
    /// <param name="fastStart">Whether the index comes first.</param>
    /// <param name="media">The media data, when it is copied from another file.</param>
    /// <param name="brand">The major brand.</param>
    /// <param name="extraBoxes">More top-level boxes (e.g. <c>moof</c>).</param>
    public static void Write(string path, JsonObject model, long mediaBytes = 256 * 1024, bool fastStart = false, byte[]? media = null, string brand = "isom", params string[] extraBoxes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        WriteBox(stream, "ftyp", Encoding.Latin1.GetBytes(brand + "\0\0\u0002\0isomiso2mp41"));
        var moov = Encoding.UTF8.GetBytes(model.ToJsonString());
        media ??= Pattern(mediaBytes);
        if (fastStart)
        {
            WriteBox(stream, "moov", moov);
            WriteBox(stream, "mdat", media);
        }
        else
        {
            WriteBox(stream, "mdat", media);
            WriteBox(stream, "moov", moov);
        }

        foreach (var box in extraBoxes)
        {
            WriteBox(stream, box, new byte[16]);
        }
    }

    /// <summary>
    /// Reads the model a synthetic file holds.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Its model, or null when it isn't one.</returns>
    public static JsonObject? Model(string path)
    {
        var box = Box(path, "moov");
        return box is null ? null : JsonNode.Parse(Encoding.UTF8.GetString(box)) as JsonObject;
    }

    /// <summary>
    /// Reads a top-level box's content.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="type">The box.</param>
    /// <returns>Its content, or null.</returns>
    public static byte[]? Box(string path, string type)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var layout = Mp4Layout.Read(stream);
        var box = layout?.Boxes.FirstOrDefault(b => b.Type == type);
        if (box is null)
        {
            return null;
        }

        var content = new byte[box.Size - box.HeaderSize];
        stream.Position = box.Offset + box.HeaderSize;
        stream.ReadExactly(content);
        return content;
    }

    /// <summary>
    /// Gets Jellyfin's rows for a model, as its probe would store them (titles: title, then name, then the handler name
    /// unless it is the default one; a cover as an embedded image).
    /// </summary>
    /// <param name="model">ffprobe's JSON.</param>
    /// <returns>The rows.</returns>
    public static MediaStream[] Rows(JsonObject model)
    {
        var probe = Mp4Probe.Parse(model.ToJsonString())!;
        var rows = new List<MediaStream>();
        foreach (var s in probe.Streams.Where(s => s.CodecType != "data"))
        {
            rows.Add(s.CodecType switch
            {
                "video" when s.AttachedPicture => new MediaStream { Type = MediaStreamType.EmbeddedImage, Index = s.Index, Codec = s.CodecName },
                "video" => new MediaStream { Type = MediaStreamType.Video, Index = s.Index, Codec = s.CodecName, Width = s.Width, Height = s.Height, IsDefault = s.Flag("default") },
                "audio" => new MediaStream { Type = MediaStreamType.Audio, Index = s.Index, Codec = s.CodecName, Channels = s.Channels, Language = s.Language, Title = s.ShownName, IsDefault = s.Flag("default"), BitRate = 192_000 },
                _ => new MediaStream { Type = MediaStreamType.Subtitle, Index = s.Index, Codec = s.CodecName, Language = s.Language, Title = s.ShownName }
            });
        }

        return [.. rows];
    }

    /// <summary>Gets an audio stream's channels and layout, with a sample rate of 48 kHz.</summary>
    public static Action<JsonObject> Audio(int channels, string layout) => s =>
    {
        s["channels"] = channels;
        s["channel_layout"] = layout;
        s["sample_rate"] = "48000";
        s["profile"] = channels == 6 ? "LC" : null;
    };

    /// <summary>Makes a stream of the model.</summary>
    public static JsonObject Stream(int index, string type, string? codec, string tag, JsonObject? tags = null, long frames = 100, Action<JsonObject>? extra = null, bool isDefault = false, bool comment = false, bool picture = false)
    {
        var stream = new JsonObject
        {
            ["index"] = index,
            ["codec_type"] = type,
            ["codec_name"] = codec,
            ["codec_tag_string"] = tag,
            ["nb_frames"] = frames.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["duration"] = "100.000000",
            ["disposition"] = new JsonObject { ["default"] = isDefault ? 1 : 0, ["comment"] = comment ? 1 : 0, ["attached_pic"] = picture ? 1 : 0, ["forced"] = 0 },
            ["tags"] = tags ?? new JsonObject()
        };
        extra?.Invoke(stream);
        return stream;
    }

    private static byte[] Pattern(long size)
    {
        var bytes = new byte[size];
        new Random(4242).NextBytes(bytes);
        return bytes;
    }

    private static void WriteBox(Stream stream, string type, byte[] content)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(content.Length + 8));
        Encoding.Latin1.GetBytes(type, header[4..]);
        stream.Write(header);
        stream.Write(content);
    }
}
