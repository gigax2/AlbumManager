using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Classical songs. Spotify names the composer as a song's first artist and files the album under
    // whoever recorded it; MusicBrainz files the work under the composer, with a longer title
    // ("Requiem in D minor, K. 626: III. Sequentia: Lacrimosa" for "Requiem: Lacrimosa"), and every
    // performance has its own length.
    internal static class Classical
    {
        // Another performance of a work may be this much shorter or longer.
        private const double LengthTolerance = 0.25;

        private static readonly Regex Catalogue = new Regex(@"\b(op|kv|k|bwv|hwv|rv|hob|woo|l|d)\b\.?\s*(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex Disc = new Regex(@"\bCD\s*\d+\b,?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex Movement = new Regex(@"\bno\.?\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // A movement's roman numeral ("IV. Flowers") and a key ("in G Minor"): many titles leave them out.
        private static readonly Regex Roman = new Regex(@"(?<=^|[:,]\s*)([IVX]+)\.(?=\s)", RegexOptions.Compiled);
        private static readonly Regex Key = new Regex(@"\bin [A-G]([- ](sharp|flat))? (major|minor)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex AnyRoman = new Regex(@"\b([IVX]+)\.(?=\s)", RegexOptions.Compiled);

        private static readonly HashSet<string> Works = new HashSet<string>
        {
            "requiem", "symphony", "concerto", "sonata", "adagio", "nocturne", "prelude", "preludes", "arabesque", "arabesques",
            "cantata", "quartet", "quintet", "partita", "etude", "mazurka", "polonaise", "oratorio", "fugue", "classical"
        };

        // A composer and at least one performer, and a title (or album) that reads like a classical one.
        public static bool Is(string title, string album, IReadOnlyList<string> artists) =>
            artists != null && artists.Count > 1 &&
            (Regex.IsMatch(title ?? string.Empty, @"\b(op\.|kv?\.\s*\d|bwv|hwv|rv\s*\d|hob\.|woo)", RegexOptions.IgnoreCase) ||
             Roman.IsMatch(title ?? string.Empty) ||
             TrackMatch.AllWords(title + " " + album).Any(Works.Contains));

        public static string Surname(string composer) => TrackMatch.AllWords(composer).LastOrDefault();

        // The words that name the piece: without the composer in front, catalogue and disc numbers.
        public static List<string> Keys(string title, string composer) =>
            TrackMatch.AllWords(Catalogue.Replace(Disc.Replace(WithoutByline(title, composer), " "), " "));

        // The composer's track of the same piece. With the same catalogue number the part after the
        // last colon has to agree; else all the words naming the piece (at least two).
        public static bool SamePiece(string song, string composer, string track)
        {
            var words = TrackMatch.AllWords(track).ToHashSet();
            var movement = Movement.Match(song ?? string.Empty);
            if (movement.Success)
            {
                var theirs = Movement.Matches(track ?? string.Empty).Select(m => m.Groups[1].Value).ToList();
                if (theirs.Count > 0 && !theirs.Contains(movement.Groups[1].Value))
                {
                    return false;
                }
            }

            var mine = Numbers(song);
            var other = Numbers(track);
            if (mine.Count > 0 && other.Count > 0)
            {
                if (!mine.Overlaps(other))
                {
                    return false;
                }

                var rest = WithoutByline(song, composer);
                var part = Keys(rest.Substring(rest.LastIndexOf(':') + 1), composer)
                    .Where(w => w != "no" && !w.All(char.IsDigit)).ToList();
                return part.Count > 0 && part.All(words.Contains);
            }

            // Without the track's catalogue number: its key and movement numeral only have to agree when
            // it names them.
            var numerals = AnyRoman.Matches(track ?? string.Empty).Select(m => m.Groups[1].Value).ToList();
            var numeral = Roman.Match(WithoutByline(song, composer));
            if (numeral.Success && numerals.Count > 0 && numerals.Last() != numeral.Groups[1].Value)
            {
                return false;
            }

            var key = Key.Match(song ?? string.Empty);
            var theirKey = Key.Match(track ?? string.Empty);
            if (key.Success && theirKey.Success && !TrackMatch.AllWords(key.Value).SequenceEqual(TrackMatch.AllWords(theirKey.Value)))
            {
                return false;
            }

            var keys = Keys(Key.Replace(Roman.Replace(WithoutByline(song, composer), " "), " "), composer);
            return keys.Count(w => !w.All(char.IsDigit)) > 1 && keys.All(words.Contains);
        }

        public static bool SameLength(int a, int b) => a <= 0 || b <= 0 || Math.Abs(a - b) <= Math.Max(a, b) * LengthTolerance;

        private static HashSet<string> Numbers(string title) => Catalogue.Matches(title ?? string.Empty)
            .Select(m => (m.Groups[1].Value.ToLowerInvariant() == "kv" ? "k" : m.Groups[1].Value.ToLowerInvariant()) + m.Groups[2].Value)
            .ToHashSet();

        // "Debussy: 2 Arabesques" without the "Debussy:".
        private static string WithoutByline(string title, string composer)
        {
            title ??= string.Empty;
            var colon = title.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0)
            {
                return title;
            }

            var name = TrackMatch.AllWords(title.Substring(0, colon));
            var full = TrackMatch.AllWords(composer);
            return name.Count > 0 && name.All(full.Contains) ? title.Substring(colon + 2) : title;
        }
    }
}
