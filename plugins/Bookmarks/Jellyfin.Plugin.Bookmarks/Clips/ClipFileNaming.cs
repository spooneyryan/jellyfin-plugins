using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.Bookmarks.Model;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// Produces readable, filesystem-safe names for clip files and folders.
/// </summary>
internal static class ClipFileNaming
{
    private const int MaxNameLength = 80;

    /// <summary>
    /// The most UTF-8 bytes one part of a name (the bookmark's name, the video's, a user's folder) may take. Linux file
    /// systems (ext4, XFS, Btrfs, ZFS) allow 255 bytes in a name, not 255 characters: 255 minus the range
    /// (<c> [hh.mm.ss-hh.mm.ss]</c>, 20), a <c> (999)</c> of a taken name (6), the separator <c> - </c> (3) and the longest
    /// suffix a clip's files get while written (<c>-fanart.jpeg.&lt;32 hex&gt;.tmp</c>, 49), shared by two parts. Latin
    /// names reach <see cref="MaxNameLength"/> first; a long Cyrillic, Greek, Chinese or Japanese name reaches this.
    /// </summary>
    internal const int MaxNameBytes = 88;

    // Characters that are invalid in Windows file names. Used on every platform so clip folders
    // stay usable over SMB shares.
    private static readonly char[] _invalidCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly string[] _reservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    /// <summary>
    /// Gets the file extension for a clip mode.
    /// </summary>
    /// <param name="mode">The clip mode.</param>
    /// <returns><c>.mp4</c> for accurate clips, <c>.mkv</c> for fast ones.</returns>
    public static string GetExtension(BookmarkClipMode mode) => mode == BookmarkClipMode.Fast ? ".mkv" : ".mp4";

    /// <summary>
    /// Gets the clip mode a clip file was made with, from its extension: the reverse of <see cref="GetExtension"/>, for a
    /// clip that outlived its job and is known only by its file (a clip-only tombstone; an adopted file).
    /// </summary>
    /// <param name="path">The clip file's path or name.</param>
    /// <returns><see cref="BookmarkClipMode.Fast"/> for <c>.mkv</c> in any case, otherwise <see cref="BookmarkClipMode.Accurate"/>.</returns>
    public static BookmarkClipMode GetMode(string? path)
        => string.Equals(Path.GetExtension(path), ".mkv", StringComparison.OrdinalIgnoreCase) ? BookmarkClipMode.Fast : BookmarkClipMode.Accurate;

    /// <summary>
    /// Builds a clip file name such as <c>Bank job - Heat (1995) [01.52.10-01.55.00].mp4</c>: the bookmark's name, the video's,
    /// the range (older clip files have the video's name first, <see cref="BuildLegacyStem"/>).
    /// </summary>
    /// <param name="itemName">The item's display name.</param>
    /// <param name="note">The bookmark's name, if any (<c>BookmarkNames.ClipFileLabel</c>: never its note).</param>
    /// <param name="startTicks">The clip start.</param>
    /// <param name="endTicks">The clip end.</param>
    /// <param name="mode">The clip mode, which picks the extension.</param>
    /// <returns>The file name.</returns>
    public static string BuildFileName(string itemName, string? note, long startTicks, long endTicks, BookmarkClipMode mode)
    {
        var name = BuildStem(itemName, note);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{name} [{FormatTimestamp(startTicks)}-{FormatTimestamp(endTicks)}]{GetExtension(mode)}");
    }

    /// <summary>
    /// Builds the part of a clip file name before its range, such as <c>Bank job - Heat (1995)</c> (the name the
    /// user gave first, then the video's), or <c>Heat (1995)</c> without a name: what <see cref="BuildFileName"/>
    /// starts with, and what <see cref="ClipNamePattern.Stem"/> reads back from a file name. The My Clips list compares the two
    /// for its "Name changed" badge (<c>IsNameOutdated</c>, which also takes <see cref="BuildLegacyStem"/>).
    /// </summary>
    /// <remarks>
    /// Each part is sanitized and cut to 80 characters and <see cref="MaxNameBytes"/> UTF-8 bytes on its own
    /// (<see cref="Sanitize(string?, int, int)"/>), so a long name never pushes the
    /// video's name out. A stem can't be a reserved device name: without a name it is the video's name (or <c>Clip</c>), and
    /// the range always follows it in a file name.
    /// </remarks>
    /// <param name="itemName">The item's display name.</param>
    /// <param name="note">The bookmark's name, if any (<c>BookmarkNames.ClipFileLabel</c>: never its note).</param>
    /// <returns>The stem.</returns>
    public static string BuildStem(string itemName, string? note) => StemWithin(itemName, note, MaxNameBytes);

