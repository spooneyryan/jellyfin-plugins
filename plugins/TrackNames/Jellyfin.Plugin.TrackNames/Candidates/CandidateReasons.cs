using System.Globalization;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Why a track is a candidate, as stable codes (kept in <c>candidates.json</c> and sent to the page) with their weight in
/// the score and the text the Candidates list shows.
/// </summary>
internal static class CandidateReasons
{
    /// <summary>The track has no name. Makes it a candidate; adds nothing.</summary>
    public const string EmptyName = "EmptyName";

    /// <summary>Its name has only generic words. Makes it a candidate; adds nothing.</summary>
    public const string GenericName = "GenericName";

    /// <summary>Its name says only the kind ("Commentary"). Makes it a candidate; adds <see cref="KindOnlyNameWeight"/>.</summary>
    public const string KindOnlyName = "KindOnlyName";

    /// <summary>Stereo or mono (at most 2 channels) while the first track has more: adds 1. A 5.1 core behind a 7.1
    /// track doesn't count.</summary>
    public const string FewerChannels = "FewerChannels";

    /// <summary>At most half the first track's bit rate: adds 1.</summary>
    public const string LowerBitRate = "LowerBitRate";

    /// <summary>The first track's language: adds 1 (a dub is usually another language).</summary>
    public const string SameLanguage = "SameLanguage";

    /// <summary>The file marks it as a commentary (the comment disposition): adds <see cref="FlagWeight"/>.</summary>
    public const string CommentFlag = "CommentFlag";

    /// <summary>The file marks it as for the visually impaired (an audio description): adds <see cref="FlagWeight"/>.</summary>
    public const string VisualImpairedFlag = "VisualImpairedFlag";

    /// <summary>The weight of a name that says only the track's kind.</summary>
    public const int KindOnlyNameWeight = 2;

    /// <summary>The weight of a flag the file sets.</summary>
    public const int FlagWeight = 2;

    /// <summary>A bit rate this share of the first track's or less counts as much lower.</summary>
    public const double LowBitRateShare = 0.5;

    /// <summary>Gets the text for <see cref="EmptyName"/>.</summary>
    /// <returns>The text.</returns>
    public static string EmptyNameText() => "It has no name.";

    /// <summary>Gets the text for <see cref="GenericName"/>.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The text.</returns>
    public static string GenericNameText(string? name) => string.Create(CultureInfo.InvariantCulture, $"Its name \"{name}\" has only language, codec or channel words.");

    /// <summary>Gets the text for <see cref="KindOnlyName"/>.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The text.</returns>
    public static string KindOnlyNameText(string? name) => string.Create(CultureInfo.InvariantCulture, $"Its name \"{name}\" says what it is, but not who is on it.");

    /// <summary>Gets the text for <see cref="FewerChannels"/>.</summary>
    /// <param name="channels">The track's channels.</param>
    /// <param name="first">The first track's.</param>
    /// <returns>The text.</returns>
    public static string FewerChannelsText(int channels, int first) => string.Create(CultureInfo.InvariantCulture, $"{Channels(channels)} while the first track has {first} channels.");

    /// <summary>Gets the text for <see cref="LowerBitRate"/>.</summary>
    /// <param name="bitRate">The track's bit rate.</param>
    /// <param name="first">The first track's.</param>
    /// <returns>The text.</returns>
    public static string LowerBitRateText(int bitRate, int first) => string.Create(CultureInfo.InvariantCulture, $"{bitRate / 1000} kb/s, at most half the first track's {first / 1000} kb/s.");

    /// <summary>Gets the text for <see cref="SameLanguage"/>.</summary>
    /// <param name="language">The language.</param>
    /// <returns>The text.</returns>
    public static string SameLanguageText(string language) => string.Create(CultureInfo.InvariantCulture, $"The same language as the first track ({language}).");

    /// <summary>Gets the text for <see cref="CommentFlag"/>.</summary>
    /// <returns>The text.</returns>
    public static string CommentFlagText() => "The file marks it as a commentary.";

    /// <summary>Gets the text for <see cref="VisualImpairedFlag"/>.</summary>
    /// <returns>The text.</returns>
    public static string VisualImpairedFlagText() => "The file marks it as being for the visually impaired (an audio description).";

    private static string Channels(int channels) => channels switch
    {
        1 => "Mono",
        2 => "Stereo",
        _ => string.Create(CultureInfo.InvariantCulture, $"{channels} channels")
    };
}
