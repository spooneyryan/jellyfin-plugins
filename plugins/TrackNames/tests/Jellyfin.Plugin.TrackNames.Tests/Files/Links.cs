using System;
using System.Diagnostics;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Files;

/// <summary>
/// Real links for the file checks' tests, made with cmd.exe's <c>mklink</c> (no administrator needed for a junction or
/// a hard link) or <c>ln</c> elsewhere.
/// </summary>
internal static class Links
{
    /// <summary>
    /// Makes a junction (a symbolic link to a folder elsewhere).
    /// </summary>
    /// <param name="link">The junction's path.</param>
    /// <param name="target">The folder it points at.</param>
    public static void Junction(string link, string target)
        => Run(OperatingSystem.IsWindows() ? ("cmd.exe", ["/c", "mklink", "/J", link, target]) : ("ln", ["-s", target, link]));

    /// <summary>
    /// Makes a hard link: another name of a file's data.
    /// </summary>
    /// <param name="link">The new name.</param>
    /// <param name="target">The file.</param>
    public static void Hard(string link, string target)
        => Run(OperatingSystem.IsWindows() ? ("cmd.exe", ["/c", "mklink", "/H", link, target]) : ("ln", [target, link]));

    private static void Run((string Program, string[] Arguments) command)
    {
        using var process = Process.Start(new ProcessStartInfo(command.Program, command.Arguments) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