    /// <summary>
    /// Builds the stem of older clip files, the video's name first, then the bookmark's
    /// (<c>Heat (1995) - Bank job</c>): a clip file named so is still named after its record, so the "Name changed" badge
    /// doesn't show for it and nothing renames it on its own. Its Rename and Rename file give it <see cref="BuildStem"/>.
    /// </summary>
    /// <param name="itemName">The item's display name.</param>
    /// <param name="note">The bookmark's name, if any.</param>
    /// <returns>The stem in the older order.</returns>
    public static string BuildLegacyStem(string itemName, string? note) => LegacyStemWithin(itemName, note, MaxNameBytes);

    /// <summary>
    /// Whether a clip file's stem (<see cref="ClipNamePattern.Stem"/>) is the one its record gives: today's order
    /// (<see cref="BuildStem"/>) or the older order (<see cref="BuildLegacyStem"/>), each also as it was cut while names were cut
    /// by characters only (before the byte limit, <see cref="MaxNameBytes"/>). Compared as written: a
    /// change of case is a change.
    /// </summary>
    /// <param name="stem">The file name's stem.</param>
    /// <param name="itemName">The record's video name.</param>
    /// <param name="label">The record's name (<c>BookmarkNames.ClipFileLabel</c>).</param>
    /// <returns>Whether the file is named after its record.</returns>
    public static bool IsStemOf(string stem, string itemName, string? label)
        => string.Equals(stem, BuildStem(itemName, label), StringComparison.Ordinal)
            || string.Equals(stem, BuildLegacyStem(itemName, label), StringComparison.Ordinal)
            || string.Equals(stem, StemWithin(itemName, label, int.MaxValue), StringComparison.Ordinal)
            || string.Equals(stem, LegacyStemWithin(itemName, label, int.MaxValue), StringComparison.Ordinal);

    /// <summary>
    /// Builds the name a clip file gets when it is renamed to match its record (Rename and Rename file): the
    /// stem <see cref="BuildStem"/> gives now, the range the file's own name says (<see cref="ClipNamePattern.Range"/>; else the
    /// file's range in the record, as <see cref="BuildFileName"/> writes it), and the extension of the file's mode, without the
    /// <c> (2)</c> a taken name had (the rename numbers it again when the name is taken). The same rules as a new clip's name,
    /// so the same safety: Windows' invalid characters replaced, no trailing dots or spaces, each part at most 80 characters and
    /// <see cref="MaxNameBytes"/> UTF-8 bytes, and
    /// never a reserved device name (the range follows the stem).
    /// </summary>
    /// <param name="itemName">The video's display name, as the record stores it.</param>
    /// <param name="label">The record's name (<c>BookmarkNames.ClipFileLabel</c>: never its note).</param>
    /// <param name="currentFileName">The file's name now.</param>
    /// <param name="fileStartTicks">The file's range start in the record, for a name that doesn't say it.</param>
    /// <param name="fileEndTicks">The file's range end in the record.</param>
    /// <returns>The file name, or <c>null</c> when neither the name nor the record says the file's range.</returns>
    public static string? BuildRenamedFileName(string itemName, string? label, string currentFileName, long? fileStartTicks, long? fileEndTicks)
    {
        string start;
        string end;
        if (ClipNamePattern.Range(currentFileName) is { } range)
        {
            (start, end) = range;
        }
        else if (fileStartTicks is long s && fileEndTicks is long e)
        {
            (start, end) = (FormatTimestamp(s), FormatTimestamp(e));
        }
        else
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{BuildStem(itemName, label)} [{start}-{end}]{GetExtension(GetMode(currentFileName))}");
    }

