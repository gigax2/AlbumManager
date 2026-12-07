using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Moving downloaded files from one release of an album to another: each file goes to the track with
    // the same song. Going by position alone is wrong when an edition reorders songs or swaps one for
    // another, even with the same track count.
    internal static class TrackMatch
    {
        // Titles in different scripts (a Japanese release and its romanized edition) can't be compared;
        // then the song lengths have to agree within this.
        private const int MaxLengthDifferenceMs = 10000;

        private static readonly Regex Brackets = new Regex(@"[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);

        // Disc, then track number: the order files are matched in.
        public static List<Track> Ordered(IEnumerable<Track> tracks)
        {
            return tracks.OrderBy(t => t.MediumNumber).ThenBy(t => t.AbsoluteTrackNumber).ThenBy(t => t.Id).ToList();
        }

        // For each track of `from`, the track of `to` with the same song (track id -> track id; both
        // lists in Ordered order): the same position first, then the song at another position (an
        // edition in another order). A song that `to` doesn't have, or has more than once without the
        // same recording, stays unmatched.
        public static Dictionary<int, int> Map(List<Track> from, List<Track> to)
        {
            // Each title's words once: a track of `from` may be compared with every track of `to`.
            var a = from.Select(Song.Of).ToList();
            var b = to.Select(Song.Of).ToList();
            var map = new Dictionary<int, int>();
            var used = new HashSet<int>();
            if (a.Count == b.Count)
            {
                for (var i = 0; i < a.Count; i++)
                {
                    if (SameSong(a[i], b[i]))
                    {
                        map[a[i].Track.Id] = b[i].Track.Id;
                        used.Add(b[i].Track.Id);
                    }
                }
            }

            foreach (var song in a.Where(s => !map.ContainsKey(s.Track.Id)))
            {
                var track = song.Track;
                var candidates = b.Where(s => !used.Contains(s.Track.Id) && SameSong(song, s)).Select(s => s.Track).ToList();
                var match = candidates.Count == 1
                    ? candidates[0]
                    : candidates.FirstOrDefault(t => !string.IsNullOrEmpty(track.ForeignRecordingId) &&
                                                     string.Equals(t.ForeignRecordingId, track.ForeignRecordingId, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    map[track.Id] = match.Id;
                    used.Add(match.Id);
                }
            }

            return map;
        }

        // The same MusicBrainz recording; or the same title, ignoring case, accents, punctuation and
        // (…)/[…] parts such as "(Remastered)", where one title may continue the other ("Song - 2009 Mix");
        // or, when a title isn't in Latin script, about the same length.
        public static bool SameSong(Track a, Track b)
        {
            return SameSong(Song.Of(a), Song.Of(b));
        }

        private static bool SameSong(Song a, Song b)
        {
            if (!string.IsNullOrEmpty(a.Track.ForeignRecordingId) &&
                string.Equals(a.Track.ForeignRecordingId, b.Track.ForeignRecordingId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var x = a.Words;
            var y = b.Words;
            if (x.Count > 0 && y.Count > 0 && (x.Count <= y.Count ? y.Take(x.Count).SequenceEqual(x) : x.Take(y.Count).SequenceEqual(y)))
            {
                return true;
            }

            if (a.Latin && b.Latin)
            {
                return false;
            }

            return a.Track.Duration > 0 && b.Track.Duration > 0 && Math.Abs(a.Track.Duration - b.Track.Duration) <= MaxLengthDifferenceMs;
        }

        // A track with its title's words and script, worked out once.
        private sealed class Song
        {
            public Track Track;
            public List<string> Words;
            public bool Latin;

            public static Song Of(Track t) => new Song { Track = t, Words = TrackMatch.Words(t.Title), Latin = IsLatin(t.Title) };
        }

        // For two tracks with the same song: the same version too, not a live or demo take of it. The
        // same recording, or about the same length (when both lengths are known).
        public static bool SameVersion(Track a, Track b)
        {
            if (!string.IsNullOrEmpty(a.ForeignRecordingId) &&
                string.Equals(a.ForeignRecordingId, b.ForeignRecordingId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return a.Duration <= 0 || b.Duration <= 0 || Math.Abs(a.Duration - b.Duration) <= MaxLengthDifferenceMs;
        }

        // Lower-case words of letters and digits. Accents and apostrophes are dropped ("Don't" = "Dont"),
        // "&" reads as "and", full-width characters as normal ones.
        internal static List<string> Words(string s) => Split(Brackets.Replace(s ?? string.Empty, " "));

        // The same, keeping what is in brackets ("Song (Live)": song, live).
        internal static List<string> AllWords(string s) => Split(s ?? string.Empty);

        private static List<string> Split(string s)
        {
            s = s.Replace("&", " and ").Normalize(NormalizationForm.FormKD);
            var words = new List<string>();
            var word = new StringBuilder();
            foreach (var c in s)
            {
                if (char.IsLetterOrDigit(c))
                {
                    word.Append(char.ToLowerInvariant(c));
                }
                else if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c == '\'' || c == '’' || c == '‘' || c == '`')
                {
                    continue;
                }
                else if (word.Length > 0)
                {
                    words.Add(word.ToString());
                    word.Clear();
                }
            }

            if (word.Length > 0)
            {
                words.Add(word.ToString());
            }

            return words;
        }

        // True when every letter is Latin script (Basic Latin through Latin Extended-B, plus Latin
        // Extended Additional). Digits, spaces, punctuation and symbols are ignored.
        public static bool IsLatin(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return true;
            }

            foreach (var rune in text.EnumerateRunes())
            {
                if (Rune.IsLetter(rune) && !(rune.Value < 0x0250 || (rune.Value >= 0x1E00 && rune.Value <= 0x1EFF)))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
