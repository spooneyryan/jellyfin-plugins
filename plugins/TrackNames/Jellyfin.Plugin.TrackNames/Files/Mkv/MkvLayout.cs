using System;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.TrackNames.Files.Mkv;

/// <summary>
/// Where an MKV file's clusters begin, and where its trailing elements (those after the clusters) begin, read from the
/// EBML structure: the level-1 elements before the first Cluster (each one's id and size), and the positions the
/// SeekHead lists. Reads a few hundred bytes; never the clusters.
/// </summary>
/// <param name="Length">The file's length.</param>
/// <param name="FirstCluster">The offset of the first Cluster element: everything before it is the head.</param>
/// <param name="FirstListedAfterClusters">The smallest offset the SeekHead lists after the first Cluster (Cues, Tags, a
/// moved Tracks element, a second SeekHead); null when it lists none.</param>
internal sealed record MkvLayout(long Length, long FirstCluster, long? FirstListedAfterClusters)
{
    private const uint EbmlHeader = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint Cluster = 0x1F43B675;
    private const uint SeekHead = 0x114D9B74;
    private const uint Seek = 0x4DBB;
    private const uint SeekPosition = 0x53AC;

    // A level-1 element before the clusters bigger than this isn't believed (attachments are the big ones).
    private const long MaxHeadElement = 1L << 30;

    /// <summary>
    /// Reads a file's layout.
    /// </summary>
    /// <param name="stream">The file, readable and seekable.</param>
    /// <returns>The layout.</returns>
    /// <exception cref="InvalidDataException">The file isn't Matroska as this reads it (no EBML header or Segment, an
    /// element past the end, a level-1 element of unknown size before the clusters, no Cluster).</exception>
    public static MkvLayout Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var length = stream.Length;
        stream.Position = 0;
        var (id, _) = ReadId(stream);
        if (id != EbmlHeader)
        {
            throw new InvalidDataException("The file doesn't start with an EBML header.");
        }

        var headerSize = ReadSize(stream) ?? throw new InvalidDataException("The EBML header has no size.");
        Skip(stream, headerSize, length);
        (id, _) = ReadId(stream);
        if (id != Segment)
        {
            throw new InvalidDataException("The EBML header isn't followed by a Segment.");
        }

        ReadSize(stream);
        var segmentData = stream.Position;
        var listed = new List<long>();
        while (stream.Position < length)
        {
            var start = stream.Position;
            (id, _) = ReadId(stream);
            if (id == Cluster)
            {
                long? after = null;
                foreach (var position in listed)
                {
                    var absolute = segmentData + position;
                    if (absolute > start && absolute < length && (after is null || absolute < after))
                    {
                        after = absolute;
                    }
                }

                return new MkvLayout(length, start, after);
            }

            var size = ReadSize(stream) ?? throw new InvalidDataException("A level-1 element before the clusters has an unknown size.");
            if (size > MaxHeadElement || stream.Position + size > length)
            {
                throw new InvalidDataException("A level-1 element before the clusters runs past the end of the file.");
            }

            if (id == SeekHead)
            {
                ReadSeekPositions(stream, stream.Position + size, listed);
            }

            stream.Position = start;
            ReadId(stream);
            ReadSize(stream);
            Skip(stream, size, length);
        }

        throw new InvalidDataException("The file has no Cluster.");
    }

    // The SeekPosition of every Seek in a SeekHead ending at end.
    private static void ReadSeekPositions(Stream stream, long end, List<long> listed)
    {
        while (stream.Position < end)
        {
            var (id, _) = ReadId(stream);
            var size = ReadSize(stream) ?? throw new InvalidDataException("A Seek has an unknown size.");
            var next = stream.Position + size;
            if (id == Seek)
            {
                while (stream.Position < next)
                {
                    var (child, _) = ReadId(stream);
                    var childSize = ReadSize(stream) ?? throw new InvalidDataException("A SeekPosition has an unknown size.");
                    if (child == SeekPosition && childSize is > 0 and <= 8)
                    {
                        var buffer = new byte[childSize];
                        stream.ReadExactly(buffer);
                        long value = 0;
                        foreach (var b in buffer)
                        {
                            value = (value << 8) | b;
                        }

                        listed.Add(value);
                    }
                    else
                    {
                        stream.Position += childSize;
                    }
                }
            }

            stream.Position = next;
        }
    }

    // An element id, with its length marker kept (as Matroska ids are written).
    private static (uint Id, int Length) ReadId(Stream stream)
    {
        var first = stream.ReadByte();
        if (first <= 0)
        {
            throw new InvalidDataException("An element id is missing or invalid.");
        }

        var length = 1;
        var mask = 0x80;
        while (length <= 4 && (first & mask) == 0)
        {
            mask >>= 1;
            length++;
        }

        if (length > 4)
        {
            throw new InvalidDataException("An element id is longer than 4 bytes.");
        }

        uint value = (uint)first;
        for (var i = 1; i < length; i++)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                throw new InvalidDataException("The file ends inside an element id.");
            }

            value = (value << 8) | (uint)b;
        }

        return (value, length);
    }

    // An element size; null when it is unknown (all ones).
    private static long? ReadSize(Stream stream)
    {
        var first = stream.ReadByte();
        if (first <= 0)
        {
            throw new InvalidDataException("An element size is missing or invalid.");
        }

        var length = 1;
        var mask = 0x80;
        while ((first & mask) == 0)
        {
            mask >>= 1;
            length++;
        }

        long value = first & (mask - 1);
        var allOnes = value == mask - 1;
        for (var i = 1; i < length; i++)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                throw new InvalidDataException("The file ends inside an element size.");
            }

            allOnes &= b == 0xFF;
            value = (value << 8) | (uint)b;
        }

        return allOnes ? null : value;
    }

    private static void Skip(Stream stream, long size, long length)
    {
        if (stream.Position + size > length)
        {
            throw new InvalidDataException("An element runs past the end of the file.");
        }

        stream.Position += size;
    }
}
