using System;
using System.Diagnostics;
using Jellyfin.Plugin.TrackNames.Candidates;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Candidates;

/// <summary>
/// The programs Track Names runs are put in its job object on Windows, so they end with the server (the kill run of
/// <c>Mp4KillHostTests</c> shows they do); elsewhere nothing is done.
/// </summary>
public sealed class ChildProcessesTests
{
    [Fact]
    public void AStartedProgram_IsBoundToTheServer_OnWindows()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 30 127.0.0.1")
            : new ProcessStartInfo("sleep", "30");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start)!;
        try
        {
            Assert.Equal(OperatingSystem.IsWindows(), ChildProcesses.Bind(process));
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }
}
