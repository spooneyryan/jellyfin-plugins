using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.TrackNames.Candidates;
using Jellyfin.Plugin.TrackNames.Tests.Files;

namespace Jellyfin.Plugin.TrackNames.Tests.Jobs;

/// <summary>
/// MKVToolNix and ffprobe, faked over a model of one file's tracks: <c>mkvmerge -J</c> and ffprobe answer from the
/// model, mkvpropedit changes the model (and a few bytes of the file's head and end, as the real one does) and answers
/// with <see cref="ExitCode"/>.
/// </summary>
internal sealed class FakeMkvToolNix : IProbeRunner
{
    public List<FakeTrack> Tracks { get; } = Gladiator();

    public List<(string Program, IReadOnlyList<string> Arguments)> Runs { get; } = [];

    /// <summary>Gets or sets each file's own tracks, when the files differ; by default every file has <see cref="Tracks"/>.</summary>
    public Func<string, List<FakeTrack>>? PerFile { get; set; }

    /// <summary>Gets or sets mkvpropedit's exit code.</summary>
    public int ExitCode { get; set; }

    /// <summary>Gets or sets a value indicating whether mkvpropedit times out (is killed) after it scribbled.</summary>
    public bool TimesOut { get; set; }

    /// <summary>Gets or sets a value indicating whether mkvpropedit changes the bytes but not the names.</summary>
    public bool WritesNothing { get; set; }

    /// <summary>Gets or sets a value indicating whether mkvmerge reads the file with an error after a write.</summary>
    public bool BreaksAfterWrite { get; set; }

    /// <summary>Gets or sets what runs when mkvpropedit is run, before it changes anything.</summary>
    public Action<string>? OnWrite { get; set; }

    /// <summary>Gets or sets what runs when ffprobe is run.</summary>
    public Action? OnProbe { get; set; }

    public int Writes { get; private set; }

    public bool Broken { get; set; }

    public FakeTrack Audio(int position) => Tracks.Where(t => t.Type == "audio").ElementAt(position - 1);

