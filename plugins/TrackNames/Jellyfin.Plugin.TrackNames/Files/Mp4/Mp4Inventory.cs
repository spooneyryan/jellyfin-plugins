using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// An MP4 file's boxes as paths, read from its top-level boxes and its index (<c>moov</c>; the media data is never
/// read): what the check before the copy holds against what a copy made by ffmpeg is known to keep, and what the copy's
/// own boxes are held against before the swap.
/// </summary>
/// <remarks>
/// <para>A path names each box from the top: <c>moov/trak:soun2/mdia/minf/stbl/stsd/ac-3/dac3</c>. A track is named by
/// its handler and its place among the tracks of that handler (<c>trak:vide1</c>, <c>trak:soun2</c>); the QuickTime
/// chapter text track (a <c>text</c> track another track's <c>tref/chap</c> points at) is <c>trak:chapters</c>, not
/// read further: the copy writes it again from the chapters. A <c>uuid</c> box is named with its id
/// (<c>uuid:be7acfcb…</c>); an iTunes item with its atom (<c>moov/udta/meta/ilst/©nam</c>), a free-form one with its mean
/// and name (<c>moov/udta/meta/ilst/----:com.apple.iTunes:iTunMOVI</c>). Sample entries (<c>avc1</c>, <c>mp4a</c>, …)
/// are read into for their boxes (<c>avcC</c>, <c>dvvC</c>, <c>esds</c>, …). A sample group is named with its grouping
/// type (<c>stbl/sgpd:roll</c>, <c>stbl/sbgp:roll</c>), a track's <c>kind</c> with its scheme and value
/// (<c>udta/kind:urn:mpeg:dash:role:2011=commentary</c>).</para>
/// </remarks>
internal sealed class Mp4Inventory
{
    /// <summary>The XMP packet's <c>uuid</c> box id.</summary>
    public const string XmpUuid = "be7acfcb97a942e89c71999491e3afac";

    /// <summary>The most of an index read into memory.</summary>
    public const long MaxIndex = 256L * 1024 * 1024;

    // Boxes that hold boxes, read into.
    private static readonly HashSet<string> Containers = new(StringComparer.Ordinal) { "moov", "trak", "mdia", "minf", "stbl", "udta", "edts", "tref", "dinf", "ilst", "sinf", "schi", "mvex" };

    // Boxes that only an encrypted (DRM, CENC) file has.
    private static readonly HashSet<string> EncryptionBoxes = new(StringComparer.Ordinal) { "encv", "enca", "encs", "enct", "encm", "encf", "sinf", "schm", "tenc", "pssh", "senc", "drms", "drmi" };

    private Mp4Inventory(string? majorBrand, IReadOnlyList<string> boxes)
    {
        MajorBrand = majorBrand;
        Boxes = boxes;
    }

    /// <summary>Gets the major brand of the file's <c>ftyp</c> (<c>isom</c>, <c>mp42</c>, <c>qt  </c>, …).</summary>
    public string? MajorBrand { get; }

    /// <summary>Gets every box's path, each once, in the file's order.</summary>
    public IReadOnlyList<string> Boxes { get; }

    /// <summary>Gets the boxes that only an encrypted file has (<c>encv</c>, <c>sinf</c>, <c>tenc</c>, <c>pssh</c>,
    /// <c>senc</c>, …).</summary>
    public IReadOnlyList<string> EncryptionMarks => Boxes.Where(b => EncryptionBoxes.Contains(Leaf(b))).ToList();

