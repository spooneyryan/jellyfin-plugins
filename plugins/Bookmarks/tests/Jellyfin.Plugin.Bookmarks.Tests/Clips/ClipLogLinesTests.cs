using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Bookmarks.Clips;
using Jellyfin.Plugin.Kit.TestSupport.Logging;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Clips;

/// <summary>
/// The log lines an admin reads about ffmpeg runs and clip folders: every run has a start and an end line with the job's id,
/// its exit code and how long it took; a Warning about a clip folder says why, without the folder's path or anything under
/// it; ffmpeg's Debug command line can be pasted back into a shell.
/// </summary>
public sealed class ClipLogLinesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheWordsOfALogLine_AreWrittenAsWords_NotAsQuotedValues()
    {
        // Jellyfin's Serilog writes a string value in quotes ("Refused a \"clip of bookmark\" …"); the words of a line
        // ({Job}, the job's kind, and {Operation}, what was done to a clip file) take :l, which writes them as they are.
        var clips = Path.Combine(Jellyfin.Plugin.Kit.TestSupport.PluginIdentity.PluginIdentityChecks.FindRepositoryRoot(), "plugins", "Bookmarks", "Jellyfin.Plugin.Bookmarks", "Clips");
        var templates = Directory.GetFiles(clips, "*.cs")
            .SelectMany(f => File.ReadAllLines(f).Select(line => (File: Path.GetFileName(f), Line: line)))
            .Where(l => l.Line.Contains("Log", StringComparison.Ordinal) || l.Line.TrimStart().StartsWith('"'))
            .ToList();

        Assert.Contains(templates, l => l.Line.Contains("{Job:l}", StringComparison.Ordinal));
        Assert.Contains(templates, l => l.Line.Contains("{Operation:l}", StringComparison.Ordinal));
        Assert.DoesNotContain(templates, l => l.Line.Contains("{Job}", StringComparison.Ordinal) || l.Line.Contains("{Operation}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnFfmpegRun_HasAStartAndAnEndLine_WithTheJobsIdAndExitCode()
    {
        var logger = new ListLogger();
        var id = Guid.NewGuid();
        var runner = new Mock<IFfmpegRunner>();

        await runner.Object.RunAsync(logger, FfmpegRunLog.Clip, id, "ffmpeg", [], TimeSpan.FromSeconds(30), null, Ct);

        var lines = logger.At(LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Equal($"ffmpeg started for the clip of bookmark {id}", lines[0]);
        Assert.Equal($"ffmpeg finished the clip of bookmark {id} with exit code 0 after 00:00:00", lines[1]);
    }

    [Fact]
    public async Task AFailedOrStoppedFfmpegRun_SaysSo_WithFfmpegsExitCode()
    {
        var logger = new ListLogger();
        var id = Guid.NewGuid();
        var runner = new Mock<IFfmpegRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ClipExtractionException("ffmpeg failed with exit code 8.") { ExitCode = 8 });

        await Assert.ThrowsAsync<ClipExtractionException>(() => runner.Object.RunAsync(logger, FfmpegRunLog.PlaylistExport, id, "ffmpeg", [], TimeSpan.Zero, null, Ct));
        runner.Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<IProgress<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.Object.RunAsync(logger, FfmpegRunLog.PlaylistExport, id, "ffmpeg", [], TimeSpan.Zero, null, Ct));

        var lines = logger.At(LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Equal($"ffmpeg failed for the playlist export {id} with exit code 8 after 00:00:00", lines[1]);
        Assert.Equal($"ffmpeg was stopped for the playlist export {id} after 00:00:00", lines[3]);
    }

    [Fact]
    public void AClipFolderError_SaysWhy_WithoutTheFolderOrAnythingUnderIt()
    {
        var root = Path.Combine(Path.GetTempPath(), "clips");
        var perUser = Path.Combine(root, "alice", "Bank job - Heat (1995).mp4");
        var error = new UnauthorizedAccessException($"Access to the path '{perUser}' is denied.");

        var described = ClipFiles.DescribeFolderError(error, root);

        Assert.Equal("UnauthorizedAccessException: Access to the path '<clip folder>' is denied.", described);
        Assert.Equal("IOException: The file '<clip file>' is in use.", ClipFiles.DescribeFileError(new IOException($"The file '{perUser}' is in use."), perUser));
        Assert.Equal("IOException: Could not find '<clip folder>'.", ClipFiles.DescribeFileError(new IOException($"Could not find '{Path.ChangeExtension(perUser, null)}-poster.jpg'."), perUser));
    }

    [Fact]
    public void FfmpegsCommandLine_InTheDebugLine_QuotesWhatAShellWouldSplit()
        => Assert.Equal(
            "-ss 10 -i \"C:\\Media\\Heat (1995).mkv\" -metadata \"title=Say \\\"hi\\\"\" \"\" out.mkv",
            FfmpegRunner.QuoteForLog(["-ss", "10", "-i", @"C:\Media\Heat (1995).mkv", "-metadata", "title=Say \"hi\"", string.Empty, "out.mkv"]));
}
