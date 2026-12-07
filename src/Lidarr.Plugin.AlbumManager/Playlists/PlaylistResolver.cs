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
        private readonly Dictionary<int, ILookup<int, Track>> _releaseTracks = new Dictionary<int, ILookup<int, Track>>();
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
                           entry.OtherAlbum != match.OtherAlbum || entry.OtherVersionMs != match.OtherVersionMs ||
                           entry.RecordingId != match.RecordingId;
                entry.Status = match.Status;
                entry.ArtistId = match.ArtistId;
                entry.AlbumId = match.AlbumId;
                entry.TrackId = match.TrackId;
                entry.TrackFileId = match.TrackFileId;
                entry.Path = match.Path;
                entry.OtherAlbum = match.OtherAlbum;
                entry.OtherVersionMs = match.OtherVersionMs;
                entry.RecordingId = match.RecordingId;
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

            // A manual link counts while its file is there; else the song is matched as usual.
            if (entry.Link != null && FindLinked(entry) is Match linked)
            {
                return linked;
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

            var song = Song.Of(entry);
            var candidates = artists.SelectMany(a => SongsOf(a.Id).Select(s => (Artist: a, Song: s)))
                .Where(c => SameSong(song, c.Song) ||
                            song.Composer != null && IsComposer(c.Artist, entry) && SamePiece(song, c.Song))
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

            // Else a file of it in another form. Not for classical pieces (their own rules above), and
            // not among Various Artists' tracks, where the title alone says little.
            var otherForms = song.Composer != null
                ? new List<(Artist Artist, Song Song)>()
                : artists.Where(a => NameKey(a.Name) != "various artists")
                    .SelectMany(a => SongsOf(a.Id).Select(s => (Artist: a, Song: s)))
                    .Where(c => OtherForm.Same(song.Title, song.Duration, c.Song.Title, c.Song.Duration))
                    .OrderByDescending(c => spotifyAlbum != null && c.Song.AlbumId == spotifyAlbum.Id)
                    .ThenByDescending(c => c.Song.Versions.SetEquals(song.Versions))
                    .ThenBy(c => LengthDifference(song, c.Song))
                    .ToList();
            var otherFile = otherForms.FirstOrDefault(c => c.Song.Track.TrackFileId > 0);
            if (otherFile.Song != null)
            {
                return InOtherForm(EntryStatus.OnDisk, otherFile.Artist, otherFile.Song, spotifyAlbum);
            }

            if (candidates.Count == 0 && spotifyAlbum != null && FindByOtherRelease(entry, song, spotifyAlbum, artists) is Match renamed)
            {
                return renamed;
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

            // Spotify's album has it in another form, without a file: that is the one to download.
            var otherTrack = otherForms.FirstOrDefault(c => spotifyAlbum != null && c.Song.AlbumId == spotifyAlbum.Id);
            if (otherTrack.Song != null)
            {
                return InOtherForm(EntryStatus.Missing, otherTrack.Artist, otherTrack.Song, spotifyAlbum);
            }

            // Spotify's album is in Lidarr with a song of the same title but too different a length.
            var otherVersion = spotifyAlbum == null ? null : artists.SelectMany(a => SongsOf(a.Id))
                .Where(s => s.AlbumId == spotifyAlbum.Id && SameSong(song.OfAnyLength(), s))
                .FirstOrDefault();

            return new Match
            {
                Status = EntryStatus.NotInLibrary,
                OtherVersionMs = otherVersion?.Duration ?? 0,
                ArtistId = (spotifyAlbum != null ? artists.FirstOrDefault(a => a.ArtistMetadataId == spotifyAlbum.ArtistMetadataId) : null)?.Id ?? artists[0].Id,
                AlbumId = spotifyAlbum?.Id ?? 0
            };
        }

        private static Match InOtherForm(string status, Artist artist, Song track, Album spotifyAlbum) => new Match
        {
            Status = status,
            ArtistId = artist.Id,
            AlbumId = track.AlbumId,
            TrackId = track.Track.Id,
            TrackFileId = status == EntryStatus.OnDisk ? track.Track.TrackFileId : 0,
            OtherAlbum = spotifyAlbum == null || track.AlbumId != spotifyAlbum.Id,
            OtherVersionMs = track.Duration
        };

        // By MusicBrainz id: Lidarr may have the composer's name in their own script.
        private static bool IsComposer(Artist artist, PlaylistEntry entry) =>
            NameKey(artist.Name) == NameKey(entry.Artists[0]) ||
            entry.ArtistMbid != null && string.Equals(artist.Metadata?.Value?.ForeignArtistId, entry.ArtistMbid, StringComparison.OrdinalIgnoreCase);

        // The song under this title on another release of Spotify's album, when the selected one titles
        // it differently (a Japanese edition and its romanized one): the selected release's track of the
        // same recording, position or length (TrackMatch, as when files move between releases).
        private Match FindByOtherRelease(PlaylistEntry entry, Song song, Album album, List<Artist> artists)
        {
            var artist = artists.FirstOrDefault(a => a.ArtistMetadataId == album.ArtistMetadataId);
            if (artist == null)
            {
                return null;
            }

            if (!_releaseTracks.TryGetValue(album.Id, out var releases))
            {
                var ids = _releaseService.GetReleasesByAlbum(album.Id).Select(r => r.Id).ToList();
                _releaseTracks[album.Id] = releases = _trackService.GetTracksByReleases(ids).ToLookup(t => t.AlbumReleaseId);
            }

            var selected = SongsOf(artist.Id).Where(s => s.AlbumId == album.Id).Select(s => s.Track).ToList();
            if (selected.Count == 0)
            {
                return null;
            }

            var ordered = TrackMatch.Ordered(selected);
            foreach (var release in releases.Where(r => r.Key != selected[0].AlbumReleaseId))
            {
                var named = release.Where(t => SameSong(song, Song.Of(entry, t)) || song.Composer == null && OtherForm.Same(song.Title, song.Duration, t.Title, t.Duration)).ToList();
                if (named.Count == 0)
                {
                    continue;
                }

                var map = TrackMatch.Map(TrackMatch.Ordered(release), ordered);
                foreach (var other in named)
                {
                    var track = map.TryGetValue(other.Id, out var id) ? selected.First(t => t.Id == id) : null;
                    if (track != null && Math.Abs(track.Duration - song.Duration) <= MaxLengthDifferenceMs)
                    {
                        return new Match
                        {
                            Status = track.TrackFileId > 0 ? EntryStatus.OnDisk : EntryStatus.Missing,
                            ArtistId = artist.Id,
                            AlbumId = album.Id,
                            TrackId = track.Id,
                            TrackFileId = track.TrackFileId,
                            RecordingId = track.ForeignRecordingId
                        };
                    }
                }
            }

            return null;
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

        // A song linked by hand: its track on the linked album, whatever the names and lengths say. Null
        // when that track has no file (any more).
        private Match FindLinked(PlaylistEntry entry)
        {
            if (!_albumsByMbid.TryGetValue(entry.Link.AlbumMbid ?? string.Empty, out var album) ||
                !_artistsByMetadata.TryGetValue(album.ArtistMetadataId, out var artist))
            {
                return null;
            }

            var tracks = SongsOf(artist.Id).Where(s => s.AlbumId == album.Id).Select(s => s.Track).ToList();
            var track = LinkedTrack(entry.Link, tracks.Where(t => t.TrackFileId > 0).ToList()) ??
                        (entry.Link.Picked ? LinkedTrack(entry.Link, tracks) : null);
            return track == null ? null : new Match
            {
                Status = track.TrackFileId > 0 ? EntryStatus.OnDisk : EntryStatus.Missing,
                ArtistId = artist.Id,
                AlbumId = album.Id,
                TrackId = track.Id,
                TrackFileId = track.TrackFileId,
                OtherAlbum = !string.Equals(entry.AlbumMbid, album.ForeignAlbumId, StringComparison.OrdinalIgnoreCase)
            };
        }

        // The linked track among these (of the linked album): the picked recording, else the same title
        // and length (another release's recording of it).
        private static Track LinkedTrack(ManualLink link, IReadOnlyCollection<Track> tracks)
        {
            var title = TrackMatch.AllWords(link.TrackTitle);
            return tracks.FirstOrDefault(t => link.RecordingId != null && t.ForeignRecordingId == link.RecordingId) ??
                   tracks.FirstOrDefault(t => TrackMatch.AllWords(t.Title).SequenceEqual(title) &&
                                              (t.Duration <= 0 || link.DurationMs <= 0 || Math.Abs(t.Duration - link.DurationMs) <= MaxLengthDifferenceMs));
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
                    Title = t.Title,
                    Words = TrackMatch.Words(t.Title),
                    Core = CoreWords(t.Title),
                    Versions = VersionsOf(t.Title),
                    Duration = t.Duration,
                    Byline = BylineOf(t.Title),
                    PerformanceAlbum = _albumsById.TryGetValue(_albumOfRelease[t.AlbumReleaseId], out var album) && IsPerformanceAlbum(album.Title)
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

        // Words a song on an "Unplugged" or "Live at …" album may carry or leave out: the album says it.
        private static readonly string[] PerformanceWords = { "live", "acoustic", "unplugged" };

        private static bool IsPerformanceAlbum(string title) => VersionsOf(title).Overlaps(PerformanceWords);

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

            bool SameWords(List<string> words, List<string> core) => x.SequenceEqual(words) || x.SequenceEqual(core) || a.Core.SequenceEqual(words);

            // "Pachelbel: Canon in D" is the song's "Canon in D" when Pachelbel is one of its artists.
            var byline = b.Byline != null && a.Artists != null && b.Byline.Value.Name.All(a.Artists.Contains);
            var sameVersion = a.PerformanceAlbum && b.PerformanceAlbum
                ? a.Versions.Except(PerformanceWords).ToHashSet().SetEquals(b.Versions.Except(PerformanceWords))
                : a.Versions.SetEquals(b.Versions);
            // 'Battlefield 4 "Warsaw" Theme' on the album "Battlefield 4" is its "Warsaw Theme", at the
            // same length.
            var prefixed = a.WithoutAlbum != null && a.Duration > 0 && b.Duration > 0 && a.WithoutAlbum.SequenceEqual(y);
            var sameTitle = (prefixed || SameWords(y, b.Core) || byline && SameWords(b.Byline.Value.Words, b.Byline.Value.Core)) && sameVersion;
            return sameTitle && (a.Duration <= 0 || b.Duration <= 0 || Math.Abs(a.Duration - b.Duration) <= MaxLengthDifferenceMs);
        }

        // A playlist song against one of Lidarr's tracks, the same way (PlaylistAddService's release choice).
        internal static bool SameSong(PlaylistEntry entry, Track track) =>
            entry.Link != null && LinkedTrack(entry.Link, new[] { track }) != null ||
            entry.RecordingId != null && entry.RecordingId == track.ForeignRecordingId ||
            SameSong(Song.Of(entry), Song.Of(entry, track)) ||
            Song.Of(entry).Composer != null && SamePiece(Song.Of(entry), Song.Of(entry, track));

        // The song, or else another form of it (OtherForm).
        internal static bool Matches(PlaylistEntry entry, Track track) => SameSong(entry, track) || IsOtherForm(entry, track);

        internal static bool IsOtherForm(PlaylistEntry entry, Track track) =>
            Song.Of(entry).Composer == null && OtherForm.Same(entry.Title, entry.DurationMs, track.Title, track.Duration);

        // The song's tracks among these: as Spotify has it, else its other forms.
        internal static List<Track> TracksOf(PlaylistEntry entry, IReadOnlyCollection<Track> tracks)
        {
            var exact = tracks.Where(t => SameSong(entry, t)).ToList();
            return exact.Count > 0 ? exact : tracks.Where(t => IsOtherForm(entry, t)).ToList();
        }

        private static bool SamePiece(Song song, Song track) =>
            song.Versions.SetEquals(track.Versions) && Classical.SameLength(song.Duration, track.Duration) &&
            Classical.SamePiece(song.Title, song.Composer, track.Title);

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

        // A title that starts with a name and a colon: the name, and the title after it.
        private static (List<string> Name, List<string> Words, List<string> Core)? BylineOf(string title)
        {
            var colon = title?.IndexOf(": ", StringComparison.Ordinal) ?? -1;
            if (colon <= 0)
            {
                return null;
            }

            var name = TrackMatch.Words(title.Substring(0, colon));
            var rest = title.Substring(colon + 2);
            return name.Count == 0 ? null : (name, TrackMatch.Words(rest), CoreWords(rest));
        }

        internal static string NameKey(string name) => string.Join(" ", TrackMatch.Words(name));

        private sealed class Song
        {
            public Track Track;
            public string Title;

            // A playlist song's: its title's words after the album's name in front, if two or more are left.
            public List<string> WithoutAlbum;

            // A classical playlist song's (Classical.Is).
            public string Composer;
            public int AlbumId;
            public List<string> Words;
            public List<string> Core;
            public HashSet<string> Versions;
            public int Duration;
            public bool PerformanceAlbum;

            // A playlist song's: the words of its artists' names.
            public HashSet<string> Artists;

            // A library track's (BylineOf).
            public (List<string> Name, List<string> Words, List<string> Core)? Byline;

            public static Song Of(PlaylistEntry entry) => new Song
            {
                Title = entry.Title,
                WithoutAlbum = After(TrackMatch.Words(entry.Album), TrackMatch.Words(entry.Title.Replace("\"", " "))),
                Composer = Classical.Is(entry.Title, entry.Album, entry.Artists) ? entry.Artists[0] : null,
                Words = TrackMatch.Words(entry.Title),
                Core = CoreWords(entry.Title),
                Versions = VersionsOf(entry.Title),
                Duration = entry.DurationMs,
                PerformanceAlbum = IsPerformanceAlbum(entry.Album),
                Artists = (entry.Artists ?? new List<string>()).Append(entry.AlbumArtist).SelectMany(n => TrackMatch.Words(n)).ToHashSet()
            };

            // A track of one of the releases of the song's own album, as far as the album's title goes.
            public static Song Of(PlaylistEntry entry, Track track) => new Song
            {
                Title = track.Title,
                Words = TrackMatch.Words(track.Title),
                Core = CoreWords(track.Title),
                Versions = VersionsOf(track.Title),
                Duration = track.Duration,
                PerformanceAlbum = IsPerformanceAlbum(entry.Album),
                Byline = BylineOf(track.Title)
            };

            private static List<string> After(List<string> album, List<string> title) =>
                album.Count > 0 && title.Count >= album.Count + 2 && title.Take(album.Count).SequenceEqual(album)
                    ? title.Skip(album.Count).ToList()
                    : null;

            public Song OfAnyLength()
            {
                var copy = (Song)MemberwiseClone();
                copy.Duration = 0;
                return copy;
            }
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

            // Set when the track was found under another release's title.
            public string RecordingId;
        }
    }
}
