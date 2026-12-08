using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TrackNames.Files.Mkv;
using Jellyfin.Plugin.TrackNames.Tracks;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.TrackNames.Files.Mp4;

/// <summary>
/// The MP4 writer's rules (spike TR-S4): which files are refused before anything is copied (from the headers, then from
/// a read of every packet), whether the file's tracks are the ones Jellyfin stored, and whether the copy is the original
/// with only the asked changes, from the headers of both and then from every packet of both, before the copy is swapped
/// in.
/// </summary>
internal static partial class Mp4Check
{
    /// <summary>The file has a data track the copy would drop (a timecode track, say).</summary>
    public const string DataTrack = "DataTrack";

    /// <summary>ffprobe doesn't read the file as an MP4 (an MPEG transport stream named .mp4, say): a copy would change
    /// its format.</summary>
    public const string NotMp4 = "NotMp4";

    /// <summary>The file isn't laid out as a plain MP4 the copy keeps as it is (fragmented, no index).</summary>
    public const string Layout = "Mp4Layout";

    /// <summary>The file is encrypted (CENC or other DRM: <c>encv</c>, <c>sinf</c>, <c>tenc</c>, <c>pssh</c>, …): a copy
    /// would declare its encrypted samples clear.</summary>
    public const string Encrypted = "Encrypted";

    /// <summary>The file has boxes a copy made by ffmpeg isn't known to keep (XMP, Windows' tags, iTunes items ffmpeg
    /// doesn't write, …).</summary>
    public const string NotKept = "Mp4NotKept";

    /// <summary>A stream ffmpeg can't name or copy as it is (an unknown or encrypted codec).</summary>
    public const string UnsupportedStream = "UnsupportedStream";

    /// <summary>ffmpeg reads a track's samples other than its index lists them (samples outside its edit list, or
    /// several stored together), so a copy would store them differently.</summary>
    public const string SampleLayout = "Mp4SampleLayout";

    /// <summary>The file's tracks aren't the ones Jellyfin stored.</summary>
    public const string TracksDiffer = MkvTrackMatch.TracksDiffer;

    /// <summary>How far the copy's durations may be from the original's, in seconds: the original's trimmed last packet
    /// comes back whole (+16 ms in TR-S4).</summary>
    public const double DurationTolerance = 0.1;

    /// <summary>How far a stream's start may move, in seconds (an edit list's start is kept to the millisecond).</summary>
    public const double StartTolerance = 0.01;

    /// <summary>How far a chapter's start may move, in seconds.</summary>
    public const double ChapterTolerance = 0.01;

    /// <summary>How far the copy's size may be from the original's, as a share (the index is rewritten).</summary>
    public const double SizeTolerance = 0.01;

    // The iTunes items ffmpeg 8.1's MP4 muxer writes (mov_write_ilst_tag), so a copy keeps: every other item is lost.
    private static readonly HashSet<string> WrittenItems = new(StringComparer.Ordinal)
    {
        "\u00a9nam", "\u00a9ART", "aART", "\u00a9wrt", "\u00a9alb", "\u00a9day", "\u00a9too", "\u00a9cmt", "\u00a9gen", "cprt", "\u00a9grp",
        "\u00a9lyr", "desc", "ldes", "tvsh", "tven", "tvnn", "keyw", "tves", "tvsn", "stik", "hdvd", "pgap", "cpil", "covr", "trkn",
        "disk"
    };

