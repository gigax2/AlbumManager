using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Whether a downloaded file's name is that of a song. Having the title's words isn't enough ("Love
    // Me Again" has "Love"): the title must stand between the name's separators, with nothing beside it
    // but track numbers, the artist, words of the full title and notes like "320" or "remastered".
    internal static class FileTitle
    {
        private static readonly Regex Brackets = new Regex(@"[\(\[\{][^\)\]\}]*[\)\]\}]", RegexOptions.Compiled);
        private static readonly Regex Separators = new Regex(@"[-–—~|]", RegexOptions.Compiled);

        // A track number, also a vinyl side's ("a1"), a year or a bit rate.
        private static readonly Regex Number = new Regex(@"^[a-d]?\d+$", RegexOptions.Compiled);

        private static readonly HashSet<string> Notes = new HashSet<string>
        {
            "flac", "mp3", "m4a", "kbps", "320kbps", "24bit", "bit", "khz", "web", "cd", "vinyl", "remaster", "remastered",
            "original", "mix", "radio", "edit", "single", "album", "version", "explicit", "clean", "official", "audio", "video",
            "lyrics", "hq", "hd", "mono", "stereo"
        };

        // name: without folder and extension. title: the song's words without additions; full: all the
        // words of its title.
        public static bool Names(string name, List<string> title, List<string> artist, List<string> full)
        {
            if (title.Count == 0)
            {
                return false;
            }

            // Scene names ("01-artist-song_title-group": a number first, lower case, no spaces) end in the
            // group's tag.
            var scene = name.Length > 0 && char.IsDigit(name[0]) && !name.Contains(' ') && name == name.ToLowerInvariant();
            var parts = Separators.Split(Brackets.Replace(name, " ")).Select(TrackMatch.Words).Where(w => w.Count > 0).ToList();
            bool Before(string w) => Number.IsMatch(w) || artist.Contains(w);
            bool After(string w) => Before(w) || Notes.Contains(w) || PlaylistResolver.VersionWords.Contains(w) || full.Contains(w);
            bool Featuring(string w) => w == "feat" || w == "ft" || w == "featuring";
            bool Rest(IReadOnlyList<string> words)
            {
                var i = 0;
                while (i < words.Count && After(words[i]))
                {
                    i++;
                }

                return i == words.Count || Featuring(words[i]);
            }

            for (var first = 0; first < parts.Count; first++)
            {
                var words = new List<string>();
                for (var last = first; last < parts.Count; last++)
                {
                    words.AddRange(parts[last]);
                    var after = parts.Skip(last + 1).ToList();
                    if (!after.Select((p, i) => Rest(p) || (scene && i == after.Count - 1 && p.Count == 1)).All(x => x))
                    {
                        continue;
                    }

                    for (var at = 0; at + title.Count <= words.Count; at++)
                    {
                        if (words.Skip(at).Take(title.Count).SequenceEqual(title) && Rest(words.Skip(at + title.Count).ToList()))
                        {
                            return true;
                        }

                        if (!Before(words[at]))
                        {
                            break;
                        }
                    }
                }
            }

            return false;
        }
    }
}
