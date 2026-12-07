using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;
using NLog;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // For a song whose Spotify album Lidarr's metadata doesn't know: an album of its artist (a
    // classical song's composer) that has the song, or for a soundtrack the album of that name by
    // whoever MusicBrainz files it under. The most likely ones are asked for their tracks, so only an
    // album with the song is ever added. One instance per Add: songs of one album ask only once.
    internal sealed class AlbumByTrack
    {
        private const int MaxAlbumsRead = 8;

        private static readonly Regex Bracketed = new Regex(@"[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);

        private static readonly Regex Soundtrack = new Regex(@"\b(soundtrack|sound track|ost|score)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // What soundtrack titles add to the work's name, each source in its own words.
        private static readonly HashSet<string> Filler = new HashSet<string>
        {
            "original", "game", "video", "videogame", "motion", "picture", "television", "tv", "series", "soundtrack",
            "sound", "track", "score", "ost", "music", "from", "the"
        };

        private static readonly Dictionary<string, string> Numerals = new Dictionary<string, string>
        {
            ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9"
        };

        private readonly ISearchForNewAlbum _search;
        private readonly IProvideAlbumInfo _info;
        private readonly Logger _logger;
        private readonly Dictionary<(string, string), List<Album>> _searches = new Dictionary<(string, string), List<Album>>();
        private readonly Dictionary<string, Result> _albums = new Dictionary<string, Result>();

        public AlbumByTrack(ISearchForNewAlbum search, IProvideAlbumInfo info, Logger logger)
        {
            _search = search;
            _info = info;
            _logger = logger;
        }

        public sealed class Result
        {
            public Album Album;
            public string ArtistMbid;
            public string ArtistName;
        }

        // The song may have an album to look for: its artist is known, or it is from a soundtrack.
        public static bool CanLook(PlaylistEntry song) => !string.IsNullOrEmpty(song.ArtistMbid) || IsSoundtrack(song);

        // By the album's title, or an album artist such as "EA Games Soundtrack".
        internal static bool IsSoundtrack(PlaylistEntry song) => IsSoundtrack(song.Album + " | " + song.AlbumArtist);

        internal static bool IsSoundtrack(string title) => Soundtrack.IsMatch(title ?? string.Empty);

        // Null: none of those read has the song. A failing metadata server throws.
        public Result Find(PlaylistEntry song)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrEmpty(song.ArtistMbid))
            {
                foreach (var query in Queries(song))
                {
                    // The first few of each search, so a later search gets its turn.
                    candidates.AddRange(Search(query, song.AlbumArtist)
                        .Where(a => a.ArtistMetadata?.Value?.ForeignArtistId == song.ArtistMbid && !candidates.Contains(a.ForeignAlbumId))
                        .Select(a => a.ForeignAlbumId)
                        .Distinct()
                        .Take(4)
                        .ToList());
                }
            }

            var found = FirstWith(song, candidates.Take(MaxAlbumsRead));
            if (found != null || !IsSoundtrack(song))
            {
                return found;
            }

            // By any artist: soundtracks are credited to a composer here, a studio there.
            var name = Name(song.Album);
            if (name.Length == 0)
            {
                return null;
            }

            // A numbered work is searched both ways: the search doesn't read "3" as "III". The metadata
            // server fails on some wordings, so a failed search leaves the others.
            var roman = string.Join(" ", name.Split(' ').Select(w => Numerals.FirstOrDefault(n => n.Value == w).Key ?? w));
            Exception failure = null;
            foreach (var query in new[] { name + " original soundtrack", roman + " original soundtrack", roman }.Distinct())
            {
                List<string> named;
                try
                {
                    named = Search(query, string.Empty).Where(a => Name(a.Title) == name && !candidates.Contains(a.ForeignAlbumId))
                        .Select(a => a.ForeignAlbumId).Distinct().Take(3).ToList();
                }
                catch (Exception ex)
                {
                    failure = ex;
                    continue;
                }

                found = FirstWith(song, named);
                if (found != null)
                {
                    return found;
                }
            }

            // Not "no album" while a search went unanswered.
            return failure == null ? null : throw failure;
        }

        private Result FirstWith(PlaylistEntry song, IEnumerable<string> ids)
        {
            Result otherForm = null;
            foreach (var id in ids)
            {
                if (!_albums.TryGetValue(id, out var read))
                {
                    _logger.Debug("Playlists: reading the tracks of album {0} for \"{1}\"", id, song.Title);
                    var info = _info.GetAlbumInfo(id);
                    _albums[id] = read = new Result
                    {
                        Album = info.Item2,
                        ArtistMbid = info.Item1,
                        ArtistName = info.Item3?.FirstOrDefault(m => m.ForeignArtistId == info.Item1)?.Name
                    };
                }

                if (read.Album.AlbumReleases?.Value?.Any(r => r.Tracks?.Value?.Any(t => PlaylistResolver.SameSong(song, t)) == true) == true)
                {
                    return read;
                }

                if (otherForm == null && read.Album.AlbumReleases?.Value?.Any(r => r.Tracks?.Value?.Any(t => PlaylistResolver.IsOtherForm(song, t)) == true) == true)
                {
                    otherForm = read;
                }
            }

            // No album has it as Spotify does: the first with another form of it.
            return otherForm;
        }

        private List<Album> Search(string title, string artist)
        {
            if (!_searches.TryGetValue((title, artist), out var result))
            {
                _searches[(title, artist)] = result = _search.SearchForNewAlbum(title, artist);
            }

            return result;
        }

        // The work a soundtrack is of: "Dark Souls 3 (Original Game Soundtrack)" and "DARK SOULS III
        // Original Soundtrack" are both "dark souls 3".
        internal static string Name(string album) => string.Join(" ", TrackMatch.Words(album)
            .Where(w => !Filler.Contains(w))
            .Select(w => Numerals.GetValueOrDefault(w, w)));

        // The Spotify album, the song, and for a classical piece its name and the work it is part of.
        internal static IEnumerable<string> Queries(PlaylistEntry song)
        {
            var queries = new List<string>();
            if (Classical.Is(song.Title, song.Album, song.Artists))
            {
                var composer = song.Artists[0];
                var colon = song.Title.LastIndexOf(':');
                if (colon > 0)
                {
                    queries.Add(string.Join(" ", Classical.Keys(song.Title.Substring(0, colon), composer)));
                }

                queries.Add(string.Join(" ", Classical.Keys(song.Title, composer)));
            }
            else
            {
                queries.Add(song.Title);
            }

            queries.Add(song.Album);

            // Without "(Original Motion Picture Soundtrack)" and the like, which MusicBrainz words differently.
            queries.Add(Bracketed.Replace(song.Album ?? string.Empty, " ").Trim());
            return queries.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct(StringComparer.OrdinalIgnoreCase);
        }
    }
}