    /// <summary>
    /// Builds a folder name for a user, falling back when the name has no usable characters.
    /// </summary>
    /// <param name="name">The user name.</param>
    /// <param name="fallback">Used when <paramref name="name"/> sanitizes to nothing.</param>
    /// <returns>The folder name.</returns>
    public static string BuildFolderName(string? name, string fallback) => BuildFolderName(name, fallback, MaxNameBytes);

    /// <summary>
    /// Gives the path of a user's own clip folder under a clip folder: <see cref="BuildFolderName(string?, string)"/>,
    /// unless a folder named from the user's name by characters only (without the byte limit) is there already. That
    /// folder is kept, so a long Cyrillic, Greek, Chinese or Japanese name doesn't get a second, shorter folder.
    /// </summary>
    /// <param name="root">The clip folder.</param>
    /// <param name="name">The user name.</param>
    /// <param name="fallback">Used when <paramref name="name"/> sanitizes to nothing.</param>
    /// <returns>The user's folder's full path.</returns>
    public static string UserFolder(string root, string? name, string fallback)
    {
        var folder = BuildFolderName(name, fallback);
        var byCharacters = BuildFolderName(name, fallback, int.MaxValue);
        return !string.Equals(folder, byCharacters, StringComparison.Ordinal) && Directory.Exists(Path.Combine(root, byCharacters))
            ? Path.Combine(root, byCharacters)
            : Path.Combine(root, folder);
    }

    private static string BuildFolderName(string? name, string fallback, int maxBytes)
    {
        var folder = Sanitize(name, MaxNameLength, maxBytes);
        if (folder.Length == 0)
        {
            return fallback;
        }

        return _reservedNames.Contains(folder, StringComparer.OrdinalIgnoreCase) ? folder + "_" : folder;
    }

