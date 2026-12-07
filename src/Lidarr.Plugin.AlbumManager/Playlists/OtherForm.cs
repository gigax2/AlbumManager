using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // The looser match, taken when a song isn't there as Spotify has it: the same song in another form
    // (another mix or edit, live, remix, remaster; up to twice or half as long). Not a karaoke,
    // instrumental, a cappella or cover of it, nor its intro or reprise.
    internal static class OtherForm
    {
        private static readonly HashSet<string> Different = new HashSet<string>
        {
            "karaoke", "instrumental", "acapella", "cappella", "cover", "intro", "outro", "interlude", "reprise"
        };

        // What a bracket or a dash addition says when it only tells the form. Anything else ("Part II",
        // "II. Andante") belongs to the title.
        private static readonly Regex Form = new Regex(
            @"\b(remaster(ed)?|mix|remix|rmx|edit|version|ver|live|mono|stereo|acoustic|unplugged|demo|single|radio|album|extended|original|anniversary|deluxe|bonus|soundtrack|recorded|sessions?|feat|ft|featuring|vip|orchestral|reverb|slowed|sped|nightcore|bootleg|mashup|(19|20)\d\d)\b|^\s*(from|with)\s",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex Brackets = new Regex(@"[\(\[]([^\)\]]*)[\)\]]", RegexOptions.Compiled);
        private static readonly Regex Dash = new Regex(@"\s+[-–—]\s+", RegexOptions.Compiled);
        private static readonly Regex Featuring = new Regex(@"\s+(feat\.?|ft\.|featuring)\s.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // The words run together: "Head Bangeeeeer" is "Headbangeeeeer".
        private static string Key(string title)
        {
            var text = Brackets.Replace(title ?? string.Empty, m => Form.IsMatch(m.Groups[1].Value) ? " " : " " + m.Groups[1].Value + " ");
            var parts = Dash.Split(Featuring.Replace(text, string.Empty));
            return string.Concat(TrackMatch.AllWords(string.Join(" ", parts.Where((p, i) => i == 0 || !Form.IsMatch(p)))));
        }

        private static HashSet<string> DifferentWords(string title) => TrackMatch.AllWords(title).Where(Different.Contains).ToHashSet();

        // Whether two titles allow it: neither says it is something else than the other.
        public static bool SameKind(string a, string b) => DifferentWords(a).SetEquals(DifferentWords(b));

        // Lengths in the same unit; unknown (0) fits anything.
        public static bool CloseEnough(int a, int b) => a <= 0 || b <= 0 || Math.Max(a, b) <= 2 * Math.Min(a, b);

        public static bool Same(string title, int duration, string otherTitle, int otherDuration)
        {
            var key = Key(title);
            return key.Length > 0 && key == Key(otherTitle) && SameKind(title, otherTitle) && CloseEnough(duration, otherDuration);
        }
    }
}
