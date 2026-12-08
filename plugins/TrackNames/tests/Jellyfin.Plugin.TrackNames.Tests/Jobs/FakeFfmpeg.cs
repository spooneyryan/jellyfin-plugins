using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Files.Mp4;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// Jellyfin's ffmpeg and ffprobe, faked over <see cref="SyntheticMp4"/> files: ffprobe answers with the JSON the file
/// holds (its size filled in); ffmpeg's read (<c>-f null -</c>) ends with the statistics the real one prints, each
/// stream's frames as its packets and 100 bytes each; ffmpeg reads the copy's arguments as the real one does (<c>-map 0 -map -0:d</c>, <c>-metadata:s:a:N title=</c>,
/// <c>-disposition:a:N ±comment</c>, <c>-movflags +faststart</c>, <c>-brand</c>, <c>-n</c>) and writes the copy, with
/// the original's media data, reporting its progress. Its faults are set by the tests.
/// </summary>
internal sealed class FakeFfmpeg : IProbeRunner
{
    public const string FfmpegPath = "ffmpeg";

    public const string FfprobePath = "ffprobe";

    public List<(string Program, IReadOnlyList<string> Arguments)> Runs { get; } = [];

    /// <summary>Gets or sets ffmpeg's exit code for the copy (it writes half the copy first when not 0).</summary>
    public int ExitCode { get; set; }

    /// <summary>Gets or sets a value indicating whether ffmpeg's copy hangs until its time limit kills it.</summary>
    public bool Hangs { get; set; }

    /// <summary>Gets or sets a value indicating whether ffmpeg's copy stalls (no I/O) and is killed for it.</summary>
    public bool Stalls { get; set; }

    /// <summary>Gets or sets what ffmpeg does to the copy's model besides the arguments (a fault).</summary>
    public Action<JsonObject>? Spoil { get; set; }

    /// <summary>Gets or sets how many packets fewer ffmpeg reads of each stream of a copy.</summary>
    public int ShortPackets { get; set; }

    /// <summary>Gets or sets how many packets fewer than its frames ffmpeg reads of the original's first audio track (an
    /// edit list that trims it, or frames read together).</summary>
    public int TrimmedAudio { get; set; }

    /// <summary>Gets or sets a value indicating whether ffmpeg's read fails (no statistics).</summary>
    public bool ReadFails { get; set; }

    /// <summary>Gets or sets what runs when ffmpeg has read half a file (the file).</summary>
    public Action<string>? OnRead { get; set; }

    /// <summary>Gets or sets what runs when ffmpeg has written half the copy (the output's path).</summary>
    public Action<string>? MidCopy { get; set; }

    /// <summary>Gets or sets what runs when ffprobe is run (the file).</summary>
    public Action<string>? OnProbe { get; set; }

    public int Copies { get; private set; }

    public int Reads { get; private set; }

    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        => RunWatchedAsync(program, arguments, new ProcessWatch(timeout, null, null), cancellationToken);

    public async Task<ProbeRun> RunWatchedAsync(string program, IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Runs)
        {
            Runs.Add((program, arguments.ToList()));
        }

        if (Path.GetFileNameWithoutExtension(program) != "ffmpeg")
        {
            return Probe(arguments);
        }

