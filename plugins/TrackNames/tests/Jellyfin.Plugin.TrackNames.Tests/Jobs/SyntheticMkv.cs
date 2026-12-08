using System;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// Writes a small file with a Matroska layout (no real tracks): an EBML header, a Segment with a SeekHead that lists the
/// Cues after the clusters, a Void where the track headers would be, one Cluster of pseudo-random bytes, and the Cues.
/// Enough for the byte backup (<c>MkvLayout</c>, <c>MkvBackup</c>); the fake MKVToolNix answers for the tracks.
/// </summary>
internal static class SyntheticMkv
{
    /// <summary>The cluster's size by default: more than the 4 MiB tail, so the guards sample clusters.</summary>
    public const int DefaultCluster = 6 << 20;

    /// <summary>
    /// Writes the file.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="clusterBytes">The cluster's payload size.</param>
    /// <param name="seed">The payload's seed.</param>
    /// <returns>Where the first Cluster and the Cues start.</returns>
    public static (long Cluster, long Cues) Write(string path, int clusterBytes = DefaultCluster, int seed = 7)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var header = Element([0x1A, 0x45, 0xDF, 0xA3], Element([0x42, 0x86], [1]));

        // The SeekHead's size doesn't depend on the position (8 bytes), so it is built once to measure it.
        var voidElement = Element([0xEC], new byte[3000]);
        var cluster = Element([0x1F, 0x43, 0xB6, 0x75], Payload(clusterBytes, seed));
        var cuesPayload = Payload(1200, seed + 1);
        var cues = Element([0x1C, 0x53, 0xBB, 0x6B], cuesPayload);
        var seekHeadLength = SeekHead(0).Length;
        var cuesPosition = seekHeadLength + voidElement.Length + cluster.Length;
        var seekHead = SeekHead(cuesPosition);

        var content = new List<byte>();
        content.AddRange(seekHead);
        content.AddRange(voidElement);
        content.AddRange(cluster);
        content.AddRange(cues);
        var segmentSize = new byte[8];
        segmentSize[0] = 0x01;
        var size = (long)content.Count;
        for (var i = 7; i >= 1; i--)
        {
            segmentSize[i] = (byte)(size & 0xFF);
            size >>= 8;
        }

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        file.Write(header);
        file.Write([0x18, 0x53, 0x80, 0x67]);
        file.Write(segmentSize);
        var segmentData = file.Position;
        file.Write(content.ToArray());
        return (segmentData + seekHead.Length + voidElement.Length, segmentData + cuesPosition);
    }

    private static byte[] SeekHead(long cuesPosition)
    {
        var position = new byte[8];
        for (var i = 7; i >= 0; i--)
        {
            position[i] = (byte)(cuesPosition & 0xFF);
            cuesPosition >>= 8;
        }

        var seek = Element([0x4D, 0xBB], [.. Element([0x53, 0xAB], [0x1C, 0x53, 0xBB, 0x6B]), .. Element([0x53, 0xAC], position)]);
        return Element([0x11, 0x4D, 0x9B, 0x74], seek);
    }

    private static byte[] Element(byte[] id, byte[] payload)
    {
        // Sizes as 8-byte vints: simple, and valid EBML.
        var size = new byte[8];
        size[0] = 0x01;
        long value = payload.Length;
        for (var i = 7; i >= 1; i--)
        {
            size[i] = (byte)(value & 0xFF);
            value >>= 8;
        }

        var bytes = new byte[id.Length + 8 + payload.Length];
        id.CopyTo(bytes, 0);
        size.CopyTo(bytes, id.Length);
        payload.CopyTo(bytes, id.Length + 8);
        return bytes;
    }

    private static byte[] Payload(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