    // What some boxes a copy doesn't keep are, in words (the path follows them).
    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal)
    {
        ["uuid:" + Mp4Inventory.XmpUuid] = "XMP metadata",
        ["Xtra"] = "Windows' file properties: rating, tags",
        ["XMP_"] = "XMP metadata",
        ["rtng"] = "the iTunes rating",
        ["cnID"] = "the iTunes catalog id",
        ["sonm"] = "the iTunes sort name",
        ["soal"] = "the iTunes sort album",
        ["soar"] = "the iTunes sort artist",
        ["sosn"] = "the iTunes sort show",
        ["purd"] = "the iTunes purchase date",
        ["apID"] = "the iTunes account",
        ["gnre"] = "a numbered genre",
        ["tmpo"] = "the iTunes tempo",
        [".mp3"] = "MP3 audio stored the QuickTime way",
        ["chan"] = "a channel layout",
        ["wave"] = "a QuickTime sound description",
        ["subs"] = "sub-sample information",
        ["SA3D"] = "spatial (360) audio information",
        ["sv3d"] = "360-degree video information",
        ["st3d"] = "stereo 3D video information",
        ["tapt"] = "the video's aperture sizes",
        ["loci"] = "a recording location",
        ["\u00a9xyz"] = "a GPS location",
        ["smta"] = "Samsung camera data",
        ["sefd"] = "Samsung camera data",
        ["SDLN"] = "Samsung camera data",
        ["smrd"] = "Samsung camera data",
        ["svss"] = "Samsung camera data",
        ["GPMF"] = "GoPro camera data",
        ["FIRM"] = "GoPro camera data",
        ["LENS"] = "GoPro camera data",
        ["CAME"] = "GoPro camera data",
        ["SETT"] = "GoPro camera data",
        ["MUID"] = "GoPro camera data",
        ["HMMT"] = "GoPro camera data",
        ["BCID"] = "GoPro camera data",
        ["GUMI"] = "GoPro camera data",
        ["AMBA"] = "GoPro camera data"
    };

    // Global tags the muxer writes itself rather than copying: never compared.
    private static readonly HashSet<string> MuxerTags = new(StringComparer.OrdinalIgnoreCase) { "encoder", "minor_version", "compatible_brands" };

    // Codec tags of encrypted (DRM) tracks, which ffmpeg can't copy as they are.
    private static readonly HashSet<string> EncryptedTags = new(StringComparer.OrdinalIgnoreCase) { "encv", "enca", "drms", "drmi", "encs", "enct" };

    // The fields every kept stream must keep (the frame count only audio and video: an MP4 timed-text track's empty
    // gap samples are the muxer's own).
    private static readonly (string Name, Func<Mp4Stream, object?> Value)[] Fields =
    [
        ("codec", s => s.CodecName),
        ("codec tag", s => s.CodecTag),
        ("profile", s => s.Profile),
        ("channels", s => s.Channels),
        ("channel layout", s => s.ChannelLayout),
        ("sample rate", s => s.SampleRate),
        ("width", s => s.Width),
        ("height", s => s.Height),
        ("pixel format", s => s.PixelFormat),
        ("colour", s => s.Colour),
        ("field order", s => s.FieldOrder),
        ("frame count", s => s.Kind is "audio" or "video" ? s.Frames : null),
        ("language", s => s.Language)
    ];

    /// <summary>
    /// Gets why a file is refused before anything is copied: a data track other than the chapter text track (a timecode
    /// track, GoPro telemetry: the copy would drop it), a fragmented file or one without one index, and a stream with an
    /// unknown or encrypted codec.
    /// </summary>
    /// <param name="original">The file as ffprobe read it.</param>
    /// <param name="layout">Its top-level boxes; null when it isn't laid out as an MP4.</param>
    /// <returns>The refusals; none when the file can be copied.</returns>
    /// <param name="inventory">Its boxes (<see cref="Mp4Inventory"/>); null when they weren't read (the box rules are
    /// left out).</param>
    public static IReadOnlyList<FileRefusal> Refusals(Mp4Probe original, Mp4Layout? layout, Mp4Inventory? inventory = null)
    {
        ArgumentNullException.ThrowIfNull(original);
        var refusals = new List<FileRefusal>();
        if (!IsMp4(original.FormatName))
        {
            // Decided by what ffprobe reads, never by the name: ffmpeg would copy an MPEG-TS named .mp4 into an MP4.
            var read = string.IsNullOrEmpty(original.FormatName) ? "doesn't say what the file is" : "reads the file as " + Describe(original.FormatName);
            refusals.Add(new FileRefusal(NotMp4, "The file isn't an MP4, whatever its name says: ffprobe " + read + ". A copy would turn it into an MP4, which is more than a rename, so Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed."));
            return refusals;
        }

        if (inventory?.MajorBrand == "qt  ")
        {
            // ffmpeg reads a file branded qt as QuickTime (its sound descriptions, wave and chan boxes), every other
            // brand as ISO; an MP4 copy of a QuickTime movie is a conversion.
            refusals.Add(new FileRefusal(NotMp4, "The file is a QuickTime movie (its brand is qt), whatever its name says. A copy would turn it into an MP4, which is more than a rename, so Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed."));
            return refusals;
        }

        if (inventory is not null && inventory.EncryptionMarks.Count > 0)
        {
            var marks = string.Join(", ", inventory.EncryptionMarks.Select(Mp4Inventory.Leaf).Distinct(StringComparer.Ordinal).Take(4));
            refusals.Add(new FileRefusal(Encrypted, "The file is encrypted (" + marks + "). A copy would keep the encrypted samples but drop what says they are encrypted, so Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed."));
            return refusals;
        }

        if (layout is null || !layout.HasIndex)
        {
            refusals.Add(new FileRefusal(Layout, "The file isn't laid out as an MP4 file with one index, so Track Names doesn't copy it. Nothing was changed."));
        }
        else if (layout.Fragmented)
        {
            refusals.Add(new FileRefusal(Layout, "The file is a fragmented MP4 (made for streaming in pieces); a copy would change its layout, so Track Names doesn't write into it. Nothing was changed."));
        }

        var dropped = original.Streams.Where(s => s.CodecType == "data" && !IsChapterTrack(s, original)).ToList();
        if (dropped.Count > 0)
        {
            var kinds = string.Join(", ", dropped.Select(s => s.CodecTag == "tmcd" ? "a timecode track" : "a data track (" + (s.CodecTag ?? s.CodecName ?? "unknown") + ")").Distinct(StringComparer.Ordinal));
            refusals.Add(new FileRefusal(DataTrack, "The file has " + kinds + ", which a copy would drop; Track Names doesn't write into it. Names can be kept in Jellyfin."));
        }

        var unknown = original.Streams.Where(s => s.CodecType != "data"
            && (s.CodecType is null || string.IsNullOrEmpty(s.CodecName) || s.CodecName is "none" or "unknown" || (s.CodecTag is { } tag && EncryptedTags.Contains(tag)))).ToList();
        if (unknown.Count > 0)
        {
            refusals.Add(new FileRefusal(UnsupportedStream, Say($"Stream {unknown[0].Index} has a codec ffmpeg can't copy as it is (unknown or encrypted); Track Names doesn't write into the file. Names can be kept in Jellyfin.")));
        }

        var dolby = original.Streams.FirstOrDefault(s => DolbyVisionOf(s) is { } dv && !DolbyVisionKept(s, dv));
        if (dolby is not null)
        {
            var (profile, compatibility) = DolbyVisionOf(dolby)!.Value;
            refusals.Add(new FileRefusal(NotKept, Say($"The file's video is Dolby Vision profile {profile} (base layer compatibility {compatibility}) in a {dolby.CodecTag} track with the colours {dolby.Colour}, whose Dolby Vision configuration a copy made with ffmpeg doesn't keep, so Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed.")));
        }

        // A data track's boxes aren't named again: the track is refused by its own rule above.
        var boxes = inventory is null ? [] : Outermost(NotKnownKept(inventory).Where(p => dropped.Count == 0 || !InOtherTrack(p)).ToList());
        if (boxes.Count > 0)
        {
            var what = string.Join("; ", boxes.Take(3).Select(DescribeBox)) + (boxes.Count > 3 ? Say($"; and {boxes.Count - 3} more") : string.Empty);
            refusals.Add(new FileRefusal(NotKept, "The file has " + what + ", which a copy made with ffmpeg doesn't keep, so Track Names doesn't write into it. Names can be kept in Jellyfin. Nothing was changed."));
        }

        return refusals;
    }

    /// <summary>
    /// Gets a stream's Dolby Vision profile and base layer compatibility id, from ffprobe's DOVI configuration record.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>Them; null when the stream has no Dolby Vision record.</returns>
    public static (int Profile, int Compatibility)? DolbyVisionOf(Mp4Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var record = stream.SideData.FirstOrDefault(d => d.StartsWith("DOVI configuration record:", StringComparison.Ordinal));
        if (record is null)
        {
            return null;
        }

        int Field(string name) => Regex.Match(record, @"(^|[ ;:])" + name + @"=(\d+)") is { Success: true } m ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : -1;
        return (Field("dv_profile"), Field("dv_bl_signal_compatibility_id"));
    }

    /// <summary>
    /// Gets whether a copy made with Jellyfin's ffmpeg keeps a stream's Dolby Vision configuration: only in the cases
    /// proved on generated files. Its muxer writes the record again only when the base layer's signalled colours match
    /// its compatibility id: profile 5 in a <c>dvh1</c> or <c>dvhe</c> track (any colours); profile 7.6, 8.1 and 8.6 in
    /// any HEVC track with limited range, BT.2020 primaries, the BT.2020 non-constant matrix and PQ; profile 8.4 the same
    /// but with HLG. Anything else (full range, the constant-luminance matrix, a colour left out, 8.2, profile 5 in an
    /// <c>hvc1</c> track, AV1's profile 10) loses it.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="dv">Its profile and compatibility id.</param>
    /// <returns>Whether it is kept.</returns>
    public static bool DolbyVisionKept(Mp4Stream stream, (int Profile, int Compatibility) dv)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var colour = (stream.Colour ?? string.Empty).Split(' ');
        bool Colours(string transfer) => colour.Length == 4 && colour[0] == "tv" && colour[1] == "bt2020" && colour[2] == transfer && colour[3] == "bt2020nc";
        var hevc = stream.CodecTag is "hvc1" or "hev1" or "dvh1" or "dvhe";
        return dv switch
        {
            (5, _) => stream.CodecTag is "dvh1" or "dvhe",
            (8, 1) or (8, 6) or (7, 6) => hevc && Colours("smpte2084"),
            (8, 4) => hevc && Colours("arib-std-b67"),
            _ => false
        };
    }

    /// <summary>
    /// Gets the boxes of a file that a copy made by ffmpeg isn't known to keep: anything outside the boxes ffmpeg's MP4
    /// muxer writes again from what it reads (the index's own, the iTunes items it writes, the sample entries and their
    /// boxes proved on generated files). The QuickTime chapter track's own boxes aren't looked at (written again from the
    /// chapters). A <c>roll</c> sample group is kept only in an AAC (<c>mp4a</c>) or Opus track, the ones the muxer
    /// writes it for.
    /// </summary>
    /// <param name="inventory">The file's boxes.</param>
    /// <returns>Their paths, in the file's order.</returns>
    public static IReadOnlyList<string> NotKnownKept(Mp4Inventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var boxes = new HashSet<string>(inventory.Boxes, StringComparer.Ordinal);
        bool Roll(string path) => path.EndsWith("/sgpd:roll", StringComparison.Ordinal) || path.EndsWith("/sbgp:roll", StringComparison.Ordinal);
        bool RollWritten(string path)
        {
            var stbl = path[..path.LastIndexOf('/')];
            return boxes.Contains(stbl + "/stsd/mp4a") || boxes.Contains(stbl + "/stsd/Opus");
        }

        return inventory.Boxes.Where(p => !KnownKept(p) || (Roll(p) && !RollWritten(p))).ToList();
    }

    /// <summary>
    /// Gets whether a box is one a copy made by ffmpeg keeps (see <see cref="NotKnownKept"/>).
    /// </summary>
    /// <param name="path">The box's path (<see cref="Mp4Inventory"/>).</param>
    /// <returns>Whether it is.</returns>
    public static bool KnownKept(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normal = TrackLabel().Replace(path, "trak");
        if (normal.StartsWith("moov/udta/meta/ilst/", StringComparison.Ordinal))
        {
            return WrittenItems.Contains(normal["moov/udta/meta/ilst/".Length..]);
        }

        return KeptBox().IsMatch(normal);
    }

    /// <summary>
    /// The box check before the swap: every box of the original is in the copy, but the ones the muxer writes its own way
    /// (the sample tables but <c>stsd</c>, edit lists, free space, the encoder tag, the chapter track and <c>chpl</c>,
    /// a track's name and kind boxes, which the header check compares).
    /// </summary>
    /// <param name="original">The original's boxes.</param>
    /// <param name="copy">The copy's boxes.</param>
    /// <returns>Null when the copy has them all; otherwise which it lacks.</returns>
    public static string? CompareBoxes(IReadOnlyList<string> original, IReadOnlyList<string> copy)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(copy);
        var has = new HashSet<string>(copy, StringComparer.Ordinal);
        var lost = Outermost(original.Where(p => !has.Contains(p) && !Rewritten().IsMatch(p)).ToList());
        return lost.Count == 0 ? null : "the copy lacks " + string.Join("; ", lost.Take(3).Select(DescribeBox)) + (lost.Count > 3 ? Say($"; and {lost.Count - 3} more") : string.Empty);
    }

    // Whether a box is in a track that isn't video, audio or subtitles (a timecode or other data track), or a reference
    // to a timecode track.
    private static bool InOtherTrack(string path)
        => path.EndsWith("/tref/tmcd", StringComparison.Ordinal)
            || (path.StartsWith("moov/trak:", StringComparison.Ordinal) && path.Length >= 14 && path.Substring(10, 4) is not ("vide" or "soun" or "sbtl" or "subt" or "text"));

    // Boxes without the ones inside another of them (an unknown box's own boxes go with it).
    private static List<string> Outermost(List<string> paths)
        => paths.Where(p => !paths.Any(q => p.StartsWith(q + "/", StringComparison.Ordinal))).ToList();

    // A box in words, its path after them: what it is when known (or what box it is in), else just where.
    private static string DescribeBox(string path)
        => Words(path) is { } words ? words + " (" + path + ")" : "the box " + path;

    private static string? Words(string path)
    {
        var leaf = Mp4Inventory.Leaf(path);
        if (leaf.StartsWith("----:", StringComparison.Ordinal))
        {
            return "the iTunes item " + leaf.Split(':').Last();
        }

        if (path.StartsWith("moov/udta/meta/ilst/", StringComparison.Ordinal))
        {
            return Known.TryGetValue(leaf, out var item) ? item : "the iTunes item " + leaf;
        }

        if (leaf.StartsWith("sgpd:", StringComparison.Ordinal) || leaf.StartsWith("sbgp:", StringComparison.Ordinal))
        {
            return "a sample group of type '" + leaf[5..].TrimEnd() + "'";
        }

        if (leaf.StartsWith("kind:", StringComparison.Ordinal))
        {
            var kind = leaf[5..].Split('=', 2);
            return "the track role '" + (kind.Length > 1 ? kind[1] : string.Empty) + "' (in the scheme " + kind[0] + ")";
        }

        if (path.Contains("/tref/", StringComparison.Ordinal))
        {
            return leaf switch
            {
                "folw" => "a subtitle track's link to the track it follows",
                "fall" => "a link to a fallback track",
                _ => "a link between tracks"
            };
        }

        // The box itself, else the nearest box it is in that has words (an sv3d box's projection box, say).
        var parts = path.Split('/');
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            if (Known.TryGetValue(parts[i], out var known))
            {
                return known;
            }
        }

        return leaf.StartsWith("uuid", StringComparison.Ordinal) ? "vendor data" : null;
    }

    // A track's label in a box path (trak:soun2), for the rules that hold for every track.
    [GeneratedRegex(@"trak:[^/]{4}\d+")]
    private static partial Regex TrackLabel();

    // The boxes ffmpeg's MP4 muxer writes again from what it reads (with -strict unofficial), but the iTunes items.
    [GeneratedRegex(
        @"^(ftyp|moov|mdat|free|skip|wide)$" +
        @"|^moov/(mvhd|iods|udta|free|skip|trak|trak:chapters)$" +
        @"|^moov/udta/(meta|chpl|free|skip)$" +
        @"|^moov/udta/meta/(hdlr|ilst|free)$" +
        @"|^moov/trak/(tkhd|edts|tref|mdia|udta|free)$" +
        @"|^moov/trak/edts/elst$" +
        @"|^moov/trak/tref/chap$" +
        @"|^moov/trak/udta/(name|free)$" +
        @"|^moov/trak/udta/kind:urn:mpeg:dash:role:2011=(commentary|dub|description|caption|forced-subtitle)$" +
        @"|^moov/trak/mdia/(mdhd|hdlr|minf)$" +
        @"|^moov/trak/mdia/minf/(vmhd|smhd|nmhd|sthd|dinf|stbl)$" +
        @"|^moov/trak/mdia/minf/dinf/dref$" +
        @"|^moov/trak/mdia/minf/stbl/(stsd|stts|ctts|cslg|stss|stps|sdtp|stsc|stsz|stz2|stco|co64|sgpd:roll|sbgp:roll)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/(avc1|avc3|hvc1|hev1|dvh1|dvhe|av01|vp09|mp4v|mp4a|ac-3|ec-3|Opus|fLaC|tx3g)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/(avc1|avc3)/(avcC|btrt|pasp|colr|clli|mdcv)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/(hvc1|hev1|dvh1|dvhe)/(hvcC|btrt|pasp|colr|fiel|clli|mdcv|dvcC|dvvC)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/av01/(av1C|btrt|pasp|colr|fiel|clli|mdcv)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/vp09/(vpcC|btrt|pasp|colr|fiel|clli|mdcv)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/mp4v/(esds|btrt|pasp|colr|clli|mdcv)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/mp4a/(esds|btrt)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/ac-3/(dac3|btrt)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/ec-3/(dec3|btrt)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/Opus/(dOps|btrt)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/fLaC/(dfLa|btrt)$" +
        @"|^moov/trak/mdia/minf/stbl/stsd/tx3g/(ftab|btrt)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex KeptBox();

    // The boxes the muxer writes its own way, which a copy may lack: free space, the sample tables but stsd, edit
    // lists, the object descriptor, the chapter track and chpl (the chapters are compared), the encoder tag, and a
    // track's name and kind boxes and their udta (the names and dispositions are compared).
    [GeneratedRegex(
        @"(^|/)(free|skip|wide)$" +
        @"|^moov/iods$" +
        @"|^moov/udta/chpl$" +
        @"|^moov/udta/meta/ilst/\u00a9too$" +
        @"|/stbl/(?!stsd$|sgpd:|sbgp:)[^/]+$" +
        @"|/edts(/elst)?$" +
        @"|/tref(/chap)?$" +
        @"|^moov/trak:chapters$" +
        @"|^moov/trak:[^/]+/udta(/name|/kind:urn:mpeg:dash:role:2011=commentary)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Rewritten();

    /// <summary>
    /// Gets what a copy did to the file's encoder tag (<c>©too</c>), for the history line: ffmpeg's muxer writes its own
    /// (<c>Lavf…</c>) in place of the original's, the one change a copy makes besides the names.
    /// </summary>
    /// <param name="before">The original's tag; null or empty when it had none.</param>
    /// <param name="after">The copy's tag; null when not known (a job before 0.12.17).</param>
    /// <returns>The sentence; null when the tag is the same.</returns>
    public static string? EncoderNote(string? before, string? after)
    {
        if (string.IsNullOrEmpty(after) || string.Equals(before, after, StringComparison.Ordinal))
        {
            return null;
        }

        return "The file's \"encoder\" tag now says " + after + (string.IsNullOrEmpty(before) ? " (it had none)" : " instead of " + before)
            + ": the copy is made with ffmpeg, which writes its own.";
    }

    /// <summary>
    /// Gets whether ffprobe's <c>format_name</c> is its MP4 and QuickTime reader (<c>mov,mp4,m4a,3gp,3g2,mj2</c>).
    /// </summary>
    /// <param name="formatName">The format name.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsMp4(string? formatName)
        => formatName is not null && formatName.Split(',', StringSplitOptions.TrimEntries).Any(n => n is "mp4" or "mov");

    private static string Describe(string formatName) => formatName switch
    {
        "mpegts" => "mpegts (an MPEG transport stream)",
        "matroska,webm" => "Matroska",
        "avi" => "AVI",
        "mpeg" => "MPEG program stream",
        _ => formatName
    };

    /// <summary>
    /// Gets whether a data stream is the QuickTime chapter text track (a <c>text</c> track beside chapters), which the
    /// copy writes again from the chapters (<c>-map_chapters 0</c>).
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="file">The file.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsChapterTrack(Mp4Stream stream, Mp4Probe file)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(file);
        return stream.CodecType == "data" && string.Equals(stream.CodecTag, "text", StringComparison.Ordinal) && file.Chapters.Count > 0;
    }

    /// <summary>
    /// Checks the file's streams against the ones Jellyfin stored: the same video, audio and subtitle tracks, each audio
    /// track in the same place with the same codec, channels, language and name (the file's own name, given by
    /// <paramref name="fileTitles"/> by audio position, since a name kept in Jellyfin replaces the stored title).
    /// </summary>
    /// <param name="file">The file as ffprobe read it.</param>
    /// <param name="stored">Jellyfin's stored streams of the item.</param>
    /// <param name="fileTitles">The file's own name of each audio track, by audio position.</param>
    /// <returns>Null when they agree; otherwise why not.</returns>
    public static FileRefusal? Match(Mp4Probe file, IReadOnlyList<MediaStream> stored, IReadOnlyDictionary<int, string?> fileTitles)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(fileTitles);
        var own = stored.Where(s => s is not null && !s.IsExternal).ToList();
        var video = own.Count(s => s.Type == MediaStreamType.Video);
        var subtitles = own.Count(s => s.Type == MediaStreamType.Subtitle);
        var audio = TrackReader.OwnAudio(own);
        var fileVideo = file.Streams.Count(s => s.CodecType == "video" && !s.AttachedPicture);
        var fileSubtitles = file.Streams.Count(s => s.CodecType == "subtitle");
        var fileAudio = file.Audio;
        if (fileVideo != video || fileAudio.Count != audio.Count || fileSubtitles != subtitles)
        {
            return Differ(Say($"ffprobe reads {fileVideo} video, {fileAudio.Count} audio and {fileSubtitles} subtitle tracks in the file, and Jellyfin {video}, {audio.Count} and {subtitles}"));
        }

        for (var i = 0; i < audio.Count; i++)
        {
            var position = i + 1;
            var track = fileAudio[i];
            var row = audio[i];
            var codec = TrackFingerprint.NormalizeCodec(track.CodecName);
            var known = TrackFingerprint.NormalizeCodec(row.Codec);
            if (codec is not null && known is not null && !string.Equals(codec, known, StringComparison.Ordinal))
            {
                return Differ(Say($"audio track {position} is {track.CodecName} in the file and {row.Codec} in Jellyfin"));
            }

            if (track.Channels is { } channels && row.Channels is { } count && channels != count)
            {
                return Differ(Say($"audio track {position} has {channels} channels in the file and {count} in Jellyfin"));
            }

            if (!MkvTrackMatch.SameLanguage(track.Language, row.Language))
            {
                return Differ(Say($"audio track {position}'s language is {track.Language} in the file and {row.Language} in Jellyfin"));
            }

            var title = fileTitles.TryGetValue(position, out var t) ? t : row.Title;
            if (!string.Equals(Blank(track.ShownName), Blank(title), StringComparison.Ordinal))
            {
                return Differ(Say($"the file names audio track {position} \"{track.ShownName}\" and Jellyfin read \"{title}\""));
            }
        }

        return null;
    }

    /// <summary>
    /// The check of the copy's headers before the swap (spike TR-S4's recipe): leaving out data streams, the same streams
    /// in the same order, each with the same codec, profile, channels, layout, sample rate, size, pixel format, frame
    /// count (audio and video) and language; every name, handler name and disposition the same but the changed tracks'
    /// names and commentary dispositions, which must be the new ones; starts within <see cref="StartTolerance"/>,
    /// durations within <see cref="DurationTolerance"/>; the same
    /// chapters and global tags (but the ones the muxer writes itself); the size within <see cref="SizeTolerance"/>.
    /// </summary>
    /// <param name="original">The original.</param>
    /// <param name="copy">The copy.</param>
    /// <param name="expected">The names and dispositions the changed tracks must have, by audio position.</param>
    /// <returns>Null when the copy checks out; otherwise what differs.</returns>
    public static string? CompareCopy(Mp4Probe original, Mp4Probe copy, IReadOnlyDictionary<int, (string? Name, bool Comment)> expected)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(copy);
        ArgumentNullException.ThrowIfNull(expected);
        var before = original.Kept;
        var after = copy.Kept;
        if (before.Count != after.Count)
        {
            return Say($"the copy has {after.Count} streams and the original {before.Count}");
        }

        var ordinal = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < before.Count; i++)
        {
            var was = before[i];
            var now = after[i];
            var kind = was.Kind;
            var n = ordinal[kind] = ordinal.TryGetValue(kind, out var seen) ? seen + 1 : 0;
            var label = Say($"{kind} stream {n + 1}");
            if (now.Kind != kind)
            {
                return Say($"{label} is a {now.Kind} stream in the copy");
            }

            foreach (var (name, value) in Fields)
            {
                if (!Equals(value(was), value(now)))
                {
                    return Say($"{label}'s {name} is {value(was)} in the original and {value(now)} in the copy");
                }
            }

            // Side data (Dolby Vision's configuration, HDR mastering and light levels, a rotation): every entry kept as it
            // was, each field the same.
            if (!was.SideData.Order(StringComparer.Ordinal).SequenceEqual(now.SideData.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                var lost = was.SideData.Except(now.SideData, StringComparer.Ordinal).FirstOrDefault();
                return lost is not null
                    ? Say($"{label}'s side data \"{Head(lost)}\" isn't in the copy as it was")
                    : Say($"{label} has side data in the copy the original hasn't (\"{Head(now.SideData.Except(was.SideData, StringComparer.Ordinal).FirstOrDefault() ?? "a repeated entry")}\")");
            }

            var change = kind == "audio" && expected.TryGetValue(n + 1, out var c) ? c : ((string? Name, bool Comment)?)null;
            if (kind != "picture")
            {
                var name = change is { } named ? named.Name : was.FileName;
                if (!string.Equals(Blank(now.FileName), Blank(name), StringComparison.Ordinal))
                {
                    return Say($"{label} is named \"{now.FileName}\" in the copy, not \"{name}\"");
                }

                if (!string.Equals(was.Tag("handler_name"), now.Tag("handler_name"), StringComparison.Ordinal))
                {
                    return Say($"{label}'s handler name is \"{now.Tag("handler_name")}\" in the copy, not \"{was.Tag("handler_name")}\"");
                }
            }

            foreach (var flag in was.Disposition.Keys.Union(now.Disposition.Keys))
            {
                var want = change is { } changed && flag == "comment" ? changed.Comment : was.Flag(flag);
                if (now.Flag(flag) != want)
                {
                    return Say($"{label}'s {flag} disposition is {(now.Flag(flag) ? "set" : "not set")} in the copy");
                }
            }

            if (was.StartTime is { } s1 && now.StartTime is { } s2 && Math.Abs(s1 - s2) > StartTolerance)
            {
                return Say($"{label} starts at {s2:0.###} s in the copy and {s1:0.###} s in the original");
            }

            if (was.Duration is { } d1 && now.Duration is { } d2 && Math.Abs(d1 - d2) > DurationTolerance)
            {
                return Say($"{label} lasts {d2:0.###} s in the copy and {d1:0.###} s in the original");
            }
        }

        if (original.Duration is { } a && copy.Duration is { } b && Math.Abs(a - b) > DurationTolerance)
        {
            return Say($"the copy lasts {b:0.###} s and the original {a:0.###} s");
        }

        if (original.Chapters.Count != copy.Chapters.Count)
        {
            return Say($"the copy has {copy.Chapters.Count} chapters and the original {original.Chapters.Count}");
        }

        for (var i = 0; i < original.Chapters.Count; i++)
        {
            var was = original.Chapters[i];
            var now = copy.Chapters[i];
            if (Math.Abs(was.Start - now.Start) > ChapterTolerance || !string.Equals(was.Title, now.Title, StringComparison.Ordinal))
            {
                return Say($"chapter {i + 1} is \"{now.Title}\" at {now.Start:0.###} s in the copy and \"{was.Title}\" at {was.Start:0.###} s in the original");
            }
        }

        foreach (var key in original.Tags.Keys.Union(copy.Tags.Keys).Where(k => !MuxerTags.Contains(k)))
        {
            original.Tags.TryGetValue(key, out var was);
            copy.Tags.TryGetValue(key, out var now);
            if (!string.Equals(was, now, StringComparison.Ordinal))
            {
                return Say($"the global tag {key} is \"{now}\" in the copy and \"{was}\" in the original");
            }
        }

        if (original.Size is > 0 and var size && copy.Size is { } copied && Math.Abs((copied / (double)size) - 1) > SizeTolerance)
        {
            return Say($"the copy is {copied} bytes and the original {size}");
        }

        return null;
    }

    /// <summary>
    /// The read of the original before the copy: every audio and video track (covers left out) reads as many packets as
    /// its index has frames. When it doesn't, ffmpeg reads the track other than its index stores it: samples outside the
    /// edit list are left out (a trimmed start or end, several edits), or several samples are read as one, and the copy
    /// would keep only what is read, stored its own way (proved on generated files: a trimmed track's copy loses the
    /// trimmed samples for good). Such a file is refused.
    /// </summary>
    /// <param name="original">The original, from its headers.</param>
    /// <param name="read">The original read whole (<see cref="Mp4PacketRead"/>).</param>
    /// <returns>Null when every track reads as its index says; otherwise the refusal.</returns>
    public static FileRefusal? ReadRefusal(Mp4Probe original, IReadOnlyList<Mp4PacketRead> read)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(read);
        var audio = 0;
        foreach (var stream in original.Kept)
        {
            if (stream.Kind == "audio")
            {
                audio++;
            }

            if (stream.Kind is not ("audio" or "video") || stream.Frames is not { } frames)
            {
                continue;
            }

            var track = stream.Kind == "audio" ? Say($"audio track {audio}") : "the video";
            var packets = read.FirstOrDefault(r => r.Index == stream.Index)?.Packets;
            if (packets != frames)
            {
                var reads = packets is { } p ? Say($"reads {p} packets of {track}") : Say($"doesn't read {track}");
                return new FileRefusal(SampleLayout, Say($"The copy would change how this file's {(stream.Kind == "audio" ? "audio" : "video")} is stored: ffmpeg {reads}, where the file's index has {frames} frames (frames outside the file's edit list, or several stored together), and a copy keeps only what is read. Track Names doesn't write into the file. Names can be kept in Jellyfin. Nothing was changed."));
            }
        }

        return null;
    }

    /// <summary>
    /// The read check before the swap: the copy read whole the same way as the original (data streams left out of both,
    /// which the copy drops or writes again), the same streams in the same order, each with as many packets and bytes.
    /// </summary>
    /// <param name="original">The original's read.</param>
    /// <param name="copy">The copy's read.</param>
    /// <returns>Null when every count is equal; otherwise which differs.</returns>
    public static string? ComparePackets(IReadOnlyList<Mp4PacketRead> original, IReadOnlyList<Mp4PacketRead> copy)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(copy);
        var before = original.Where(r => r.Kind != "data").ToList();
        var after = copy.Where(r => r.Kind != "data").ToList();
        if (before.Count != after.Count)
        {
            return Say($"the copy reads with {after.Count} streams and the original with {before.Count}");
        }

        for (var i = 0; i < before.Count; i++)
        {
            var was = before[i];
            var now = after[i];
            if (now.Kind != was.Kind || now.Packets != was.Packets || now.Bytes != was.Bytes)
            {
                return Say($"{was.Kind} stream {i} of the copy reads {now.Packets} packets ({now.Bytes} bytes), and of the original {was.Packets} ({was.Bytes} bytes)");
            }
        }

        return null;
    }

    private static FileRefusal Differ(string why)
        => new(TracksDiffer, "The file's tracks aren't the ones Jellyfin read: " + why + ". Refresh the item's metadata so Jellyfin reads the file again, then try again. Nothing was changed.");

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    // A side data entry's type (the text before its fields).
    private static string Head(string sideData) => sideData.Split(':', 2)[0];

    private static string Say(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
