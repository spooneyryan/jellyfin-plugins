using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Tells a track name that names nothing ("ENG - DOLBY", "AC3 2.0", "Commentary") from a real one ("Commentary with
/// Ridley Scott", "French"), word by word, without case, using the settings' generic words.
/// </summary>
/// <remarks>
/// <para>A name is cut into words at spaces and at <c>, ; : | / \ ( ) [ ] { } _ @ – — · •</c> (<c>kb/s</c> and the like
/// are read as one word first); a word loses the <c>. ' " ! ? * ~ #</c> around it (not inside: <c>5.1</c> stays). A word
/// that isn't one of the generic words but has a <c>-</c> in it is looked at without the hyphen (<c>E-AC3</c> is
/// <c>EAC3</c>), then in parts (<c>ENG-DOLBY</c>, <c>HE-AAC</c>), so a listed <c>DTS-HD</c> still counts whole.</para>
/// <para>Besides the settings' words, these name nothing either: <c>Audio</c>, <c>Track</c>; a number of one or two
/// digits ("Audio 2", "Track #3"); a channel layout (<c>6.1</c>); a number with a unit (<c>192kbps</c>, <c>2.0ch</c>,
/// <c>48kHz</c>, <c>24bit</c>), and a unit on its own or a number before one (<c>640 kbps</c>). The kind words are built
/// in: <c>Commentary</c>/<c>Commentaries</c> and the same word in German, French, Spanish, Italian and Dutch
/// (<c>Kommentar</c>, <c>Commentaire</c>, <c>Comentario</c>, <c>Commento</c>, <c>Commentaar</c>);
/// <c>Descriptive</c>/<c>Description</c>/<c>Described</c>/<c>AD</c> (an audio description); <c>Isolated</c>/<c>Score</c>
/// (an isolated score). A name of generic words and the words of one kind only says what the track is, not who is on
/// it; a word that is neither ("Director", "Cast", "Ridley") makes it a real name.</para>
/// </remarks>
internal sealed class TrackNameWords
{
    private static readonly char[] Separators = [' ', '\t', '\r', '\n', ',', ';', ':', '|', '/', '\\', '(', ')', '[', ']', '{', '}', '_', '@', '–', '—', '·', '•'];
    private static readonly char[] Around = ['.', '\'', '"', '!', '?', '*', '~', '#', '‘', '’', '“', '”'];
    private static readonly HashSet<string> Fillers = new(["audio", "track"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Units = new(["kbps", "kbit", "kbits", "kb", "mbps", "mbit", "khz", "hz", "bit", "bits"], StringComparer.OrdinalIgnoreCase);
    private static readonly Regex PerSecond = new(@"(?i)(k|m)(?:b|bit)/s(?![a-z])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Measure = new(@"^(?i)[0-9]+(?:[.,][0-9]+)?(?:kbps|kbits?|kb|k|mbps|mbit|khz|hz|ch|bits?)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Layout = new(@"^[0-9]\.[0-9]$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Dictionary<string, string> KindWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["commentary"] = TrackKinds.Commentary,
        ["commentaries"] = TrackKinds.Commentary,
        ["kommentar"] = TrackKinds.Commentary,
        ["kommentare"] = TrackKinds.Commentary,
        ["commentaire"] = TrackKinds.Commentary,
        ["commentaires"] = TrackKinds.Commentary,
        ["comentario"] = TrackKinds.Commentary,
        ["comentarios"] = TrackKinds.Commentary,
        ["commento"] = TrackKinds.Commentary,
        ["commenti"] = TrackKinds.Commentary,
        ["commentaar"] = TrackKinds.Commentary,
        ["descriptive"] = TrackKinds.AudioDescription,
        ["description"] = TrackKinds.AudioDescription,
        ["described"] = TrackKinds.AudioDescription,
        ["ad"] = TrackKinds.AudioDescription,
        ["isolated"] = TrackKinds.IsolatedScore,
        ["score"] = TrackKinds.IsolatedScore,
    };

    private readonly HashSet<string> _generic;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackNameWords"/> class.
    /// </summary>
    /// <param name="genericWords">The settings' generic words.</param>
    public TrackNameWords(IEnumerable<string?>? genericWords)
    {
        _generic = new HashSet<string>(
            (genericWords ?? []).Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim()),
            StringComparer.OrdinalIgnoreCase);
    }

    private enum WordClass
    {
        Generic,
        Kind,
        Named
    }

    /// <summary>
    /// Classifies a track's name.
    /// </summary>
    /// <param name="name">The name (null when the track has none).</param>
    /// <returns>Empty, generic, the words of one kind, or a real name.</returns>
    public NameVerdict Classify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return NameVerdict.Empty;
        }

        var words = PerSecond.Replace(name, "$1bps").Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim(Around))
            .Where(w => w.Length > 0 && w.Any(c => c != '-' && c != '+' && c != '&'))
            .ToList();
        if (words.Count == 0)
        {
            return NameVerdict.Empty;
        }

        var kinds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < words.Count; i++)
        {
            // A number before a unit ("640 kbps") is a measure, whatever its size.
            if (IsNumber(words[i]) && i + 1 < words.Count && Units.Contains(words[i + 1]))
            {
                continue;
            }

            if (ClassifyWord(words[i], kinds) == WordClass.Named)
            {
                return NameVerdict.Named;
            }
        }

        return kinds.Count switch
        {
            0 => NameVerdict.Generic,
            1 => new NameVerdict(NameClass.KindOnly, kinds.Single()),
            _ => NameVerdict.Named
        };
    }

    private static bool IsFiller(string word)
        => Fillers.Contains(word)
            || Units.Contains(word)
            || (word.Length <= 2 && word.All(char.IsAsciiDigit))
            || Layout.IsMatch(word)
            || Measure.IsMatch(word);

    private static bool IsNumber(string word)
        => word.Length > 0 && char.IsAsciiDigit(word[0]) && word.All(c => char.IsAsciiDigit(c) || c is '.' or ',');

    private WordClass ClassifyWord(string word, HashSet<string> kinds)
    {
        if (KindWords.TryGetValue(word, out var kind))
        {
            kinds.Add(kind);
            return WordClass.Kind;
        }

        if (_generic.Contains(word) || IsFiller(word))
        {
            return WordClass.Generic;
        }

        if (word.Contains('-', StringComparison.Ordinal))
        {
            // E-AC3 is EAC3 written with a hyphen.
            if (_generic.Contains(word.Replace("-", string.Empty, StringComparison.Ordinal)))
            {
                return WordClass.Generic;
            }

            var parts = word.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim(Around)).Where(p => p.Length > 0).ToList();
            if (parts.Count > 1)
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                if (parts.All(p => ClassifyWord(p, found) != WordClass.Named))
                {
                    kinds.UnionWith(found);
                    return found.Count > 0 ? WordClass.Kind : WordClass.Generic;
                }
            }
        }

        return WordClass.Named;
    }
}
