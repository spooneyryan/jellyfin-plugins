using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// The real MKVToolNix and ffmpeg for the integration tests: MKVToolNix from <c>TR_MKVTOOLNIX</c> or where it installs
/// itself, ffmpeg and ffprobe from <c>TR_FFMPEG_DIR</c> or Jellyfin's folder. A test skips when one is missing. Every
/// file they write is the test's own, made in its temporary folder.
/// </summary>
internal static class RealTools
{
    private static readonly Lazy<string?> MkvToolNixFolder = new(FindMkvToolNix);
    private static readonly Lazy<string?> FfmpegFolder = new(FindFfmpeg);

    public static string MkvToolNix => MkvToolNixFolder.Value!;

    public static string Ffmpeg => Path.Combine(FfmpegFolder.Value!, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

    public static string Ffprobe => Path.Combine(FfmpegFolder.Value!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    /// <summary>
    /// Skips the test when MKVToolNix or ffmpeg isn't there.
    /// </summary>
    public static void SkipUnlessThere()
    {
        Assert.SkipWhen(MkvToolNixFolder.Value is null, "MKVToolNix isn't installed (or set TR_MKVTOOLNIX to its folder).");
        Assert.SkipWhen(FfmpegFolder.Value is null, "ffmpeg isn't there (set TR_FFMPEG_DIR to the folder with ffmpeg and ffprobe).");
    }

    /// <summary>
    /// Skips the test when ffmpeg isn't there (the MP4 writer needs nothing else).
    /// </summary>
    public static void SkipUnlessFfmpeg()
        => Assert.SkipWhen(FfmpegFolder.Value is null, "ffmpeg isn't there (set TR_FFMPEG_DIR to the folder with ffmpeg and ffprobe).");

    /// <summary>
    /// Makes an MP4 (or M4V, with the M4V brand) with ffmpeg, as a film's: H.264 video, two AAC tracks (English, the second named "ENG -
    /// DOLBY" and not default), an English mov_text subtitle named "English", two chapters, a cover, and global tags
    /// (title, comment); the index first when asked, a timecode track when asked. <paramref name="big"/> makes about
    /// 100 MB (a minute of 720p at a high quality).
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="name">The file's name.</param>
    /// <param name="fastStart">Whether the index comes first.</param>
    /// <param name="timecode">Whether a timecode track is written.</param>
    /// <param name="big">Whether it is about 100 MB.</param>
    /// <param name="seconds">How long, when not big.</param>
    /// <returns>The file.</returns>
    public static string MakeMp4(string folder, string name = "film.mp4", bool fastStart = false, bool timecode = false, bool big = false, int seconds = 4)
    {
        Directory.CreateDirectory(folder);
        var srt = Path.Combine(folder, "subs.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n");
        var meta = Path.Combine(folder, "meta.txt");
        File.WriteAllText(meta, ";FFMETADATA1\ntitle=Gladiator\ncomment=A test film\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1000\ntitle=Opening\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=1000\nEND=2000\ntitle=Battle\n");
        var cover = Path.Combine(folder, "cover.jpg");
        Run(Ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=red:size=64x64", "-frames:v", "1", cover);
        var path = Path.Combine(folder, name);
        var d = (big ? 60 : seconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", (big ? "testsrc2=size=1280x720:rate=30" : "testsrc=size=320x240:rate=25") + ":duration=" + d,
            "-f", "lavfi", "-i", "sine=frequency=440:duration=" + d,
            "-f", "lavfi", "-i", "sine=frequency=660:duration=" + d,
            "-i", srt, "-i", meta, "-i", cover,
            "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-map", "5", "-map_metadata", "4", "-map_chapters", "4"
        };
        arguments.AddRange(big ? ["-c:v:0", "mpeg4", "-q:v:0", "1"] : ["-c:v:0", "libx264", "-preset", "ultrafast"]);
        arguments.AddRange(
        [
            "-c:v:1", "mjpeg", "-disposition:v:1", "attached_pic",
            "-c:a", "aac", "-b:a", "128k", "-c:s", "mov_text",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=ENG - DOLBY",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English",
            "-disposition:a:0", "default", "-disposition:a:1", "0"
        ]);
        if (fastStart)
        {
            arguments.AddRange(["-movflags", "+faststart"]);
        }

        if (timecode)
        {
            arguments.AddRange(["-timecode", "01:00:00:00", "-write_tmcd", "1"]);
        }

        // An M4V as HandBrake writes one: the MP4 muxer (with the track names) and the M4V brand.
        if (name.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase))
        {
            arguments.AddRange(["-f", "mp4", "-brand", "M4V "]);
        }

        arguments.Add(path);
        Run(Ffmpeg, [.. arguments]);
        return path;
    }

    /// <summary>
    /// Reads an MP4 with the real ffprobe.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>ffprobe's JSON.</returns>
    public static System.Text.Json.Nodes.JsonObject ProbeMp4(string path)
        => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(Run(Ffprobe, [.. global::Jellyfin.Plugin.TrackNames.Files.Mp4.Mp4Probe.Arguments(path)]))!;

    /// <summary>
    /// Runs a program and fails the test when it doesn't end well.
    /// </summary>
    /// <param name="program">The program.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <returns>Its output.</returns>
    public static string Run(string program, params string[] arguments)
    {
        var run = new ProbeRunner().RunAsync(program, arguments, TimeSpan.FromMinutes(2), CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(run.ExitCode is 0 or 1, Path.GetFileName(program) + " failed (" + run.ExitCode + "): " + run.Error + run.Output);
        return run.Output;
    }

    /// <summary>
    /// Makes an MKV with ffmpeg: four seconds of video, two AC-3 audio tracks (English, the second named "ENG - DOLBY"),
    /// and a subtitle track.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <param name="seconds">How long.</param>
    /// <returns>The file.</returns>
    public static string MakeWithFfmpeg(string folder, int seconds = 4)
    {
        Directory.CreateDirectory(folder);
        var srt = Path.Combine(folder, "subs.srt");
        File.WriteAllText(srt, "1\n00:00:00,500 --> 00:00:02,000\nHello\n");
        var path = Path.Combine(folder, "ffmpeg-made.mkv");
        var d = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Run(
            Ffmpeg,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=" + d,
            "-f", "lavfi", "-i", "sine=frequency=440:duration=" + d,
            "-f", "lavfi", "-i", "sine=frequency=660:duration=" + d,
            "-i", srt,
            "-map", "0", "-map", "1", "-map", "2", "-map", "3",
            "-c:v", "mpeg4", "-q:v", "5", "-c:a", "ac3", "-b:a", "128k", "-ac", "2", "-c:s", "srt",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=ENG - DOLBY",
            path);
        return path;
    }

    /// <summary>
    /// Makes a larger MKV with ffmpeg (about 10 MB: 20 seconds of 640x360 video at a high quality, two AC-3 tracks, the
    /// second named "ENG - DOLBY"), larger than the backup's least tail (<see cref="MkvBackup.MinTail"/>), so the
    /// backup is a head and a tail with clusters between, as for a real film.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The file.</returns>
    public static string MakeLarge(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "large.mkv");
        Run(
            Ffmpeg,
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25:duration=20",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=20",
            "-f", "lavfi", "-i", "sine=frequency=660:duration=20",
            "-map", "0", "-map", "1", "-map", "2",
            "-c:v", "mpeg4", "-q:v", "2", "-c:a", "ac3", "-b:a", "192k", "-ac", "2",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=eng", "-metadata:s:a:1", "title=ENG - DOLBY",
            path);
        return path;
    }

    /// <summary>
    /// Makes an MKV with mkvmerge from an ffmpeg-made one, with a cover attached.
    /// </summary>
    /// <param name="folder">The folder.</param>
    /// <returns>The file.</returns>
    public static string MakeWithMkvmerge(string folder)
    {
        var source = MakeWithFfmpeg(Path.Combine(folder, "source"));
        var cover = Path.Combine(folder, "cover.jpg");
        Run(Ffmpeg, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=red:size=64x64", "-frames:v", "1", cover);
        var path = Path.Combine(folder, "mkvmerge-made.mkv");
        Run(MkvTools.Program(MkvToolNix, "mkvmerge"), "--ui-language", "en", "-q", "-o", path, source, "--attachment-mime-type", "image/jpeg", "--attachment-name", "cover.jpg", "--attach-file", cover);
        return path;
    }

    /// <summary>
    /// Gives a file's audio track a TITLE tag (a track tag, as some tools write).
    /// </summary>
    /// <param name="path">The file (the test's own).</param>
    /// <param name="audioPosition">The audio track.</param>
    /// <param name="title">The tag's value.</param>
    public static void AddTitleTag(string path, int audioPosition, string title)
    {
        var xml = Path.Combine(Path.GetDirectoryName(path)!, "tag.xml");
        File.WriteAllText(xml, "<?xml version=\"1.0\"?>\n<Tags><Tag><Targets/><Simple><Name>TITLE</Name><String>" + title + "</String></Simple></Tag></Tags>\n");
        Run(MkvTools.Program(MkvToolNix, "mkvpropedit"), path, "--tags", "track:a" + audioPosition.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + xml);
    }

    /// <summary>
    /// Reads a file as Jellyfin stores its streams: through ffprobe, the attached pictures as embedded images, the
    /// attachments left out.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The rows.</returns>
    public static MediaStream[] Rows(string path)
    {
        var streams = ProbedStreams.Parse(Run(Ffprobe, [.. ProbedStreams.Arguments(path)]))!;
        var rows = new List<MediaStream>();
        foreach (var s in streams.Streams)
        {
            var type = s.CodecType switch
            {
                "video" when s.AttachedPicture => MediaStreamType.EmbeddedImage,
                "video" => MediaStreamType.Video,
                "audio" => MediaStreamType.Audio,
                "subtitle" => MediaStreamType.Subtitle,
                _ => (MediaStreamType?)null
            };
            if (type is null)
            {
                continue;
            }

            rows.Add(new MediaStream
            {
                Type = type.Value,
                Index = s.Index,
                Codec = s.CodecName,
                Channels = s.Channels,
                Title = s.Title,
                Language = s.Tags.FirstOrDefault(t => string.Equals(t.Key, "language", StringComparison.OrdinalIgnoreCase)).Value
            });
        }

        return rows.ToArray();
    }

    /// <summary>
    /// Reads a file's tracks with the real mkvmerge.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <returns>The tracks.</returns>
    public static MkvTrackList Identify(string path)
        => MkvTrackList.Parse(OperatingSystem.IsWindows()
            ? Run(MkvTools.Program(MkvToolNix, "mkvmerge"), "--ui-language", "en", "-J", path)
            : Run(MkvTools.Program(MkvToolNix, "mkvmerge"), "-J", path))!;

    private static string? FindMkvToolNix()
    {
        var set = Environment.GetEnvironmentVariable("TR_MKVTOOLNIX");
        var folders = string.IsNullOrWhiteSpace(set) ? MkvToolNixLocator.DefaultFolders() : [set];
        return folders.FirstOrDefault(f => File.Exists(MkvTools.Program(f, "mkvpropedit")) && File.Exists(MkvTools.Program(f, "mkvmerge")));
    }

    private static string? FindFfmpeg()
    {
        var set = Environment.GetEnvironmentVariable("TR_FFMPEG_DIR");
        string[] folders = !string.IsNullOrWhiteSpace(set)
            ? [set]
            : OperatingSystem.IsWindows() ? [@"C:\ProgramData\Jellyfin\Server"] : ["/usr/lib/jellyfin-ffmpeg", "/usr/bin"];
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        return folders.FirstOrDefault(f => File.Exists(Path.Combine(f, name)) && File.Exists(Path.Combine(f, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")));
    }
}
