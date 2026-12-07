using Lidarr.Plugin.AlbumManager.Rules;
using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Commands;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.Tags;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Before a playlist song's search: the albums (and artists) of playlist songs that aren't in Lidarr.
    public class AddPlaylistSongsCommand : Command
    {
        // The playlist (Spotify id); TrackIds: its songs to add (Spotify ids), empty: all that can be.
        public string PlaylistId { get; set; }
        public List<string> TrackIds { get; set; } = new List<string>();

        // Also search the songs once they are in Lidarr.
        public bool Search { get; set; }

        public override bool SendUpdatesToClient => true;

        // One at a time: two adding the same new artist would collide.
        public override bool IsTypeExclusive => true;
    }

    // Adds what a playlist song needs as Lidarr's import lists add albums, but unmonitored: the album
    // as a manual addition (a refresh never removes it, whatever the metadata profile), its artist if
    // new (unmonitored, no new albums monitored, tagged "playlist", metadata profile "None"), with the
    // list's root folder and quality profile. Nothing is searched. After Lidarr's refresh, an added album whose selected release
    // lacks the song is moved to a release that has it.
    public class PlaylistAddService : IExecute<AddPlaylistSongsCommand>,
                                      IHandle<AlbumInfoRefreshedEvent>
    {
        public const string Tag = "playlist";

        private readonly IPlaylistStore _store;
        private readonly IImportListRepository _importLists;
        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly IAddAlbumService _addAlbumService;
        private readonly IAddArtistService _addArtistService;
        private readonly IReleaseService _releaseService;
        private readonly ITrackService _trackService;
        private readonly IReleaseRulesService _releaseRules;
        private readonly ITagService _tagService;
        private readonly ISearchForNewAlbum _albumSearch;
        private readonly IProvideAlbumInfo _albumInfo;
        private readonly IMetadataProfileService _metadataProfiles;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public PlaylistAddService(IPlaylistStore store,
                                  IImportListRepository importLists,
                                  IArtistService artistService,
                                  IAlbumService albumService,
                                  IAddAlbumService addAlbumService,
                                  IAddArtistService addArtistService,
                                  IReleaseService releaseService,
                                  ITrackService trackService,
                                  IReleaseRulesService releaseRules,
                                  ITagService tagService,
                                  ISearchForNewAlbum albumSearch,
                                  IProvideAlbumInfo albumInfo,
                                  IMetadataProfileService metadataProfiles,
                                  IManageCommandQueue commandQueue,
                                  Logger logger)
        {
            _store = store;
            _importLists = importLists;
            _artistService = artistService;
            _albumService = albumService;
            _addAlbumService = addAlbumService;
            _addArtistService = addArtistService;
            _releaseService = releaseService;
            _trackService = trackService;
            _releaseRules = releaseRules;
            _tagService = tagService;
            _albumSearch = albumSearch;
            _albumInfo = albumInfo;
            _metadataProfiles = metadataProfiles;
            _commandQueue = commandQueue;
            _logger = logger;
        }

        // A song can be added when its album isn't in Lidarr and Lidarr's metadata knows the album or at
        // least its artist.
        public static bool CanAdd(PlaylistEntry t) =>
            (t.Status == EntryStatus.NotInLibrary || t.Status == EntryStatus.Unmapped) && !t.Local && t.AlbumId == 0 &&
            (t.AlbumMbid != null || !t.NoAlbum && AlbumByTrack.CanLook(t));

        public void Execute(AddPlaylistSongsCommand message)
        {
            var wanted = (message.TrackIds ?? new List<string>()).ToHashSet();
            var (listId, songs) = _store.Read(d =>
            {
                var p = d.Playlists.FirstOrDefault(x => x.SpotifyId == message.PlaylistId);
                return p == null
                    ? (0, new List<PlaylistEntry>())
                    : (p.ListId, p.Tracks.Where(t => CanAdd(t) && (wanted.Count == 0 || wanted.Contains(t.SpotifyId)))
                        .Select(t => new PlaylistEntry
                        {
                            SpotifyId = t.SpotifyId,
                            Title = t.Title,
                            Artists = t.Artists,
                            DurationMs = t.DurationMs,
                            Album = t.Album,
                            AlbumSpotifyId = t.AlbumSpotifyId,
                            AlbumArtist = t.AlbumArtist,
                            AlbumMbid = t.AlbumMbid,
                            ArtistMbid = t.ArtistMbid,
                            Link = t.Link
                        }).ToList());
            });
            if (songs.Count == 0)
            {
                _logger.ProgressInfo("Playlists: nothing to add");
                return;
            }

            var list = _importLists.All().FirstOrDefault(l => l.Id == listId);
            if (list == null || string.IsNullOrWhiteSpace(list.RootFolderPath) || list.ProfileId == 0 || list.MetadataProfileId == 0)
            {
                throw new InvalidOperationException("The playlist's import list needs a root folder, a quality profile and a metadata profile (Settings → Import Lists)");
            }

            // Picked by hand: that album, under its own artist.
            foreach (var s in songs.Where(s => s.Link?.Picked == true))
            {
                s.AlbumMbid = s.Link.AlbumMbid;
                s.ArtistMbid = s.Link.ArtistMbid;
                s.AlbumArtist = s.Link.ArtistName ?? s.AlbumArtist;
            }

            var found = FindAlbums(songs);
            var (byTrack, without, unanswered) = FindByTracks(songs);
            var tagId = _tagService.Add(new NzbDrone.Core.Tags.Tag { Label = Tag }).Id;
            var known = _artistService.GetAllArtists().Select(a => a.Id).ToHashSet();
            var addedAlbums = new List<string>();
            var addedArtists = new List<string>();
            var refresh = new HashSet<int>();
            var failed = new List<string>();

            // Songs whose album or artist couldn't be added: no "Adding…" for them, Add stays offered.
            var failedSongs = new HashSet<string>();

            // Albums first: adding one adds its artist when needed.
            var albums = songs.Where(s => s.AlbumMbid != null).GroupBy(s => s.AlbumMbid).ToList();
            var done = 0;
            foreach (var group in albums)
            {
                _logger.ProgressInfo($"Playlists: adding albums, {++done} of {albums.Count}");
                var song = group.First();
                try
                {
                    var existing = _albumService.FindById(group.Key);
                    if (existing != null)
                    {
                        // In Lidarr after all (added meanwhile): the next look at the library finds it.
                        continue;
                    }

                    var artist = (song.ArtistMbid != null ? _artistService.FindById(song.ArtistMbid) : null) ?? NewArtist(song, list, tagId);
                    var album = _addAlbumService.AddAlbum(new Album
                    {
                        ForeignAlbumId = group.Key,
                        Monitored = false,
                        AnyReleaseOk = true,
                        Artist = artist,
                        AddOptions = new AddAlbumOptions { SearchForNewAlbum = false }
                    }, false);
                    addedAlbums.Add(album.ForeignAlbumId);
                    var artistId = album.Artist.Value.Id;
                    if (known.Add(artistId))
                    {
                        addedArtists.Add(album.Artist.Value.ForeignArtistId);
                    }

                    refresh.Add(artistId);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: album {0} (\"{1}\") could not be added", group.Key, song.Title);
                    failed.Add(song.Title);
                    failedSongs.UnionWith(group.Select(s => s.SpotifyId));
                }
            }

            failedSongs.UnionWith(without);
            failedSongs.UnionWith(unanswered);

            var now = DateTime.UtcNow;
            _store.Update(d =>
            {
                d.AddedAlbums.AddRange(addedAlbums.Where(id => !d.AddedAlbums.Contains(id)));
                d.AddedArtists.AddRange(addedArtists.Where(id => !d.AddedArtists.Contains(id)));

                // Albums found by title: from now on as if Lidarr's Spotify lookup had known them.
                foreach (var (spotifyId, mbid) in found)
                {
                    d.SpotifyMap[spotifyId] = new SpotifyMapping { Mbid = mbid, At = now };
                    foreach (var t in d.Playlists.SelectMany(p => p.Tracks).Where(t => t.AlbumSpotifyId == spotifyId))
                    {
                        t.AlbumMbid = mbid;
                    }
                }

                foreach (var stale in d.Adding.Where(kv => now - kv.Value > PlaylistData.AddingFor).Select(kv => kv.Key).ToList())
                {
                    d.Adding.Remove(stale);
                }

                foreach (var (songId, mbid) in byTrack)
                {
                    d.FoundAlbums[songId] = mbid;
                    d.NoAlbum.Remove(songId);
                    foreach (var t in d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId == songId))
                    {
                        t.AlbumMbid = mbid;
                    }
                }

                foreach (var songId in without)
                {
                    d.NoAlbum[songId] = now;
                    foreach (var t in d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId == songId))
                    {
                        t.NoAlbum = true;
                    }
                }

                foreach (var s in songs.Where(s => !failedSongs.Contains(s.SpotifyId)))
                {
                    d.Adding[s.SpotifyId] = now;
                    if (message.Search)
                    {
                        d.SearchAfterAdd[s.SpotifyId] = now;
                    }
                }

                return (true, true);
            });

            if (refresh.Count > 0)
            {
                // As Lidarr's import list sync: the new artists' albums, tracks and releases.
                _commandQueue.Push(new BulkRefreshArtistCommand(refresh.ToList(), addedArtists.Count > 0));
            }

            var text = $"Playlists: added {addedAlbums.Count} album{(addedAlbums.Count == 1 ? "" : "s")}" +
                       (addedArtists.Count > 0 ? $" and {addedArtists.Count} new artist{(addedArtists.Count == 1 ? "" : "s")}" : "") +
                       (without.Count > 0 ? $"; no album with the song found for {without.Count}" : "") +
                       (unanswered.Count > 0 ? $"; the metadata server didn't answer for {unanswered.Count}" : "") +
                       (failed.Count > 0 ? $"; {failed.Count} failed (see the log): {string.Join(", ", failed.Take(5))}" : "");
            _logger.ProgressInfo(text);
        }

        // Songs whose Spotify album has no MusicBrainz id yet: looked up by name (AlbumByName). Sets
        // AlbumMbid; returns Spotify album id -> MusicBrainz id.
        private Dictionary<string, string> FindAlbums(List<PlaylistEntry> songs)
        {
            var found = new Dictionary<string, string>();
            foreach (var group in songs.Where(s => s.AlbumMbid == null && !string.IsNullOrEmpty(s.Album) && s.AlbumSpotifyId != null)
                         .GroupBy(s => s.AlbumSpotifyId))
            {
                var song = group.First();
                try
                {
                    var album = AlbumByName.Find(_albumSearch, song);
                    if (album == null)
                    {
                        continue;
                    }

                    found[group.Key] = album.ForeignAlbumId;
                    foreach (var s in group)
                    {
                        s.AlbumMbid = album.ForeignAlbumId;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: looking for album \"{0}\" by {1} failed", song.Album, song.AlbumArtist);
                }
            }

            return found;
        }

        // Songs still without an album: one of the artist that has the song (AlbumByTrack). Sets
        // AlbumMbid. Returns the finds (song id -> album id), the songs without one, and those that
        // couldn't be looked up.
        private (Dictionary<string, string> Found, List<string> Without, List<string> Unanswered) FindByTracks(List<PlaylistEntry> songs)
        {
            var found = new Dictionary<string, string>();
            var without = new List<string>();
            var unanswered = new List<string>();
            var left = songs.Where(s => s.AlbumMbid == null && s.SpotifyId != null).ToList();
            var done = 0;
            var lookup = new AlbumByTrack(_albumSearch, _albumInfo, _logger);
            foreach (var song in left)
            {
                _logger.ProgressInfo($"Playlists: looking for an album with the song, {++done} of {left.Count}");
                try
                {
                    var result = lookup.Find(song);
                    if (result == null)
                    {
                        _logger.Info("Playlists: no album with \"{0}\" by {1} found", song.Title, song.AlbumArtist);
                        without.Add(song.SpotifyId);
                        continue;
                    }

                    _logger.Info("Playlists: \"{0}\" is on \"{1}\" by {2}", song.Title, result.Album.Title, result.ArtistName);

                    // The album's artist, who for a soundtrack may be another than Spotify's.
                    song.ArtistMbid = result.ArtistMbid;
                    song.AlbumArtist = result.ArtistName ?? song.AlbumArtist;
                    song.AlbumMbid = result.Album.ForeignAlbumId;
                    found[song.SpotifyId] = result.Album.ForeignAlbumId;
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: looking for an album with \"{0}\" failed", song.Title);
                    unanswered.Add(song.SpotifyId);
                }
            }

            return (found, without, unanswered);
        }

        // A new artist gets Lidarr's "None" metadata profile: only the albums added for songs come in,
        // not the whole discography. (The list's profile where "None" is gone.)
        private Artist NewArtist(PlaylistEntry song, ImportListDefinition list, int tagId)
        {
            var tags = new HashSet<int>(list.Tags ?? new HashSet<int>()) { tagId };
            return new Artist
            {
                Metadata = new ArtistMetadata
                {
                    ForeignArtistId = song.ArtistMbid,
                    Name = song.AlbumArtist
                },
                Monitored = false,
                MonitorNewItems = NewItemMonitorTypes.None,
                RootFolderPath = list.RootFolderPath,
                QualityProfileId = list.ProfileId,
                MetadataProfileId = _metadataProfiles.All().FirstOrDefault(p => p.Name == "None")?.Id ?? list.MetadataProfileId,
                Tags = tags,
                AddOptions = new AddArtistOptions
                {
                    Monitor = MonitorTypes.None,
                    Monitored = false,
                    SearchForMissingAlbums = false
                }
            };
        }

        // ------------------------------------------------------------ release with the song

        // After an artist's refresh: each album the playlists added whose selected release lacks one of
        // its playlist songs moves to the release with the most of them (the current one on a tie, then
        // an official one, then the shortest). The release rules leave it there: choosing a release
        // other than their pick turns its Auto Release off.
        public void Handle(AlbumInfoRefreshedEvent message)
        {
            try
            {
                // All the artist's albums: one added just before the refresh isn't among the changed ones.
                var refreshed = _albumService.GetAlbumsByArtistMetadataId(message.Artist.ArtistMetadataId);
                var ids = refreshed.Select(a => a.ForeignAlbumId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var songsByAlbum = _store.Read(d =>
                {
                    var ours = d.AddedAlbums.Where(ids.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    return ours.Count == 0
                        ? new Dictionary<string, List<PlaylistEntry>>()
                        : d.Playlists.SelectMany(p => p.Tracks)
                            .Where(t => t.AlbumMbid != null && ours.Contains(t.AlbumMbid))
                            .GroupBy(t => t.AlbumMbid, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.Select(t => t.ForMatching()).ToList(),
                                          StringComparer.OrdinalIgnoreCase);
                });

                // A monitored album is the user's to manage.
                foreach (var album in refreshed.Where(a => !a.Monitored && songsByAlbum.ContainsKey(a.ForeignAlbumId)))
                {
                    ReleaseWithSongs(album, songsByAlbum[album.ForeignAlbumId]);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: choosing releases with the playlist songs failed");
            }
        }

        private void ReleaseWithSongs(Album album, List<PlaylistEntry> songs)
        {
            var releases = _releaseService.GetReleasesByAlbum(album.Id);
            if (releases.Count < 2)
            {
                return;
            }

            var all = _trackService.GetTracksByReleases(releases.Select(r => r.Id).ToList());
            if (all.Any(t => t.TrackFileId > 0))
            {
                // With files the release stays: switching would unlink them.
                return;
            }

            var tracks = all.ToLookup(t => t.AlbumReleaseId);
            int Has(AlbumRelease r) => songs.Count(s => tracks[r.Id].Any(t => PlaylistResolver.SameSong(s, t)));

            int HasAnyForm(AlbumRelease r) => songs.Count(s => tracks[r.Id].Any(t => PlaylistResolver.Matches(s, t)));

            var current = releases.FirstOrDefault(r => r.Monitored);
            if (current != null && Has(current) == songs.Count)
            {
                return;
            }

            var best = releases.OrderByDescending(Has)
                .ThenByDescending(HasAnyForm)
                .ThenByDescending(r => r == current)
                .ThenByDescending(r => string.Equals(r.Status, "Official", StringComparison.OrdinalIgnoreCase))
                .ThenBy(r => r.TrackCount)
                .First();
            if (best == current || HasAnyForm(best) == 0)
            {
                return;
            }

            _logger.Info("Playlists: \"{0}\" switched to release {1} ({2} tracks), which has the playlist songs", album.Title, best.Title, best.TrackCount);
            _releaseRules.SetRelease(album.Id, best.Id);
        }
    }
}
