using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// A test's look at an MP4's sample tables, for files the test made: each track's handler, its <c>stsz</c> (one sample
/// size for all, or each its own) and <c>stts</c>; an edit list cut short in place (the bytes of one field), and an
/// audio track relabelled as samples that aren't its frames (its tables written again, its bytes moved into one chunk).
/// </summary>
internal static class Mp4Tables
{
    /// <summary>
    /// Reads every track's tables.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>Each track, in order.</returns>
    public static IReadOnlyList<Track> Read(string path)
    {
        var data = File.ReadAllBytes(path);
        return Traks(data).Select(t => Track.Of(data, t.Start, t.End)).ToList();
    }

    /// <summary>
    /// Halves the first edit's duration of the file's first audio track (an edit list version 0): players, and ffmpeg's
    /// read, leave out the samples past it.
    /// </summary>
    /// <param name="path">The file.</param>
    public static void TrimFirstAudio(string path)
    {
        var data = File.ReadAllBytes(path);
        var (start, end) = Traks(data).First(t => HandlerOf(data, t.Start, t.End) == "soun");
        var elst = Find(data, start, end, "edts", "elst") ?? throw new InvalidDataException("the audio track has no edit list");
        if (data[elst.Payload] != 0)
        {
            throw new InvalidDataException("the edit list isn't version 0");
        }

        var at = elst.Payload + 8;
        var duration = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), duration / 2);
        File.WriteAllBytes(path, data);
    }

    /// <summary>
    /// Adds boxes at the end of a box inside the index (which must be the file's last box, so no offset moves), every
    /// box around it made larger by as much. The way down names each box by its type; <c>trak:vide</c> is the first
    /// track of that handler, <c>entry</c> the first sample entry of an <c>stsd</c>, and <c>meta</c> is read as a full
    /// box.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="add">The boxes, whole.</param>
    /// <param name="way">The way down from <c>moov</c> (its first part).</param>
    public static void Insert(string path, byte[] add, params string[] way)
    {
        var data = File.ReadAllBytes(path);
        var tops = Boxes(data, 0, data.Length).ToList();
        if (tops[^1].Kind != "moov" || way.Length == 0 || way[0] != "moov")
        {
            throw new InvalidDataException("the index isn't last");
        }

        var chain = new List<Box> { tops[^1] };
        foreach (var step in way.Skip(1))
        {
            var parent = chain[^1];
            var from = parent.Kind switch
            {
                "meta" => parent.Payload + 4,
                "stsd" => parent.Payload + 8,
                _ => parent.Payload
            };
            Box? next = step switch
            {
                "entry" => Boxes(data, from, parent.End).First(),
                _ when step.StartsWith("trak:", StringComparison.Ordinal) => Boxes(data, from, parent.End).First(b => b.Kind == "trak" && HandlerOf(data, b.Payload, b.End) == step[5..]),
                _ => Boxes(data, from, parent.End).FirstOrDefault(b => b.Kind == step)
            };
            chain.Add(next ?? throw new InvalidDataException("no " + step + " in " + parent.Kind));
        }

        var at = chain[^1].End;
        var result = new byte[data.Length + add.Length];
        data.AsSpan(0, at).CopyTo(result);
        add.CopyTo(result, at);
        data.AsSpan(at).CopyTo(result.AsSpan(at + add.Length));
        foreach (var box in chain)
        {
            var start = box.Start;
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(start), BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(start)) + (uint)add.Length);
        }

        File.WriteAllBytes(path, result);
    }

    /// <summary>
    /// Gives the first sample entry of a track another type (<c>hvc1</c> to <c>dvh1</c>, <c>avc1</c> to <c>avc3</c>),
    /// its content as it was.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="handler">The track's handler.</param>
    /// <param name="type">The new type.</param>
    public static void Retag(string path, string handler, string type)
    {
        var data = File.ReadAllBytes(path);
        var stsd = BoxAt(path, "moov", "trak:" + handler, "mdia", "minf", "stbl", "stsd") ?? throw new InvalidDataException("no stsd");
        var at = data.AsSpan().IndexOf(stsd) + 16;
        if (at < 16)
        {
            throw new InvalidDataException("the sample entry wasn't found");
        }

        Encoding.Latin1.GetBytes(type, data.AsSpan(at + 4, 4));
        File.WriteAllBytes(path, data);
    }

    /// <summary>
    /// Adds a box at the end of the file (after the index).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="box">The box, whole.</param>
    public static void Append(string path, byte[] box)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write);
        stream.Write(box);
    }

    /// <summary>
    /// Makes a box.
    /// </summary>
    /// <param name="kind">Its type: four characters (Latin-1, so <c>©nam</c> works).</param>
    /// <param name="payload">What it holds.</param>
    /// <returns>The box.</returns>
    public static byte[] MakeBox(string kind, params byte[][] payload)
    {
        var body = payload.SelectMany(p => p).ToArray();
        return [.. Header(kind, body.Length), .. body];
    }

    /// <summary>
    /// Makes big-endian numbers' bytes: each value written in as many bytes as its width says.
    /// </summary>
    /// <param name="fields">The values and their widths (1, 2 or 4 bytes).</param>
    /// <returns>The bytes.</returns>
    public static byte[] Be(params (long Value, int Width)[] fields)
    {
        var bytes = new List<byte>();
        foreach (var (value, width) in fields)
        {
            for (var i = width - 1; i >= 0; i--)
            {
                bytes.Add((byte)(value >> (8 * i)));
            }
        }

        return [.. bytes];
    }

    /// <summary>
    /// Makes Dolby Vision's configuration box (<c>dvcC</c> up to profile 7, <c>dvvC</c> from 8): version 1.0, the
    /// profile and level, an RPU and a base layer, and the base layer's compatibility id.
    /// </summary>
    /// <param name="profile">The profile (5 or 8).</param>
    /// <param name="compatibility">The base layer's compatibility id (0 for profile 5, 1 for 8.1).</param>
    /// <returns>The box.</returns>
    public static byte[] DolbyVision(int profile, int compatibility)
    {
        var bits = (profile << 9) | (4 << 3) | (1 << 2) | 1;
        return MakeBox(profile <= 7 ? "dvcC" : "dvvC", [1, 0], Be((bits, 2)), [(byte)(compatibility << 4)], new byte[19]);
    }

    /// <summary>
    /// Makes an iTunes item: its atom holding one <c>data</c> box of a type (1 text, 21 a number).
    /// </summary>
    /// <param name="atom">The item's atom.</param>
    /// <param name="type">The data's type.</param>
    /// <param name="value">The data.</param>
    /// <returns>The item.</returns>
    public static byte[] Item(string atom, int type, byte[] value) => MakeBox(atom, MakeBox("data", Be((type, 4), (0, 4)), value));

    /// <summary>
    /// Makes an iTunes free-form item (<c>----</c>): its mean, name and text.
    /// </summary>
    /// <param name="mean">The mean (<c>com.apple.iTunes</c>).</param>
    /// <param name="name">The name.</param>
    /// <param name="value">The text.</param>
    /// <returns>The item.</returns>
    public static byte[] FreeForm(string mean, string name, string value)
        => MakeBox("----", MakeBox("mean", new byte[4], Encoding.UTF8.GetBytes(mean)), MakeBox("name", new byte[4], Encoding.UTF8.GetBytes(name)), MakeBox("data", Be((1, 4), (0, 4)), Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Gets a box's whole bytes from a file's index, by its way down (see <see cref="Insert"/>), or null when it isn't
    /// there.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="way">The way down from <c>moov</c>.</param>
    /// <returns>The box, or null.</returns>
    public static byte[]? BoxAt(string path, params string[] way)
    {
        var data = File.ReadAllBytes(path);
        Box? box = Boxes(data, 0, data.Length).FirstOrDefault(b => b.Kind == way[0]);
        foreach (var step in way.Skip(1))
        {
            if (box is null)
            {
                return null;
            }

            var from = box.Kind switch { "meta" => box.Payload + 4, "stsd" => box.Payload + 8, _ => box.Payload };
            var parent = box;
            box = step switch
            {
                "entry" => Boxes(data, from, parent.End).FirstOrDefault(),
                _ when step.StartsWith("trak:", StringComparison.Ordinal) => Boxes(data, from, parent.End).FirstOrDefault(b => b.Kind == "trak" && HandlerOf(data, b.Payload, b.End) == step[5..]),
                _ when parent.Kind is "hvc1" or "hev1" or "dvh1" or "dvhe" or "avc1" or "avc3" or "av01" or "vp09" or "mp4v" or "encv" => Boxes(data, parent.Payload + 78, parent.End).FirstOrDefault(b => b.Kind == step),
                _ when parent.Kind is "mp4a" or "ac-3" or "ec-3" or "Opus" or "fLaC" or "enca" => Boxes(data, parent.Payload + 28, parent.End).FirstOrDefault(b => b.Kind == step),
                _ => Boxes(data, from, parent.End).FirstOrDefault(b => b.Kind == step)
            };
        }

        return box is null ? null : data[box.Start..box.End];
    }

    /// <summary>
    /// Gets the type of a track's first sample entry (<c>avc1</c>, <c>hvc1</c>, <c>dvh1</c>, …).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="handler">The track's handler.</param>
    /// <returns>The type.</returns>
    public static string? EntryOf(string path, string handler)
        => BoxAt(path, "moov", "trak:" + handler, "mdia", "minf", "stbl", "stsd", "entry") is { } entry ? Encoding.Latin1.GetString(entry, 4, 4) : null;

    /// <summary>
    /// Stores the file's first audio track (AC-3 at 448 kb/s, frames of 1792 bytes) as Malignant's is: its bytes back to
    /// back in one chunk (a second <c>mdat</c> before the index, which must be last), labelled as samples of one size
    /// (1536 bytes, each 1536 ticks, <c>stts</c> as many as <c>stsz</c>) that aren't its frames, and no edit list. The
    /// index looks whole, but ffmpeg's read finds the AC-3 frames themselves (its AC-3 parser), fewer than the samples.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="sampleSize">The one size the samples are labelled with.</param>
    /// <returns>How many samples the index now has.</returns>
    public static int RelabelFirstAudio(string path, uint sampleSize = 1536)
    {
        var data = File.ReadAllBytes(path);
        var tops = Boxes(data, 0, data.Length).ToList();
        if (tops[^1].Kind != "moov")
        {
            throw new InvalidDataException("the index isn't last");
        }

        var moov = Tree(data, tops[^1]);
        var trak = moov.Children!.First(t => t.Kind == "trak" && HandlerOf(data, t.At, t.End) == "soun");
        var stbl = trak.Get("mdia").Get("minf").Get("stbl");
        var (offsets, sizes) = Samples(data, stbl);
        using var audio = new MemoryStream();
        for (var i = 0; i < sizes.Count; i++)
        {
            audio.Write(data, (int)offsets[i], (int)sizes[i]);
        }

        var count = (int)(audio.Length / sampleSize);
        var at = (uint)tops[^1].Start + 8;
        stbl.Set("stts", Full(0, 1, (uint)count, sampleSize));
        stbl.Set("stsz", Full(0, sampleSize, (uint)count));
        stbl.Set("stsc", Full(0, 1, 1, (uint)count, 1));
        stbl.Set("stco", Full(0, 1, at));
        trak.Children!.RemoveAll(b => b.Kind == "edts");
        using var output = new MemoryStream();
        output.Write(data, 0, tops[^1].Start);
        output.Write(Header("mdat", (int)audio.Length));
        audio.WriteTo(output);
        output.Write(moov.Bytes());
        File.WriteAllBytes(path, output.ToArray());
        return count;
    }

    // Each sample's offset and size, from stsz, stsc and stco.
    private static (List<long> Offsets, List<uint> Sizes) Samples(byte[] data, Node stbl)
    {
        uint U(byte[] b, int i) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(i));
        var stsz = stbl.Get("stsz").Content!;
        var stsc = stbl.Get("stsc").Content!;
        var stco = stbl.Get("stco").Content!;
        var one = U(stsz, 4);
        var count = (int)U(stsz, 8);
        var sizes = Enumerable.Range(0, count).Select(i => one != 0 ? one : U(stsz, 12 + (4 * i))).ToList();
        var chunks = (int)U(stco, 4);
        var runs = (int)U(stsc, 4);
        var offsets = new List<long>();
        var sample = 0;
        for (var c = 0; c < chunks && sample < count; c++)
        {
            var perChunk = 0u;
            for (var r = 0; r < runs && U(stsc, 8 + (12 * r)) <= c + 1; r++)
            {
                perChunk = U(stsc, 12 + (12 * r));
            }

            long offset = U(stco, 8 + (4 * c));
            for (var k = 0; k < perChunk && sample < count; k++, sample++)
            {
                offsets.Add(offset);
                offset += sizes[sample];
            }
        }

        return (offsets, sizes);
    }

    private static byte[] Full(params uint[] fields)
    {
        var bytes = new byte[4 * fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4 * i), fields[i]);
        }

        return bytes;
    }

    private static byte[] Header(string kind, int payload)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(payload + 8));
        Encoding.Latin1.GetBytes(kind, header.AsSpan(4));
        return header;
    }

    private static Node Tree(byte[] data, Box box)
        => box.Kind is "moov" or "trak" or "mdia" or "minf" or "stbl"
            ? new Node(box.Kind, box.Payload, box.End, null, Boxes(data, box.Payload, box.End).Select(b => Tree(data, b)).ToList())
            : new Node(box.Kind, box.Payload, box.End, data[box.Payload..box.End], null);

    private static IEnumerable<(int Start, int End)> Traks(byte[] data)
    {
        var moov = Find(data, 0, data.Length, "moov") ?? throw new InvalidDataException("no moov");
        return Boxes(data, moov.Payload, moov.End).Where(b => b.Kind == "trak").Select(b => (b.Payload, b.End));
    }

    private static string? HandlerOf(byte[] data, int start, int end)
        => Find(data, start, end, "mdia", "hdlr") is { } hdlr ? Encoding.ASCII.GetString(data, hdlr.Payload + 8, 4) : null;

    private static Box? Find(byte[] data, int start, int end, params string[] path)
    {
        foreach (var box in Boxes(data, start, end))
        {
            if (box.Kind == path[0])
            {
                return path.Length == 1 ? box : Find(data, box.Payload, box.End, path[1..]);
            }
        }

        return null;
    }

    private static IEnumerable<Box> Boxes(byte[] data, int start, int end)
    {
        var at = start;
        while (at + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
            var header = 8;
            if (size == 1)
            {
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

            yield return new Box(Encoding.Latin1.GetString(data, at + 4, 4), at + header, (int)(at + size));
            at += (int)size;
        }
    }

    /// <summary>One track's tables.</summary>
    /// <param name="Handler">Its handler (<c>vide</c>, <c>soun</c>, …).</param>
    /// <param name="SampleSize">The one sample size <c>stsz</c> gives all its samples; 0 when each has its own.</param>
    /// <param name="Sizes">Each sample's size.</param>
    /// <param name="Durations">Each sample's duration (<c>stts</c>), in the track's time scale.</param>
    internal sealed record Track(string? Handler, uint SampleSize, IReadOnlyList<uint> Sizes, IReadOnlyList<uint> Durations)
    {
        public static Track Of(byte[] data, int start, int end)
        {
            var stbl = Find(data, start, end, "mdia", "minf", "stbl") ?? throw new InvalidDataException("no stbl");
            var stsz = Find(data, stbl.Payload, stbl.End, "stsz") ?? throw new InvalidDataException("no stsz");
            var sampleSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.Payload + 4));
            var count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.Payload + 8));
            var sizes = sampleSize != 0
                ? Enumerable.Repeat(sampleSize, count).ToList()
                : Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.Payload + 12 + (4 * i)))).ToList();
            var stts = Find(data, stbl.Payload, stbl.End, "stts") ?? throw new InvalidDataException("no stts");
            var entries = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Payload + 4));
            var durations = new List<uint>();
            for (var i = 0; i < entries; i++)
            {
                var n = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Payload + 8 + (8 * i)));
                var delta = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stts.Payload + 12 + (8 * i)));
                durations.AddRange(Enumerable.Repeat(delta, (int)n));
            }

            return new Track(HandlerOf(data, start, end), sampleSize, sizes, durations);
        }
    }

    private sealed record Box(string Kind, int Payload, int End)
    {
        public int Start => Payload - 8;
    }

    // A box read for rewriting: a container's children, or another box's content (its payload, which can be replaced).
    private sealed class Node(string kind, int at, int end, byte[]? content, List<Node>? children)
    {
        public string Kind { get; } = kind;

        public int At { get; } = at;

        public int End { get; } = end;

        public byte[]? Content { get; set; } = content;

        public List<Node>? Children { get; } = children;

        public Node Get(string kind) => Children!.First(c => c.Kind == kind);

        public void Set(string kind, byte[] content) => Get(kind).Content = content;

        public byte[] Bytes()
        {
            var payload = Children is null ? Content! : Children.SelectMany(c => c.Bytes()).ToArray();
            return [.. Header(Kind, payload.Length), .. payload];
        }
    }
}