    /// <summary>
    /// Formats a position as <c>hh.mm.ss</c>, which is safe in file names.
    /// </summary>
    /// <param name="ticks">The position.</param>
    /// <returns>The formatted position.</returns>
    public static string FormatTimestamp(long ticks)
    {
        var time = TimeSpan.FromTicks(Math.Max(0, ticks));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}.{time.Minutes:00}.{time.Seconds:00}");
    }

    /// <summary>
    /// Returns a path in <paramref name="directory"/> that isn't taken, adding <c> (2)</c>, <c> (3)</c>... to the name as needed.
    /// </summary>
    /// <param name="directory">The target directory.</param>
    /// <param name="fileName">The preferred file name.</param>
    /// <param name="isTaken">Whether a candidate path is already in use.</param>
    /// <returns>A free path.</returns>
    public static string MakeUnique(string directory, string fileName, Func<string, bool> isTaken)
    {
        ArgumentNullException.ThrowIfNull(isTaken);

        var path = Path.Combine(directory, fileName);
        if (!isTaken(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{stem} ({i}){extension}"));
            if (!isTaken(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{stem} ({Guid.NewGuid():N}){extension}"));
    }

    /// <summary>
    /// Replaces characters that aren't allowed in file names and tidies whitespace.
    /// </summary>
    /// <remarks>
    /// A lone surrogate (half of a character outside the Basic Multilingual Plane, such as an emoji) is
    /// dropped, and the cut to <paramref name="maxLength"/> never splits a character: it ends before the first character, with
    /// its combining marks, its emoji modifiers or the rest of its emoji sequence, that wouldn't fit whole (UAX #29's grapheme
    /// clusters, as .NET's <see cref="StringInfo"/> reads them). A cut that split a surrogate pair would leave a file name
    /// that ffmpeg and the JSON store write with U+FFFD in its place, so the clip's record would name a file that never
    /// existed.
    /// </remarks>
    /// <param name="value">The raw text.</param>
    /// <param name="maxLength">The maximum length of the result, in UTF-16 code units.</param>
    /// <returns>The sanitized text, possibly empty; never with a lone surrogate.</returns>
    public static string Sanitize(string? value, int maxLength) => Sanitize(value, maxLength, int.MaxValue);

    /// <summary>
    /// Replaces characters that aren't allowed in file names and tidies whitespace, as <see cref="Sanitize(string?, int)"/>
    /// does, and also keeps the result within <paramref name="maxBytes"/> UTF-8 bytes, cut on a character's boundary.
    /// </summary>
    /// <param name="value">The raw text.</param>
    /// <param name="maxLength">The maximum length of the result, in UTF-16 code units.</param>
    /// <param name="maxBytes">The maximum length of the result, in UTF-8 bytes.</param>
    /// <returns>The sanitized text, possibly empty; never with a lone surrogate.</returns>
    public static string Sanitize(string? value, int maxLength, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var lastWasSpace = false;
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsSurrogate(character))
            {
                // A pair is one character, kept whole; a lone half is none, and is dropped.
                if (char.IsHighSurrogate(character) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder.Append(character).Append(value[i + 1]);
                    lastWasSpace = false;
                    i++;
                }

                continue;
            }

            // "Title: Subtitle" reads better as "Title - Subtitle" than "Title_ Subtitle".
            var replacement = character switch
            {
                ':' => " -",
                _ when char.IsControl(character) || char.IsWhiteSpace(character) => " ",
                _ when Array.IndexOf(_invalidCharacters, character) >= 0 => "_",
                _ => null
            };

            if (replacement is null)
            {
                builder.Append(character);
                lastWasSpace = false;
                continue;
            }

            foreach (var replacementCharacter in replacement)
            {
                if (replacementCharacter == ' ')
                {
                    if (lastWasSpace)
                    {
                        continue;
                    }

                    lastWasSpace = true;
                }
                else
                {
                    lastWasSpace = false;
                }

                builder.Append(replacementCharacter);
            }
        }

        var result = builder.ToString().Trim();
        if (result.Length > maxLength || (maxBytes < int.MaxValue && Encoding.UTF8.GetByteCount(result) > maxBytes))
        {
            result = Cut(result, maxLength, maxBytes);
        }

        // Windows drops trailing dots and spaces from names, which would make the path we record wrong.
        return result.TrimEnd('.', ' ');
    }

    // The stems with each part cut to at most maxBytes UTF-8 bytes: MaxNameBytes, or int.MaxValue for the stems clip
    // files were given while names were cut by characters only, which IsStemOf still takes as named after their record.
    private static string StemWithin(string itemName, string? note, int maxBytes)
    {
        var name = ItemPart(itemName, maxBytes);
        var label = Sanitize(note, MaxNameLength, maxBytes);
        return label.Length > 0 ? label + " - " + name : name;
    }

    private static string LegacyStemWithin(string itemName, string? note, int maxBytes)
    {
        var name = ItemPart(itemName, maxBytes);
        var label = Sanitize(note, MaxNameLength, maxBytes);
        return label.Length > 0 ? name + " - " + label : name;
    }

    // The video's part of a stem: its name sanitized, or "Clip" when nothing is left.
    private static string ItemPart(string itemName, int maxBytes)
    {
        var name = Sanitize(itemName, MaxNameLength, maxBytes);
        return name.Length == 0 ? "Clip" : name;
    }

    // The longest start of the text, at most maxLength code units and maxBytes UTF-8 bytes, that ends on a character's
    // boundary (a grapheme cluster's): never half a surrogate pair, never a letter without its combining marks. A first
    // cluster longer than the limits (a letter with dozens of marks) is cut by code units, still never inside a surrogate
    // pair.
    private static string Cut(string text, int maxLength, int maxBytes)
    {
        var length = 0;
        var bytes = 0;
        while (length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, length);
            var nextBytes = Encoding.UTF8.GetByteCount(text.AsSpan(length, next));
            if (length + next > maxLength || bytes + nextBytes > maxBytes)
            {
                break;
            }

            length += next;
            bytes += nextBytes;
        }

        if (length == 0)
        {
            // maxBytes / 3 code units always fit in maxBytes (a code unit takes at most 3 bytes; a pair, 4 for two).
            length = Math.Min(Math.Min(maxLength, maxBytes / 3), text.Length);
            length = length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
        }

        return text[..length];
    }
}
