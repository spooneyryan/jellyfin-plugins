using System;
using System.IO;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.TrackNames.Tracks;

/// <summary>
/// A sample of a file's content: a SHA-256 of its length, its first <see cref="BlockSize"/> bytes and its last
/// <see cref="BlockSize"/> bytes (the whole file when it is smaller than two blocks). It tells a file whose last-write
/// time alone changed (touched, or its tags rewritten in place by a tool that keeps the layout) from a remux of the same
/// size: a remux writes another header and another end, a touch writes nothing.
/// </summary>
/// <remarks>
/// It reads at most 128 KiB, so it is taken only where a kept name depends on it: at a rename, when a changed file
/// becomes a record's, and when a file of a record's size comes back with only another time. A folder (a Blu-ray or
/// DVD folder) has no sample.
/// </remarks>
internal static class FileSample
{
    /// <summary>The bytes read at each end: 64 KiB.</summary>
    public const int BlockSize = 64 * 1024;

    /// <summary>
    /// Takes a file's sample.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The sample (<c>sha256:</c> and 64 hex digits), or null when the path isn't a file that can be read.</returns>
    public static string? Of(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            var length = stream.Length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(length));
            var buffer = new byte[BlockSize];
            Append(hash, stream, buffer, (int)Math.Min(length, BlockSize));
            if (length > BlockSize)
            {
                var tail = (int)Math.Min(length - BlockSize, BlockSize);
                stream.Seek(length - tail, SeekOrigin.Begin);
                Append(hash, stream, buffer, tail);
            }

            return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static void Append(IncrementalHash hash, Stream stream, byte[] buffer, int count)
    {
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n == 0)
            {
                throw new IOException("The file ended early.");
            }

            read += n;
        }

        hash.AppendData(buffer, 0, count);
    }
}
