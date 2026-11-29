using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// Log helpers for clip files. The files themselves are deleted and moved only by <see cref="ClipFileOps"/>.
/// </summary>
/// <remarks>
/// A clip file's name holds its bookmark's name, or note (<see cref="ClipFileNaming.BuildFileName"/>), and names and notes
/// are never logged at Information or above (the kit's privacy rule): a line at those levels names a clip file only as
/// <see cref="LogPlaceholder"/> (<see cref="RedactForLog"/>), and the path goes to a Debug line of its own.
/// </remarks>
internal static class ClipFiles
{
    /// <summary>
    /// What a clip file's path or name becomes in a log line at Information or above.
    /// </summary>
    public const string LogPlaceholder = "<clip file>";

    /// <summary>
    /// What a clip folder's path, and anything under it, becomes in a Warning (<see cref="DescribeFolderError"/>).
    /// </summary>
    public const string FolderPlaceholder = "<clip folder>";

    /// <summary>
    /// Replaces clip files' paths and names in a message (an exception's, or ffmpeg's error output) with
    /// <see cref="LogPlaceholder"/>, for a log line at Information or above. Case is ignored, as on Windows. The paths are
    /// replaced in the order given, each whole path before its file name, so a file whose path starts with an earlier one
    /// (the temporary <c>&lt;output&gt;.partial</c> after the output) reads <c>&lt;clip file&gt;.partial</c>.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="paths">The clip files; <c>null</c> or empty entries are skipped.</param>
    /// <returns>The message without the clip files' paths and names.</returns>
    public static string RedactForLog(string message, params string?[] paths)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            message = message.Replace(path, LogPlaceholder, StringComparison.OrdinalIgnoreCase);
            var fileName = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(fileName))
            {
                message = message.Replace(fileName, LogPlaceholder, StringComparison.OrdinalIgnoreCase);
            }
        }

        return message;
    }

    /// <summary>
    /// Describes a failure in a clip folder for a Warning: the exception's type and its message, with the folder and
    /// anything under it (a per-user folder holds the user's name, a file the bookmark's) read as
    /// <see cref="FolderPlaceholder"/>. The line names the folder by its <see cref="ClipRootPaths.RootId"/>.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="folder">The clip folder.</param>
    /// <returns>The description.</returns>
    public static string DescribeFolderError(Exception exception, string? folder)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var message = exception.Message;
        if (!string.IsNullOrEmpty(folder))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(folder);
            message = Regex.Replace(message, Regex.Escape(trimmed) + "[^'\"]*", FolderPlaceholder, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return exception.GetType().Name + ": " + message;
    }

    /// <summary>
    /// Describes a failure with clip files (or their artwork) for a Warning: the exception's type and its message, the
    /// files' paths and names read as <see cref="LogPlaceholder"/> (<see cref="RedactForLog"/>) and anything else in
    /// their folders as <see cref="FolderPlaceholder"/>.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <param name="paths">The files.</param>
    /// <returns>The description.</returns>
    public static string DescribeFileError(Exception exception, params string?[] paths)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(paths);
        var message = RedactForLog(exception.Message, paths);
        foreach (var path in paths)
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
            {
                message = Regex.Replace(message, Regex.Escape(Path.TrimEndingDirectorySeparator(folder)) + "[^'\"]*", FolderPlaceholder, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
        }

        return exception.GetType().Name + ": " + message;
    }
}
