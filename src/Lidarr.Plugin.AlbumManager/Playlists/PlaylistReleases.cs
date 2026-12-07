using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Albums that are in Lidarr for playlist songs (added by Add, or of an artist it added; not
    // monitored): the release rules choose only among the releases with the most of those songs. Their
    // usual pick may lack them (an acoustic or other edition), and the song would never count as
    // downloaded.
    internal static class PlaylistReleases
    {
        // Album id -> the releases to choose among. Albums without such a limit aren't listed.
        public static Dictionary<int, HashSet<int>> Limits(IPlaylistStore store, ITrackService trackService,
            IEnumerable<(Album Album, Artist Artist, List<AlbumRelease> Releases)> albums)
        {
            var result = new Dictionary<int, HashSet<int>>();
            var open = albums.Where(a => !a.Album.Monitored && a.Releases.Count > 1).ToList();
            if (open.Count == 0)
            {
                return result;
            }

            var wanted = store.Read(d =>
            {
                var found = new List<(int AlbumId, List<AlbumRelease> Releases, List<PlaylistEntry> Songs)>();
                if (d.AddedAlbums.Count == 0 && d.AddedArtists.Count == 0)
                {
                    return found;
                }

                var addedAlbums = d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var addedArtists = d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var entries = d.Playlists.SelectMany(p => p.Tracks).ToList();
                var byId = entries.Where(t => t.AlbumId > 0).ToLookup(t => t.AlbumId);
                var byMbid = entries.Where(t => t.AlbumMbid != null).ToLookup(t => t.AlbumMbid, StringComparer.OrdinalIgnoreCase);
                foreach (var (album, artist, releases) in open)
                {
                    if (!addedAlbums.Contains(album.ForeignAlbumId) &&
                        !(artist.Metadata?.Value?.ForeignArtistId is string mbid && addedArtists.Contains(mbid)))
                    {
                        continue;
                    }

                    var songs = byId[album.Id].Concat(byMbid[album.ForeignAlbumId ?? string.Empty])
                        .GroupBy(t => t.SpotifyId ?? t.Title)
                        .Select(g => g.First().ForMatching())
                        .ToList();
                    if (songs.Count > 0)
                    {
                        found.Add((album.Id, releases, songs));
                    }
                }

                return found;
            });
            if (wanted.Count == 0)
            {
                return result;
            }

            var tracks = wanted.SelectMany(w => w.Releases.Select(r => r.Id)).Chunk(500)
                .SelectMany(ids => trackService.GetTracksByReleases(ids.ToList()))
                .ToLookup(t => t.AlbumReleaseId);
            foreach (var (albumId, releases, songs) in wanted)
            {
                var has = releases.ToDictionary(r => r.Id, r => songs.Count(s => tracks[r.Id].Any(t => PlaylistResolver.SameSong(s, t))));
                if (has.Values.Max() == 0)
                {
                    has = releases.ToDictionary(r => r.Id, r => songs.Count(s => tracks[r.Id].Any(t => PlaylistResolver.Matches(s, t))));
                }

                var most = has.Values.Max();
                if (most > 0)
                {
                    result[albumId] = has.Where(x => x.Value == most).Select(x => x.Key).ToHashSet();
                }
            }

            return result;
        }

        public static List<AlbumRelease> Within(this Dictionary<int, HashSet<int>> limits, int albumId, List<AlbumRelease> releases) =>
            limits.TryGetValue(albumId, out var ids) ? releases.Where(r => ids.Contains(r.Id)).ToList() : releases;
    }
}
