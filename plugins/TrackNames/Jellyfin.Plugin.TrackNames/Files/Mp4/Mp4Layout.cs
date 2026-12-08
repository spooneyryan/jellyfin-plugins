using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// An MP4 file's top-level boxes, read from their headers only (the media data is skipped): where the index
/// (<c>moov</c>) is against the media data (<c>mdat</c>), whether the file is fragmented, and a fingerprint that tells
/// the original from Track Names' copy of it, whatever their names.
/// </summary>
/// <remarks>
/// <para>The copy keeps the original's layout: <c>-movflags +faststart</c> (the index moved to the front by a second pass)
/// only when the original's <c>moov</c> came before its first <c>mdat</c> (spike TR-S4: it doubles the time).</para>
/// <para>The fingerprint is a SHA-256 of the length, every top-level box's type and size, the whole of every box but
/// <c>mdat</c> (<c>ftyp</c>, <c>moov</c>, <c>free</c>, <c>uuid</c>, …; the index of a long film is a few MB), and the
/// first and last 64 KiB of each <c>mdat</c>. The copy's index differs from the original's in the renamed track's name
/// box at least, so the two never share a fingerprint, while a rename of either keeps its own: the swap's recovery tells
/// which file is under which name by it (a file system's own file ids change on a rename on FAT and exFAT).</para>
/// </remarks>
internal sealed class Mp4Layout
{
    /// <summary>How much of each <c>mdat</c>'s start and end the fingerprint reads.</summary>
    public const int MediaSample = 64 * 1024;

    /// <summary>The most of one box outside the media data the fingerprint reads (a <c>moov</c> past it is
    /// hashed by its first and last <see cref="MediaSample"/> bytes, as <c>mdat</c> is).</summary>
    public const long MaxHashedBox = 256L * 1024 * 1024;

    private Mp4Layout(long length, IReadOnlyList<Mp4Box> boxes)
    {
        Length = length;
        Boxes = boxes;
    }

    /// <summary>Gets the file's length.</summary>
    public long Length { get; }

    /// <summary>Gets the top-level boxes, in the file's order.</summary>
    public IReadOnlyList<Mp4Box> Boxes { get; }

    /// <summary>Gets a value indicating whether the index (<c>moov</c>) comes before the first media data
    /// (<c>mdat</c>): the file was written for streaming ("fast start").</summary>
    public bool FastStart
    {
        get
        {
            var moov = IndexOf("moov");
            var mdat = IndexOf("mdat");
            return moov >= 0 && (mdat < 0 || moov < mdat);
        }
    }

    /// <summary>Gets a value indicating whether the file is fragmented (top-level <c>moof</c>, <c>mfra</c>, <c>sidx</c> or
    /// <c>styp</c> boxes): a layout Track Names doesn't copy.</summary>
    public bool Fragmented => Boxes.Any(b => b.Type is "moof" or "mfra" or "sidx" or "styp");

    /// <summary>Gets a value indicating whether the file has one index (<c>moov</c>) and media data.</summary>
    public bool HasIndex => Boxes.Count(b => b.Type == "moov") == 1;

    /// <summary>
    /// Reads a file's top-level boxes.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The layout; null when the file isn't laid out as an MP4 (a box past the end, a box too small, no
    /// <c>ftyp</c> or <c>moov</c>).</returns>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static Mp4Layout? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
        return Read(stream);
    }

    /// <summary>
    /// Reads a stream's top-level boxes.
    /// </summary>
    /// <param name="stream">The stream, seekable.</param>
    /// <returns>The layout, or null.</returns>
    public static Mp4Layout? Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var length = stream.Length;
        var boxes = new List<Mp4Box>();
        Span<byte> header = stackalloc byte[16];
        long position = 0;
        while (position < length)
        {
            if (length - position < 8 || boxes.Count >= 10_000)
            {
                return null;
            }

            stream.Position = position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.Latin1.GetString(header.Slice(4, 4));
            var headerSize = 8;
            if (size == 1)
            {
                if (length - position < 16)
                {
                    return null;
                }

                stream.ReadExactly(header.Slice(8, 8));
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = length - position;
            }

            if (size < headerSize || size > length - position)
            {
                return null;
            }

            boxes.Add(new Mp4Box(type, position, size, headerSize));
            position += size;
        }

        return boxes.Count > 0 && boxes[0].Type == "ftyp" && boxes.Any(b => b.Type == "moov") ? new Mp4Layout(length, boxes) : null;
    }

    /// <summary>
    /// Takes a file's fingerprint (see the remarks).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The fingerprint (<c>sha256:</c> and 64 hex digits); null when the file isn't laid out as an MP4.</returns>
    /// <exception cref="IOException">The file can't be read.</exception>
    public static string? Fingerprint(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        var layout = Read(stream);
        if (layout is null)
        {
            return null;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(number, layout.Length);
        hash.AppendData(number);
        var buffer = new byte[64 * 1024];
        foreach (var box in layout.Boxes)
        {
            hash.AppendData(System.Text.Encoding.Latin1.GetBytes(box.Type));
            BinaryPrimitives.WriteInt64BigEndian(number, box.Size);
            hash.AppendData(number);
            if (box.Type != "mdat" && box.Size <= MaxHashedBox)
            {
                Append(hash, stream, buffer, box.Offset, box.Size);
                continue;
            }

            var sample = Math.Min(box.Size, MediaSample);
            Append(hash, stream, buffer, box.Offset, sample);
            Append(hash, stream, buffer, box.Offset + box.Size - sample, sample);
        }

        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, Stream stream, byte[] buffer, long offset, long count)
    {
        stream.Position = offset;
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0)
            {
                throw new EndOfStreamException("The file ended inside a box.");
            }

            hash.AppendData(buffer, 0, read);
            count -= read;
        }
    }

    private int IndexOf(string type)
    {
        for (var i = 0; i < Boxes.Count; i++)
        {
            if (Boxes[i].Type == type)
            {
                return i;
            }
        }

        return -1;
    }
}