        return arguments[^1] == "-" && arguments[^2] == "null"
            ? Read(arguments, watch)
            : await CopyAsync(arguments, watch, cancellationToken).ConfigureAwait(false);
    }

    private ProbeRun Probe(IReadOnlyList<string> arguments)
    {
        var path = arguments[^1];
        OnProbe?.Invoke(path);
        if (!File.Exists(path))
        {
            return new ProbeRun(1, string.Empty, false, path + ": No such file or directory");
        }

        var model = SyntheticMp4.Model(path);
        if (model is null)
        {
            return new ProbeRun(1, string.Empty, false, path + ": Invalid data found when processing input");
        }

        model["format"]!["size"] = new FileInfo(path).Length.ToString(CultureInfo.InvariantCulture);
        return new ProbeRun(0, model.ToJsonString(), false, null);
    }

    // ffmpeg's read of a file whole: the statistics at the end of its error output.
    private ProbeRun Read(IReadOnlyList<string> arguments, ProcessWatch watch)
    {
        Reads++;
        var path = arguments[arguments.ToList().IndexOf("-i") + 1];
        var model = File.Exists(path) ? SyntheticMp4.Model(path) : null;
        if (model is null || ReadFails)
        {
            var error = path + ": Invalid data found when processing input";
            return new ProbeRun(1, string.Empty, false, error, ErrorTail: error + "\n");
        }

        var length = new FileInfo(path).Length;
        watch.Progress?.Invoke(length / 2);
        OnRead?.Invoke(path);
        watch.Progress?.Invoke(length);
        var copy = model["copy"]?.GetValue<bool>() ?? false;
        var log = new System.Text.StringBuilder("[in#0/mov,mp4,m4a,3gp,3g2,mj2 @ 0000] Input file #0 (" + path + "):\n");
        long packetsTotal = 0, bytesTotal = 0;
        var firstAudio = true;
        foreach (var stream in model["streams"]!.AsArray())
        {
            var type = stream!["codec_type"]!.GetValue<string>();
            var packets = long.Parse(stream["nb_frames"]!.GetValue<string>(), CultureInfo.InvariantCulture);
            if (copy && type != "data")
            {
                packets -= ShortPackets;
            }
            else if (!copy && type == "audio" && firstAudio)
            {
                packets -= TrimmedAudio;
            }

            firstAudio &= type != "audio";
            var bytes = packets * 100;
            packetsTotal += packets;
            bytesTotal += bytes;
            log.Append(CultureInfo.InvariantCulture, $"[in#0/mov,mp4,m4a,3gp,3g2,mj2 @ 0000]   Input stream #0:{stream["index"]!.GetValue<int>()} ({type}): {packets} packets read ({bytes} bytes);\n");
        }

        log.Append(CultureInfo.InvariantCulture, $"[in#0/mov,mp4,m4a,3gp,3g2,mj2 @ 0000]   Total: {packetsTotal} packets ({bytesTotal} bytes) demuxed\n");
        return new ProbeRun(0, string.Empty, false, null, ErrorTail: log.ToString());
    }

    private async Task<ProbeRun> CopyAsync(IReadOnlyList<string> arguments, ProcessWatch watch, CancellationToken cancellationToken)
    {
        Copies++;
        var input = arguments[arguments.ToList().IndexOf("-i") + 1];
        var output = arguments[^1];
        if (arguments.Contains("-n") && File.Exists(output))
        {
            return new ProbeRun(1, string.Empty, false, "File '" + output + "' already exists. Exiting.");
        }

        if (Stalls)
        {
            await File.WriteAllBytesAsync(output, new byte[100], cancellationToken).ConfigureAwait(false);
            return new ProbeRun(-1, string.Empty, true, null, Stalled: true);
        }

        if (Hangs)
        {
            await File.WriteAllBytesAsync(output, new byte[100], cancellationToken).ConfigureAwait(false);
            return new ProbeRun(-1, string.Empty, true, null);
        }

        var model = SyntheticMp4.Model(input)!;
        var media = SyntheticMp4.Box(input, "mdat")!;
        var streams = model["streams"]!.AsArray().Where(s => s!["codec_type"]!.GetValue<string>() != "data").Select(s => s!.DeepClone()).ToList();
        var copyModel = new JsonObject
        {
            ["streams"] = new JsonArray(streams.Select((s, i) =>
            {
                s["index"] = i;
                return s;
            }).ToArray()),
            ["chapters"] = model["chapters"]!.DeepClone(),
            ["format"] = model["format"]!.DeepClone(),
            ["copy"] = true
        };

        // The chapters' own text track, made again by the muxer.
        if (copyModel["chapters"]!.AsArray().Count > 0)
        {
            copyModel["streams"]!.AsArray().Add(SyntheticMp4.Stream(streams.Count, "data", null, "text", new JsonObject { ["handler_name"] = "SubtitleHandler" }, 2));
        }

        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i].StartsWith("-metadata:s:", StringComparison.Ordinal))
            {
                var stream = Find(copyModel, arguments[i]["-metadata:s:".Length..]);
                var (key, value) = (arguments[i + 1].Split('=', 2)[0], arguments[i + 1].Split('=', 2)[1]);
                var tags = stream["tags"]!.AsObject();
                if (value.Length == 0)
                {
                    tags.Remove(key);
                }
                else
                {
                    tags[key] = value;
                }
            }
            else if (arguments[i].StartsWith("-disposition:", StringComparison.Ordinal))
            {
                var stream = Find(copyModel, arguments[i]["-disposition:".Length..]);
                var flag = arguments[i + 1];
                stream["disposition"]!["comment"] = flag == "+comment" ? 1 : flag == "-comment" ? 0 : throw new InvalidOperationException(flag);
            }
        }

        var brand = arguments.ToList().IndexOf("-brand") is >= 0 and var b ? arguments[b + 1] : "isom";
        var fastStart = arguments.Contains("+faststart");
        Spoil?.Invoke(copyModel);
        watch.Progress?.Invoke(media.Length);
        await File.WriteAllBytesAsync(output, new byte[media.Length / 2], cancellationToken).ConfigureAwait(false);
        MidCopy?.Invoke(output);
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (ExitCode != 0)
        {
            return new ProbeRun(ExitCode, string.Empty, false, "Error writing trailer of " + output + ": No space left on device");
        }

        SyntheticMp4.Write(output, copyModel, media: media, fastStart: fastStart, brand: brand);
        watch.Progress?.Invoke(media.Length * 2L);
        return new ProbeRun(0, string.Empty, false, null);
    }

    // The stream an output specifier ("a:1") names: the kept streams of that type, in order.
    private static JsonObject Find(JsonObject model, string specifier)
    {
        var type = specifier[0] switch
        {
            'v' => "video",
            'a' => "audio",
            's' => "subtitle",
            _ => throw new InvalidOperationException(specifier)
        };
        var n = int.Parse(specifier[2..], CultureInfo.InvariantCulture);
        return model["streams"]!.AsArray().Where(s => s!["codec_type"]!.GetValue<string>() == type).ElementAt(n)!.AsObject();
    }
}
