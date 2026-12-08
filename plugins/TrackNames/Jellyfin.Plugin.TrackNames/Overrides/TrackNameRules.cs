using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.TrackNames.Candidates;

namespace Jellyfin.Plugin.TrackNames.Overrides;

/// <summary>
/// The checks on a track name and kind given through the API (and later by the AI research): 1 to
/// <see cref="MaxLength"/> characters after trimming, one line, no control characters, no text-direction controls and
/// no path separators, and at least one letter, digit, punctuation mark or symbol; an empty name means no change.
/// </summary>
internal static class TrackNameRules
{
    /// <summary>The longest name, in characters (Unicode code points) after trimming.</summary>
    public const int MaxLength = 120;

    /// <summary>The kinds a name may be given, as stored and sent.</summary>
    public static readonly string[] Kinds = [TrackKinds.Commentary, TrackKinds.AudioDescription, TrackKinds.IsolatedScore];

    /// <summary>
    /// Checks a name.
    /// </summary>
    /// <param name="name">The name as given.</param>
    /// <param name="trimmed">The name trimmed; null when it is empty (no change).</param>
    /// <returns>Why the name can't be taken, or null when it can (or is empty).</returns>
    public static string? CheckName(string? name, out string? trimmed)
    {
        trimmed = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = name.Trim();
        if (!IsWellFormed(value))
        {
            return "A name must be text.";
        }

        if (value.EnumerateRunes().Count() > MaxLength)
        {
            return string.Create(CultureInfo.InvariantCulture, $"A name can have at most {MaxLength} characters.");
        }

        foreach (var rune in value.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return "A name must be one line, without control characters.";
            }

            if (rune.Value is '/' or '\\')
            {
                return "A name can't have a / or a \\ in it.";
            }

            if (rune.Value is (>= 0x202A and <= 0x202E) or (>= 0x2066 and <= 0x2069))
            {
                return "A name can't have text-direction controls in it.";
            }
        }

        if (!value.EnumerateRunes().Any(IsVisible))
        {
            return "A name needs at least one letter, digit, punctuation mark or symbol.";
        }

        trimmed = value;
        return null;
    }

    /// <summary>
    /// Checks a kind.
    /// </summary>
    /// <param name="kind">The kind as given.</param>
    /// <param name="normalized">The kind as stored; null when none is given.</param>
    /// <returns>Why the kind can't be taken, or null when it can.</returns>
    public static string? CheckKind(string? kind, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        normalized = Kinds.FirstOrDefault(k => string.Equals(k, kind.Trim(), StringComparison.OrdinalIgnoreCase));
        return normalized is null ? "A kind must be one of " + string.Join(", ", Kinds) + "." : null;
    }

    // A letter, digit, punctuation mark or symbol: not only spaces, marks or invisible format characters (U+200B).
    private static bool IsVisible(Rune rune) => Rune.GetUnicodeCategory(rune) is
        UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
        or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber
        or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation
        or UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation
        or UnicodeCategory.OtherPunctuation or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol
        or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;

    // Every surrogate in a pair.
    private static bool IsWellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}
