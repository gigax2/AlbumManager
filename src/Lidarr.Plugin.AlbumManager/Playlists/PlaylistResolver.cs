using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Where each playlist song stands in the library. Lidarr has no tracks outside albums, so a song is
    // found through its artist: the album Spotify lists (by MusicBrainz id), or any other album of the
    // artist with a file of the same song (another edition, a compilation) - then nothing needs to be
    // downloaded. Reads the library in a few queries: all artists, all albums, all monitored releases,
    // then only the tracks of the artists the playlists use.
    internal sealed class PlaylistResolver
    {
        // Spotify's and MusicBrainz' lengths of the same recording differ by a few seconds at most;
        // more is another version (live, edit, extended).
        private const int MaxLengthDifferenceMs = 10000;

        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly IReleaseService _releaseService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;

        private Dictionary<string, Artist> _artistsByMbid;
        private Dictionary<int, Artist> _artistsByMetadata;
        private Dictionary<string, List<Artist>> _artistsByName;
        private Dictionary<string, Album> _albumsByMbid;
        private Dictionary<int, Album> _albumsById;
        private Dictionary<int, int> _albumOfRelease;
        private readonly Dictionary<int, List<Song>> _songsByArtist = new Dictionary<int, List<Song>>();
        private readonly Dictionary<int, string> _paths = new Dictionary<int, string>();

        public PlaylistResolver(IArtistService artistService, IAlbumService albumService, IReleaseService releaseService,
                                ITrackService trackService, IMediaFileService mediaFileService)
        {
            _artistService = artistService;
            _albumService = albumService;
            _releaseService = releaseService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
        }

        // Fills Status, ArtistId, AlbumId, TrackId, TrackFileId, Path and OtherAlbum of every entry.
        // True when anything changed.
        public bool Resolve(IEnumerable<PlaylistEntry> entries)
        {
            var list = entries.ToList();
            if (list.Count == 0)
            {
                return false;
            }

            LoadLibrary();
            var found = list.Select(e => (Entry: e, Match: Find(e))).ToList();

            // File paths in one query.
            var fileIds = found.Where(f => f.Match.TrackFileId > 0 && !_paths.ContainsKey(f.Match.TrackFileId))
                .Select(f => f.Match.TrackFileId).Distinct().ToList();
            if (fileIds.Count > 0)
            {
                foreach (var file in _mediaFileService.ExistingFiles(fileIds))
                {
                    _paths[file.Id] = file.Path;
                }
            }

            var changed = false;
            foreach (var (entry, match) in found)
            {
                match.Path = match.TrackFileId > 0 && _paths.TryGetValue(match.TrackFileId, out var path) ? path : null;
                if (match.TrackFileId > 0 && match.Path == null)
                {
                    // The file went away since the tracks were read.
                    match.Status = EntryStatus.Missing;
                    match.TrackFileId = 0;
                }

                changed |= entry.Status != match.Status || entry.ArtistId != match.ArtistId || entry.AlbumId != match.AlbumId ||
                           entry.TrackId != match.TrackId || entry.TrackFileId != match.TrackFileId || entry.Path != match.Path ||
                           entry.OtherAlbum != match.OtherAlbum || entry.OtherVersionMs != match.OtherVersionMs;
                entry.Status = match.Status;
                entry.ArtistId = match.ArtistId;
                entry.AlbumId = match.AlbumId;
                entry.TrackId = match.TrackId;
                entry.TrackFileId = match.TrackFileId;
                entry.Path = match.Path;
                entry.OtherAlbum = match.OtherAlbum;
                entry.OtherVersionMs = match.OtherVersionMs;
            }

            return changed;
        }

        private void LoadLibrary()
        {
            if (_artistsByMbid != null)
            {
                return;
            }

            var artists = _artistService.GetAllArtists();
            _artistsByMbid = new Dictionary<string, Artist>(StringComparer.OrdinalIgnoreCase);
            _artistsByName = new Dictionary<string, List<Artist>>();
            foreach (var artist in artists)
            {
                var mbid = artist.Metadata?.Value?.ForeignArtistId;
                if (!string.IsNullOrEmpty(mbid))
                {
                    _artistsByMbid[mbid] = artist;
                }

                var key = NameKey(artist.Name);
                if (key.Length > 0)
                {
                    if (!_artistsByName.TryGetValue(key, out var same))
                    {
                        _artistsByName[key] = same = new List<Artist>();
                    }

                    same.Add(artist);
                }
            }

            _artistsByMetadata = artists.GroupBy(a => a.ArtistMetadataId).ToDictionary(g => g.Key, g => g.First());

            var albums = _albumService.GetAllAlbums();
            _albumsById = albums.ToDictionary(a => a.Id);
            _albumsByMbid = new Dictionary<string, Album>(StringComparer.OrdinalIgnoreCase);
            foreach (var album in albums.Where(a => !string.IsNullOrEmpty(a.ForeignAlbumId)))
            {
                _albumsByMbid[album.ForeignAlbumId] = album;
            }

            _albumOfRelease = _releaseService.GetAllReleases().Where(r => r.Monitored).ToDictionary(r => r.Id, r => r.AlbumId);
        }

        private Match Find(PlaylistEntry entry)
        {
            if (entry.Local)
            {
                return new Match { Status = EntryStatus.Unavailable };
            }

            _albumsByMbid.TryGetValue(entry.AlbumMbid ?? string.Empty, out var spotifyAlbum);
            var artists = ArtistsOf(entry, spotifyAlbum);
            if (artists.Count == 0)
            {
                return new Match
                {
                    Status = string.IsNullOrEmpty(entry.AlbumMbid) && string.IsNullOrEmpty(entry.ArtistMbid) ? EntryStatus.Unmapped : EntryStatus.NotInLibrary
                };
            }

            var song = Song.Of(entry.Title, entry.DurationMs);
            var candidates = artists.SelectMany(a => SongsOf(a.Id).Select(s => (Artist: a, Song: s)))
                .Where(c => SameSong(song, c.Song))
                .ToList();

            // A file of the song: on Spotify's album first, then the closest length.
            var withFile = candidates.Where(c => c.Song.Track.TrackFileId > 0)
                .OrderByDescending(c => spotifyAlbum != null && c.Song.AlbumId == spotifyAlbum.Id)
                .ThenBy(c => LengthDifference(song, c.Song))
                .FirstOrDefault();
            if (withFile.Song != null)
            {
                return new Match
                {
                    Status = EntryStatus.OnDisk,
                    ArtistId = withFile.Artist.Id,
                    AlbumId = withFile.Song.AlbumId,
                    TrackId = withFile.Song.Track.Id,
                    TrackFileId = withFile.Song.Track.TrackFileId,
                    OtherAlbum = spotifyAlbum == null || withFile.Song.AlbumId != spotifyAlbum.Id
                };
            }

            // No file: the song's track on Spotify's album, else on another album in the library.
            var track = candidates.OrderByDescending(c => spotifyAlbum != null && c.Song.AlbumId == spotifyAlbum.Id)
                .ThenBy(c => LengthDifference(song, c.Song))
                .FirstOrDefault();
            if (track.Song != null)
            {
                return new Match
                {
                    Status = EntryStatus.Missing,
                    ArtistId = track.Artist.Id,
                    AlbumId = track.Song.AlbumId,
                    TrackId = track.Song.Track.Id,
                    OtherAlbum = spotifyAlbum == null || track.Song.AlbumId != spotifyAlbum.Id
                };
            }

            // Spotify's album is in Lidarr with a song of the same title but another length.
            var otherVersion = spotifyAlbum == null ? null : artists.SelectMany(a => SongsOf(a.Id))
                .Where(s => s.AlbumId == spotifyAlbum.Id && SameSong(new Song { Words = song.Words, Versions = song.Versions }, s))
                .FirstOrDefault();

            return new Match
            {
                Status = EntryStatus.NotInLibrary,
                OtherVersionMs = otherVersion?.Duration ?? 0,
                ArtistId = (spotifyAlbum != null ? artists.FirstOrDefault(a => a.ArtistMetadataId == spotifyAlbum.ArtistMetadataId) : null)?.Id ?? artists[0].Id,
                AlbumId = spotifyAlbum?.Id ?? 0
            };
        }

        // The Lidarr artists the song may be filed under: the album's artist (by MusicBrainz id, else by
        // name), then the song's own artists by name (a featured artist's song on a compilation).
        private List<Artist> ArtistsOf(PlaylistEntry entry, Album spotifyAlbum)
        {
            var result = new List<Artist>();
            void Add(Artist a)
            {
                if (a != null && !result.Contains(a))
                {
                    result.Add(a);
                }
            }

            if (spotifyAlbum != null)
            {
                Add(_artistsByMetadata.GetValueOrDefault(spotifyAlbum.ArtistMetadataId));
            }

            if (!string.IsNullOrEmpty(entry.ArtistMbid) && _artistsByMbid.TryGetValue(entry.ArtistMbid, out var byId))
            {
                Add(byId);
            }

            foreach (var name in new[] { entry.AlbumArtist }.Concat(entry.Artists ?? new List<string>()))
            {
                if (_artistsByName.TryGetValue(NameKey(name), out var same))
                {
                    same.ForEach(Add);
                }
            }

            return result;
        }

        // The artist's tracks on the selected release of each album.
        private List<Song> SongsOf(int artistId)
        {
            if (_songsByArtist.TryGetValue(artistId, out var songs))
            {
                return songs;
            }

            songs = _trackService.GetTracksByArtist(artistId)
                .Where(t => _albumOfRelease.ContainsKey(t.AlbumReleaseId))
                .Select(t => new Song
                {
                    Track = t,
                    AlbumId = _albumOfRelease[t.AlbumReleaseId],
                    Words = TrackMatch.Words(t.Title),
                    Core = CoreWords(t.Title),
                    Versions = VersionsOf(t.Title),
                    Duration = t.Duration
                })
                .Where(s => _albumsById.ContainsKey(s.AlbumId))
                .ToList();
            _songsByArtist[artistId] = songs;
            return songs;
        }

        // Words naming another version of a song. "Edit", "mix", "extended" aren't: "Radio Edit" and
        // "Original Mix" are often the very version, and the length tells those apart.
        internal static readonly HashSet<string> VersionWords = new HashSet<string>
        {
            "remix", "remixes", "rmx", "live", "instrumental", "acapella", "acoustic", "karaoke", "cover", "demo",
            "bootleg", "mashup", "vip", "nightcore", "slowed", "sped", "reverb", "8d", "unplugged", "orchestral"
        };

        // The same title (one may carry an addition the other lacks: "Song - 2011 Remaster", "Song feat. X",
        // brackets; not just more words: "Love" isn't "Love Me Again"), the same version words ("Song
        // (X Remix)" isn't "Song"), and about the same length when both are known.
        private static bool SameSong(Song a, Song b)
        {
            var x = a.Words;
            var y = b.Words;
            if (x.Count == 0 || y.Count == 0)
            {
                return false;
            }

            var sameTitle = (x.SequenceEqual(y) || x.SequenceEqual(b.Core) || a.Core.SequenceEqual(y)) && a.Versions.SetEquals(b.Versions);
            return sameTitle && (a.Duration <= 0 || b.Duration <= 0 || Math.Abs(a.Duration - b.Duration) <= MaxLengthDifferenceMs);
        }

        // A playlist song against one of Lidarr's tracks, the same way (PlaylistAddService's release choice).
        internal static bool SameSong(PlaylistEntry entry, Track track) =>
            SameSong(Song.Of(entry.Title, entry.DurationMs), Song.Of(track.Title, track.Duration));

        // The version words of a title, brackets included ("Song (Slushii Remix)": remix).
        internal static HashSet<string> VersionsOf(string title) =>
            TrackMatch.AllWords(title).Where(VersionWords.Contains).Select(w => w == "remixes" || w == "rmx" ? "remix" : w).ToHashSet();

        private static readonly Regex Bracketed = new Regex(@"[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);
        private static readonly Regex Addition = new Regex(@"\s+[-–—]\s+.*$|\s+(feat\.?|ft\.|featuring)\s.*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // The title's words without what is added after a dash or "feat.".
        private static List<string> CoreWords(string title) => TrackMatch.Words(Addition.Replace(Bracketed.Replace(title ?? string.Empty, " "), string.Empty));

        private static int LengthDifference(Song a, Song b) =>
            a.Duration > 0 && b.Duration > 0 ? Math.Abs(a.Duration - b.Duration) : MaxLengthDifferenceMs;

        internal static string NameKey(string name) => string.Join(" ", TrackMatch.Words(name));

        private sealed class Song
        {
            public Track Track;
            public int AlbumId;
            public List<string> Words;
            public List<string> Core;
            public HashSet<string> Versions;
            public int Duration;

            public static Song Of(string title, int duration) =>
                new Song { Words = TrackMatch.Words(title), Core = CoreWords(title), Versions = VersionsOf(title), Duration = duration };
        }

        private sealed class Match
        {
            public string Status;
            public int ArtistId;
            public int AlbumId;
            public int TrackId;
            public int TrackFileId;
            public string Path;
            public bool OtherAlbum;
            public int OtherVersionMs;
        }
    }
}
