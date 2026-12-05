using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;
using NzbDrone.Core.MetadataSource;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Playlists page → Find album…: albums from Lidarr's metadata with their tracks, to pick the song
    // by hand when the automatic lookup found none.
    public class PlaylistAlbumChoice
    {
        public string AlbumMbid { get; set; }
        public string Title { get; set; }
        public string ArtistName { get; set; }
        public int? Year { get; set; }
        public List<PlaylistTrackChoice> Tracks { get; set; }
    }

    public class PlaylistTrackChoice
    {
        public string RecordingId { get; set; }
        public string Title { get; set; }
        public int DurationMs { get; set; }

        // How much it looks like the song: 0 not at all; title words in common, and the length.
        public double Score { get; set; }

        // Likely the song.
        public bool Matches { get; set; }
    }

    public class PlaylistPickRequest
    {
        public string SpotifyId { get; set; }
        public string AlbumMbid { get; set; }
        public string RecordingId { get; set; }
    }

    internal static class PlaylistAlbumSearch
    {
        private const int MaxAlbums = 10;

        private static readonly Regex Number = new Regex(@"\bno\.?\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Shared by unrelated titles: alone they make no match.
        private static readonly HashSet<string> Filler = new HashSet<string> { "a", "an", "the", "of", "and", "in", "on", "to" };

        public static List<PlaylistAlbumChoice> Find(ISearchForNewAlbum search, IProvideAlbumInfo info, PlaylistEntry song, string words)
        {
            Exception failure = null;
            var found = words.Length > 0
                ? search.SearchForNewAlbum(words, string.Empty).Select(a => (Id: a.ForeignAlbumId, Likeness: 0)).DistinctBy(a => a.Id).Take(MaxAlbums).ToList()
                : Candidates(search, song, ref failure);
            var result = new List<(PlaylistAlbumChoice Choice, int Likeness)>();
            foreach (var (id, likeness) in found)
            {
                try
                {
                    var choice = Read(info, id, song);
                    // Only the track that is the song, as far as title and length tell.
                    choice.Tracks = choice.Tracks.Where(t => t.Matches).OrderByDescending(t => t.Score).Take(1).ToList();
                    if (choice.Tracks.Count > 0)
                    {
                        result.Add((choice, likeness));
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            if (result.Count == 0 && failure != null)
            {
                throw failure;
            }

            // Stable: equally likely albums stay in the search's order.
            return result.OrderByDescending(a => a.Choice.Tracks[0].Score + a.Likeness).Select(a => a.Choice).ToList();
        }

        // Without words of the user's: all that is known of the song. Its album with and without its
        // artist (who may be filed under another name), a soundtrack's work, and the song itself.
        // The albums most like the song's (its name counts more than its artist) come first.
        private static List<(string Id, int Likeness)> Candidates(ISearchForNewAlbum search, PlaylistEntry song, ref Exception failure)
        {
            var artist = song.Artists?.FirstOrDefault() ?? song.AlbumArtist ?? string.Empty;
            var artists = (song.Artists ?? new List<string>()).Append(song.AlbumArtist).Select(PlaylistResolver.NameKey).ToHashSet();
            var name = AlbumByTrack.Name(song.Album);
            var queries = new List<(string Title, string Artist)>();
            foreach (var title in AlbumByTrack.Queries(song).Reverse())
            {
                queries.Add((title, artist));
                queries.Add((title, string.Empty));
            }

            if (AlbumByTrack.IsSoundtrack(song) && name.Length > 0)
            {
                queries.Add((name + " original soundtrack", string.Empty));
            }

            var found = new Dictionary<string, (int Likeness, int Order)>();
            foreach (var query in queries.Distinct())
            {
                try
                {
                    var rank = 0;
                    foreach (var album in search.SearchForNewAlbum(query.Title, query.Artist))
                    {
                        var by = album.ArtistMetadata?.Value;
                        var likeness = (name.Length > 0 && AlbumByTrack.Name(album.Title) == name ? 2 : 0) +
                                       (by != null && (by.ForeignArtistId == song.ArtistMbid || artists.Contains(PlaylistResolver.NameKey(by.Name))) ? 1 : 0);
                        // Of each search the first few, and any that is plainly like the song's.
                        if ((rank++ < 4 || likeness > 0) && !found.ContainsKey(album.ForeignAlbumId))
                        {
                            found[album.ForeignAlbumId] = (likeness, found.Count);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            return found.OrderByDescending(a => a.Value.Likeness).ThenBy(a => a.Value.Order).Take(MaxAlbums)
                .Select(a => (a.Key, a.Value.Likeness)).ToList();
        }

        // The album with the tracks of all its releases, each recording once.
        public static PlaylistAlbumChoice Read(IProvideAlbumInfo info, string albumMbid, PlaylistEntry song)
        {
            var data = info.GetAlbumInfo(albumMbid);
            var album = data.Item2;
            var title = TrackMatch.AllWords(song.Title).ToHashSet();
            var numbered = Number.Match(song.Title ?? string.Empty);
            var number = numbered.Success ? numbered.Groups[1].Value : null;
            var tracks = (album.AlbumReleases?.Value ?? new List<NzbDrone.Core.Music.AlbumRelease>())
                .OrderByDescending(r => r.TrackCount)
                .SelectMany(r => r.Tracks?.Value ?? new List<NzbDrone.Core.Music.Track>())
                .GroupBy(t => t.ForeignRecordingId ?? t.Title)
                .Select(g => g.First())
                .Select(t =>
                {
                    var theirs = TrackMatch.AllWords(t.Title).ToHashSet();
                    var common = theirs.Count == 0 || title.Count == 0 ? 0 : 2.0 * title.Count(theirs.Contains) / (title.Count + theirs.Count);
                    var difference = t.Duration > 0 && song.DurationMs > 0 ? Math.Abs(t.Duration - song.DurationMs) : int.MaxValue;
                    return new PlaylistTrackChoice
                    {
                        RecordingId = t.ForeignRecordingId,
                        Title = t.Title,
                        DurationMs = t.Duration,
                        // A numbered piece ("No. 5") must carry its number. Else much of the title,
                        // with less of it the nearer length.
                        Matches = (number == null || theirs.Contains(number)) &&
                                  (common >= 0.8 || common >= 0.5 && difference <= 30000 || common >= 0.2 && difference <= 3000 && title.Any(w => !Filler.Contains(w) && theirs.Contains(w))),
                        Score = Math.Round(common + (difference <= 3000 ? 0.6 : difference <= 10000 ? 0.3 : 0), 3)
                    };
                })
                .ToList();
            return new PlaylistAlbumChoice
            {
                AlbumMbid = album.ForeignAlbumId,
                Title = album.Title,
                ArtistName = data.Item3?.FirstOrDefault(m => m.ForeignArtistId == data.Item1)?.Name,
                Year = album.ReleaseDate?.Year,
                Tracks = tracks
            };
        }
    }
}