    /// <summary>
    /// Reads a file's boxes.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="layout">Its top-level boxes.</param>
    /// <returns>The boxes; null when the index is larger than <see cref="MaxIndex"/> or isn't laid out as boxes.</returns>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static Mp4Inventory? Read(string path, Mp4Layout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.None);
        return Read(stream, layout);
    }

    /// <summary>
    /// Reads a stream's boxes.
    /// </summary>
    /// <param name="stream">The stream, seekable.</param>
    /// <param name="layout">Its top-level boxes.</param>
    /// <returns>The boxes, or null.</returns>
    public static Mp4Inventory? Read(Stream stream, Mp4Layout layout)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(layout);
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string p)
        {
            if (seen.Add(p))
            {
                paths.Add(p);
            }
        }

        string? brand = null;
        foreach (var box in layout.Boxes)
        {
            if (box.Type == "uuid")
            {
                var id = new byte[16];
                stream.Position = box.Offset + box.HeaderSize;
                Add(box.Size - box.HeaderSize >= 16 && stream.Read(id, 0, 16) == 16 ? "uuid:" + Convert.ToHexStringLower(id) : "uuid");
                continue;
            }

            if (box.Type is "ftyp" or "moov")
            {
                if (box.Size > MaxIndex)
                {
                    return null;
                }

                var data = new byte[box.Size];
                stream.Position = box.Offset;
                stream.ReadExactly(data);
                var payload = data.AsSpan(box.HeaderSize);
                switch (box.Type)
                {
                    case "ftyp":
                        brand = payload.Length >= 4 ? Encoding.Latin1.GetString(payload[..4]) : null;
                        Add("ftyp");
                        break;
                    default:
                        Add("moov");
                        if (!ReadMoov(data, box.HeaderSize, Add))
                        {
                            return null;
                        }

                        break;
                }

                continue;
            }

            Add(box.Type);
        }

        return new Mp4Inventory(brand, paths);
    }

    /// <summary>
    /// Reads a file's encoder tag (the iTunes item <c>©too</c>), which a copy made with ffmpeg replaces with its own.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="layout">Its top-level boxes.</param>
    /// <returns>The tag; null when the file has none (or its index is larger than <see cref="MaxIndex"/>).</returns>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static string? ReadEncoder(string path, Mp4Layout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (layout.Boxes.FirstOrDefault(b => b.Type == "moov") is not { } moov || moov.Size > MaxIndex)
        {
            return null;
        }

        var data = new byte[moov.Size];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.None))
        {
            stream.Position = moov.Offset;
            stream.ReadExactly(data);
        }

        var root = new Node("moov", moov.HeaderSize, data.Length);
        return Find(data, root, "udta") is { } udta && Find(data, udta, "meta") is { } meta && Find(data, meta, "ilst") is { } ilst
            && Find(data, ilst, "©too") is { } item && Find(data, item, "data") is { } value && value.End - value.Payload > 8
                ? Encoding.UTF8.GetString(data, value.Payload + 8, value.End - value.Payload - 8)
                : null;
    }

    /// <summary>
    /// Gets a path's last box.
    /// </summary>
    /// <param name="path">The path.</param>
    /// <returns>The box.</returns>
    public static string Leaf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var at = path.LastIndexOf('/');
        return at < 0 ? path : path[(at + 1)..];
    }

    private static bool ReadMoov(byte[] data, int start, Action<string> add)
    {
        // The chapter tracks: the ids a tref/chap points at.
        var chapterIds = new HashSet<uint>();
        var traks = Children(data, start, data.Length).Where(b => b.Type == "trak").ToList();
        foreach (var trak in traks)
        {
            if (Find(data, trak, "tref") is { } tref && Find(data, tref, "chap") is { } chap)
            {
                for (var at = chap.Payload; at + 4 <= chap.End; at += 4)
                {
                    chapterIds.Add(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)));
                }
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var budget = 200_000;
        foreach (var box in Children(data, start, data.Length))
        {
            if (box.Type != "trak")
            {
                if (!Walk(data, box, "moov/" + box.Type, null, add, ref budget, 1))
                {
                    return false;
                }

                continue;
            }

            var handler = HandlerOf(data, box) ?? "none";
            var id = Find(data, box, "tkhd") is { } tkhd ? TrackId(data, tkhd) : null;
            if (handler == "text" && id is { } trackId && chapterIds.Contains(trackId))
            {
                add("moov/trak:chapters");
                continue;
            }

            var n = counts[handler] = counts.TryGetValue(handler, out var seen) ? seen + 1 : 1;
            var name = "moov/trak:" + handler + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!Walk(data, box, name, handler, add, ref budget, 1))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Walk(byte[] data, Node box, string path, string? handler, Action<string> add, ref int budget, int depth)
    {
        if (--budget < 0 || depth > 16)
        {
            return false;
        }

        add(path);
        int? from = box.Type switch
        {
            _ when Containers.Contains(box.Type) => box.Payload,
            "meta" => MetaStart(data, box),
            "stsd" => box.Payload + 8,
            _ when path.EndsWith("/stsd/" + box.Type, StringComparison.Ordinal) => EntryStart(data, box, handler),
            _ => null
        };

        if (from is not { } start || start > box.End)
        {
            return true;
        }

        if (path.EndsWith("/ilst", StringComparison.Ordinal))
        {
            // The items: each named by its atom (its data boxes aren't named).
            foreach (var item in Children(data, start, box.End))
            {
                add(path + "/" + (item.Type == "----" ? "----:" + Text(data, item, "mean") + ":" + Text(data, item, "name") : item.Type));
            }

            return true;
        }

        foreach (var child in Children(data, start, box.End))
        {
            if (!Walk(data, child, path + "/" + Label(data, child), handler, add, ref budget, depth + 1))
            {
                return false;
            }
        }

        return true;
    }

    // A box's name in a path: its type, with what tells boxes of one type apart where a copy may keep one and lose
    // another: a sample group's grouping type (sgpd:roll, sbgp:rap ) and a track kind's scheme and value
    // (kind:urn:mpeg:dash:role:2011=commentary).
    private static string Label(byte[] data, Node box)
    {
        switch (box.Type)
        {
            case "sgpd" or "sbgp" when box.End - box.Payload >= 8:
                return box.Type + ":" + Encoding.Latin1.GetString(data, box.Payload + 4, 4);
            case "kind" when box.End - box.Payload > 4:
                var text = Encoding.UTF8.GetString(data, box.Payload + 4, box.End - box.Payload - 4).Split((char)0);
                var value = text.Length > 1 ? text[1] : string.Empty;
                return "kind:" + Clean(text[0]) + "=" + Clean(value);
            default:
                return box.Type;
        }

        static string Clean(string text) => new(text.Select(c => c is '/' || char.IsControl(c) ? '_' : c).ToArray());
    }

    // An iTunes free-form item's mean or name (a full box holding UTF-8 text).
    private static string Text(byte[] data, Node item, string type)
        => Find(data, item, type) is { } box && box.End - box.Payload > 4 ? Encoding.UTF8.GetString(data, box.Payload + 4, box.End - box.Payload - 4) : "?";

    // Where a meta box's children start: ISO's meta is a full box (4 bytes of version and flags), QuickTime's isn't.
    private static int MetaStart(byte[] data, Node meta)
        => meta.End - meta.Payload >= 12 && Encoding.Latin1.GetString(data, meta.Payload + 4, 4) == "hdlr" ? meta.Payload : meta.Payload + 4;

    // Where a sample entry's boxes start, by its track's handler: video after 78 bytes, audio after 28 (44 or 64 for
    // QuickTime's versions 1 and 2), timed text (tx3g) after 38, WebVTT after 8; null for others (not read into).
    private static int? EntryStart(byte[] data, Node entry, string? handler)
    {
        var p = entry.Payload;
        switch (handler)
        {
            case "vide":
                return p + 78;
            case "soun":
                if (entry.End - p < 10)
                {
                    return null;
                }

                var version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 8));
                return version switch { 0 => p + 28, 1 => p + 44, 2 => p + 64, _ => null };
            case "sbtl" or "text" or "subt" when entry.Type == "tx3g":
                return p + 38;
            case "text" or "subt" when entry.Type == "wvtt":
                return p + 8;
            default:
                return null;
        }
    }

    private static string? HandlerOf(byte[] data, Node trak)
        => Find(data, trak, "mdia") is { } mdia && Find(data, mdia, "hdlr") is { } hdlr && hdlr.End - hdlr.Payload >= 12
            ? Encoding.Latin1.GetString(data, hdlr.Payload + 8, 4)
            : null;

    private static uint? TrackId(byte[] data, Node tkhd)
    {
        var p = tkhd.Payload;
        if (tkhd.End - p < 24)
        {
            return null;
        }

        // Version 1: 8-byte times, so the id comes after 4 + 16 bytes; version 0 after 4 + 8.
        return BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + (data[p] == 1 ? 20 : 12)));
    }

    private static Node? Find(byte[] data, Node parent, string type)
        => Children(data, parent.Type == "meta" ? MetaStart(data, parent) : parent.Payload, parent.End).FirstOrDefault(b => b.Type == type);

    private static IEnumerable<Node> Children(byte[] data, int start, int end)
    {
        var at = start;
        while (at + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
            var header = 8;
            if (size == 1)
            {
                if (at + 16 > end)
                {
                    yield break;
                }

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - at;
            }

            if (size < header || at + size > end)
            {
                yield break;
            }

            yield return new Node(Encoding.Latin1.GetString(data, at + 4, 4), at + header, (int)(at + size));
            at += (int)size;
        }
    }

    private readonly record struct Node(string Type, int Payload, int End);
}