    public Task<ProbeRun> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Runs)
        {
            Runs.Add((program, arguments));
        }

        var name = Path.GetFileNameWithoutExtension(program);
        if (arguments.Contains("--version"))
        {
            return Task.FromResult(new ProbeRun(0, FakeVersionRunner.Answer, false, null));
        }

        return Task.FromResult(name switch
        {
            "mkvmerge" => new ProbeRun(0, Identify(Model(arguments[^1])), false, null),
            "mkvpropedit" => Edit(arguments),
            _ => Probed(Model(arguments[^1]))
        });
    }

    private string Identify(List<FakeTrack> model)
    {
        var list = new JsonArray();
        for (var i = 0; i < model.Count; i++)
        {
            var t = model[i];
            var properties = new JsonObject
            {
                ["codec_id"] = t.CodecId,
                ["uid"] = JsonValue.Create(ulong.Parse(t.Uid, System.Globalization.CultureInfo.InvariantCulture)),
                ["language"] = t.Language ?? "und",
            };
            if (t.Name is not null)
            {
                properties["track_name"] = t.Name;
            }

            if (t.Channels is { } channels)
            {
                properties["audio_channels"] = channels;
            }

            if (t.Flag is { } flag)
            {
                properties["flag_commentary"] = flag;
            }

            if (t.TagTitle is not null)
            {
                properties["tag_title"] = t.TagTitle;
            }

            list.Add(new JsonObject { ["id"] = i, ["type"] = t.Type, ["codec"] = t.Codec, ["properties"] = properties });
        }

        var root = new JsonObject
        {
            ["container"] = new JsonObject { ["recognized"] = true, ["supported"] = true, ["type"] = "Matroska" },
            ["errors"] = Broken ? new JsonArray("The file is damaged.") : new JsonArray(),
            ["tracks"] = list
        };
        return root.ToJsonString();
    }

    public static List<FakeTrack> Gladiator() =>
    [
        new() { Type = "video", Uid = "1001", CodecId = "V_MPEG4/ISO/AVC", Codec = "AVC/H.264", FfCodec = "h264" },
        new() { Type = "audio", Uid = "2002", CodecId = "A_TRUEHD", Codec = "TrueHD", FfCodec = "truehd", Channels = 8, Language = "eng" },
        new() { Type = "audio", Uid = "3003", CodecId = "A_AC3", Codec = "AC-3", FfCodec = "ac3", Channels = 2, Language = "eng", Name = "ENG - DOLBY" },
        new() { Type = "audio", Uid = "4004", CodecId = "A_AC3", Codec = "AC-3", FfCodec = "ac3", Channels = 2, Language = "eng", Name = "ENG - DOLBY" },
        new() { Type = "subtitles", Uid = "5005", CodecId = "S_TEXT/UTF8", Codec = "SubRip/SRT", FfCodec = "subrip" },
    ];

    private List<FakeTrack> Model(string path) => PerFile?.Invoke(path) ?? Tracks;

    private ProbeRun Probed(List<FakeTrack> tracks)
    {
        OnProbe?.Invoke();
        return new ProbeRun(0, Probe(tracks), false, null);
    }

    private static string Probe(List<FakeTrack> model)
    {
        var streams = new JsonArray();
        for (var i = 0; i < model.Count; i++)
        {
            var t = model[i];
            var tags = new JsonObject { ["language"] = t.Language ?? "und" };
            if ((t.TagTitle ?? t.Name) is { } title)
            {
                tags[t.TagTitle is null ? "title" : "TITLE"] = title;
            }

            var stream = new JsonObject
            {
                ["index"] = i,
                ["codec_name"] = t.FfCodec,
                ["codec_type"] = t.Type == "subtitles" ? "subtitle" : t.Type,
                ["tags"] = tags,
                ["disposition"] = new JsonObject { ["comment"] = t.Flag == true ? 1 : 0, ["attached_pic"] = 0 }
            };
            if (t.Channels is { } channels)
            {
                stream["channels"] = channels;
            }

            streams.Add(stream);
        }

        return new JsonObject { ["streams"] = streams }.ToJsonString();
    }

    private ProbeRun Edit(IReadOnlyList<string> arguments)
    {
        var path = arguments[0];
        OnWrite?.Invoke(path);
        Writes++;

        // As mkvpropedit does: the track headers rewritten in the head, and the file a little longer.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            file.Position = 200;
            file.Write(new byte[] { 0xEC, 0x80, 0x99, 0x98, 0x97 });
            file.Position = file.Length;
            file.Write(new byte[530]);
        }

        if (BreaksAfterWrite)
        {
            Broken = true;
        }

        if (TimesOut)
        {
            return new ProbeRun(-1, string.Empty, true, null);
        }

        if (ExitCode >= 2 || WritesNothing)
        {
            return new ProbeRun(ExitCode, ExitCode >= 2 ? "#GUI#error The file couldn't be written." : string.Empty, false, null);
        }

        FakeTrack? track = null;
        for (var i = 1; i < arguments.Count; i++)
        {
            switch (arguments[i])
            {
                case "--edit":
                    var uid = arguments[++i]["track:=".Length..];
                    track = Model(path).Single(t => t.Uid == uid);
                    break;
                case "--set" when arguments[i + 1].StartsWith("name=", StringComparison.Ordinal):
                    track!.Name = arguments[++i]["name=".Length..];
                    break;
                case "--set" when arguments[i + 1].StartsWith("flag-commentary=", StringComparison.Ordinal):
                    track!.Flag = arguments[++i].EndsWith('1');
                    break;
                case "--delete" when arguments[i + 1] == "name":
                    track!.Name = null;
                    i++;
                    break;
                case "--delete" when arguments[i + 1] == "flag-commentary":
                    track!.Flag = null;
                    i++;
                    break;
                default:
                    break;
            }
        }

        return new ProbeRun(ExitCode, "The changes are written to the file.", false, null);
    }

    internal sealed class FakeTrack
    {
        public required string Type { get; init; }

        public required string Uid { get; set; }

        public string? CodecId { get; init; }

        public string? Codec { get; init; }

        public string? FfCodec { get; init; }

        public int? Channels { get; set; }

        public string? Language { get; init; }

        public string? Name { get; set; }

        public bool? Flag { get; set; }

        public string? TagTitle { get; set; }
    }
}
