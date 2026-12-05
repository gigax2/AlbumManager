using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // For a song whose Spotify album Lidarr's metadata doesn't know: an album of its artist (a
    // classical song's composer) that has the song. The most likely ones by title are asked for their
    // tracks, so only an album with the song is ever added.
    internal static class AlbumByTrack
    {
        private const int MaxAlbumsRead = 8;

        private static readonly Regex Bracketed = new Regex(@"[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);

        // Null: none of those read has the song. A failing metadata server throws.
        public static Album Find(ISearchForNewAlbum search, IProvideAlbumInfo info, PlaylistEntry song, Logger logger)
        {
            if (string.IsNullOrEmpty(song.ArtistMbid))
            {
                return null;
            }

            var candidates = new List<string>();
            foreach (var query in Queries(song))
            {
                // The first few of each search, so a later search gets its turn.
                candidates.AddRange(search.SearchForNewAlbum(query, song.AlbumArtist)
                    .Where(a => a.ArtistMetadata?.Value?.ForeignArtistId == song.ArtistMbid && !candidates.Contains(a.ForeignAlbumId))
                    .Select(a => a.ForeignAlbumId)
                    .Distinct()
                    .Take(4)
                    .ToList());
            }

            logger.Debug("Playlists: reading the tracks of {0} albums for \"{1}\"", Math.Min(candidates.Count, MaxAlbumsRead), song.Title);
            foreach (var id in candidates.Take(MaxAlbumsRead))
            {
                var album = info.GetAlbumInfo(id).Item2;
                if (album.AlbumReleases?.Value?.Any(r => r.Tracks?.Value?.Any(t => PlaylistResolver.SameSong(song, t)) == true) == true)
                {
                    return album;
                }
            }

            return null;
        }

        // The Spotify album, the song, and for a classical piece its name and the work it is part of.
        private static IEnumerable<string> Queries(PlaylistEntry song)
        {
            var queries = new List<string>();
            if (Classical.Is(song.Title, song.Album, song.Artists))
            {
                var composer = song.Artists[0];
                var keys = Classical.Keys(song.Title, composer);
                var colon = song.Title.LastIndexOf(':');
                if (colon > 0)
                {
                    queries.Add(string.Join(" ", Classical.Keys(song.Title.Substring(0, colon), composer)));
                }

                queries.Add(string.Join(" ", keys));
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
