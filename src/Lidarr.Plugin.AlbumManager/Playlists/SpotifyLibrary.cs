using Lidarr.Plugin.AlbumManager.Rules;
using NLog;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Spotify;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Profiles.Metadata;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // What one of Lidarr's own "Spotify Saved Albums" or "Spotify Followed Artists" lists holds, as last
    // read. Lidarr doesn't keep which list brought an album or artist in, so the plugin reads them too.
    public class SpotifyLibraryList
    {
        public DateTime ReadAt { get; set; }
        public List<SpotifyLibraryItem> Albums { get; set; } = new List<SpotifyLibraryItem>();
        public List<SpotifyLibraryItem> Artists { get; set; } = new List<SpotifyLibraryItem>();
    }

    public class SpotifyLibraryItem
    {
        public string SpotifyId { get; set; }

        // The MusicBrainz id of the album or artist; null when Lidarr's lookup has none (then the names count).
        public string Mbid { get; set; }
        public string Artist { get; set; }
        public string Album { get; set; }
    }

    // Which albums and artists of the library are saved or followed on Spotify. They are wanted whole:
    // playlist cleanup never touches them.
    internal sealed class SpotifyLibrary
    {
        private readonly HashSet<string> _albumIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _artistIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _albumNames = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _artistNames = new HashSet<string>(StringComparer.Ordinal);

        // Saved soundtracks without a MusicBrainz id, by the work's name: sources credit them to a composer
        // here, a studio or an alias there.
        private readonly HashSet<string> _soundtracks = new HashSet<string>(StringComparer.Ordinal);

        public static SpotifyLibrary Of(PlaylistData data)
        {
            var result = new SpotifyLibrary();
            foreach (var album in data.SpotifyLists.Values.SelectMany(l => l.Albums))
            {
                if (album.Mbid != null)
                {
                    result._albumIds.Add(album.Mbid);
                }
                else
                {
                    if (AlbumKey(album.Artist, album.Album) is string key)
                    {
                        result._albumNames.Add(key);
                    }

                    if (SoundtrackKey(album.Album) is string work)
                    {
                        result._soundtracks.Add(work);
                    }
                }
            }

            foreach (var artist in data.SpotifyLists.Values.SelectMany(l => l.Artists))
            {
                if (artist.Mbid != null)
                {
                    result._artistIds.Add(artist.Mbid);
                }
                else if (NameKey(artist.Artist) is string key)
                {
                    result._artistNames.Add(key);
                }
            }

            return result;
        }

        public bool Saved(Album album, Artist artist) =>
            album != null && (_albumIds.Contains(album.ForeignAlbumId ?? string.Empty) ||
                              (_albumNames.Count > 0 && AlbumKey(artist?.Name, album.Title) is string key && _albumNames.Contains(key)) ||
                              (_soundtracks.Count > 0 && SoundtrackKey(album.Title) is string work && _soundtracks.Contains(work)));

        public bool Followed(Artist artist) =>
            artist != null && (_artistIds.Contains(artist.Metadata?.Value?.ForeignArtistId ?? string.Empty) ||
                               (_artistNames.Count > 0 && NameKey(artist.Name) is string key && _artistNames.Contains(key)));

        // An artist or album name as compared here; null when nothing of it is left.
        public static string NameKey(string name)
        {
            var words = string.Join(" ", TrackMatch.Words(name));
            return words.Length > 0 ? words : null;
        }

        private static string AlbumKey(string artist, string album) =>
            NameKey(artist) is string a && NameKey(album) is string b ? a + "\n" + b : null;

        private static string SoundtrackKey(string album) =>
            AlbumByTrack.IsSoundtrack(album) && AlbumByTrack.Name(album) is { Length: > 0 } name ? name : null;
    }

    // Reads the saved albums and followed artists after Lidarr has synced those lists (the Import List
    // Sync task), with the list's own sign-in. Not part of PlaylistService: it needs the import list
    // factory, which builds the playlist list, which needs that service.
    public class SpotifyLibraryService : IHandleAsync<ImportListSyncCompleteEvent>
    {
        private static readonly TimeSpan RetryFailed = TimeSpan.FromHours(1);
        private static readonly TimeSpan RetryUnmapped = TimeSpan.FromDays(7);
        private static readonly TimeSpan RetryThisIs = TimeSpan.FromDays(30);

        private readonly IPlaylistStore _store;
        private readonly IPlaylistService _playlists;
        private readonly IImportListFactory _factory;
        private readonly IImportListRepository _importLists;
        private readonly IImportListStatusService _status;
        private readonly IArtistService _artistService;
        private readonly IMetadataProfileService _metadataProfiles;
        private readonly ISpotifySignInShare _signIns;
        private readonly Logger _logger;

        private readonly object _lock = new object();
        private readonly Dictionary<int, DateTime> _failed = new Dictionary<int, DateTime>();

        // When the "This Is" search last failed: it runs after every Import List Sync (every few minutes),
        // so it waits RetryFailed before asking Spotify again.
        private DateTime _thisIsFailed;

        public SpotifyLibraryService(IPlaylistStore store,
                                     IPlaylistService playlists,
                                     IImportListFactory factory,
                                     IImportListRepository importLists,
                                     IImportListStatusService status,
                                     IArtistService artistService,
                                     IMetadataProfileService metadataProfiles,
                                     ISpotifySignInShare signIns,
                                     Logger logger)
        {
            _store = store;
            _playlists = playlists;
            _factory = factory;
            _importLists = importLists;
            _status = status;
            _artistService = artistService;
            _metadataProfiles = metadataProfiles;
            _signIns = signIns;
            _logger = logger;
        }

        // Spotify's own "This Is <artist>" playlist of each followed artist, found by searching for it.
        // One that isn't found is looked for again after RetryThisIs. A new one is synced at once.
        private void FindThisIs()
        {
            var now = DateTime.UtcNow;
            if (now - _thisIsFailed < RetryFailed)
            {
                return;
            }

            var due = _store.Read(d => d.SpotifyLists.Values.SelectMany(l => l.Artists)
                .Where(a => !string.IsNullOrEmpty(a.SpotifyId) && !string.IsNullOrWhiteSpace(a.Artist))
                .GroupBy(a => a.SpotifyId).Select(g => g.First())
                .Where(a => !d.ThisIs.TryGetValue(a.SpotifyId, out var t) || (t.PlaylistId == null && now - t.CheckedAt > RetryThisIs))
                .Take(100).ToList());

            // The list that syncs them (signed in to the same account as the followed artists' list, as a rule).
            var listId = _playlists.ThisIsListId();
            var definition = listId == null ? null : _importLists.All().FirstOrDefault(d => d.Id == listId);
            if (due.Count == 0 || definition == null)
            {
                return;
            }

            var found = new Dictionary<string, ThisIsPlaylist>();
            try
            {
                var list = (SpotifyPlaylistTracks)_factory.GetInstance(definition);
                using var api = list.GetApi();
                foreach (var artist in due)
                {
                    var wanted = SpotifyLibrary.NameKey("This Is " + artist.Artist);
                    var result = list.SearchPlaylists(api, "This Is " + artist.Artist);
                    var hit = result.Playlists?.Items?.FirstOrDefault(p => p != null && p.Owner?.Id == "spotify" && SpotifyLibrary.NameKey(p.Name) == wanted);
                    found[artist.SpotifyId] = new ThisIsPlaylist { PlaylistId = hit?.Id, Name = hit?.Name, CheckedAt = DateTime.UtcNow };
                    Thread.Sleep(200);
                }
            }
            catch (Exception ex)
            {
                // What was found so far is kept; the others are looked for after RetryFailed.
                _thisIsFailed = DateTime.UtcNow;
                _logger.Warn(ex, "Playlists: searching Spotify for the \"This Is\" playlists failed (with the sign-in of \"{0}\"); trying again in an hour", definition.Name);
            }

            if (found.Count == 0)
            {
                return;
            }

            _store.Update(d =>
            {
                foreach (var kv in found)
                {
                    d.ThisIs[kv.Key] = kv.Value;
                }

                return (true, true);
            });
            var added = found.Values.Count(t => t.PlaylistId != null);
            _logger.Info("Playlists: found {0} \"This Is\" playlists for {1} followed artists", added, found.Count);
            if (added > 0)
            {
                _playlists.SyncLists(definition.Id);
            }
        }

        public void HandleAsync(ImportListSyncCompleteEvent message)
        {
            if (!Monitor.TryEnter(_lock))
            {
                return;
            }

            try
            {
                // First, for a sign-in Lidarr has just renewed.
                _signIns.Share();
                var definitions = _importLists.All()
                    .Where(d => d.Implementation == nameof(SpotifySavedAlbums) || d.Implementation == nameof(SpotifyFollowedArtists))
                    .ToList();
                var changed = false;
                foreach (var definition in definitions.Where(d => d.EnableAutomaticAdd))
                {
                    changed |= Read(definition);
                }

                CompleteFollowed(definitions);
                FindThisIs();
                if (changed)
                {
                    _playlists.Refresh();
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: reading the saved albums and followed artists failed");
            }
            finally
            {
                Monitor.Exit(_lock);
            }
        }

        // True when what the list holds has changed. Read when new here, and again whenever Lidarr has
        // synced it since.
        private bool Read(ImportListDefinition definition)
        {
            var readAt = _store.Read(d => d.SpotifyLists.TryGetValue(definition.Id, out var l) ? l.ReadAt : (DateTime?)null);
            var synced = _status.GetLastSyncListInfo(definition.Id);
            if (readAt != null && !(synced > readAt))
            {
                return false;
            }

            if (_failed.TryGetValue(definition.Id, out var at) && DateTime.UtcNow - at < RetryFailed)
            {
                return false;
            }

            try
            {
                var started = DateTime.UtcNow;
                var list = new SpotifyLibraryList { ReadAt = started };
                var mapped = new Dictionary<string, string>();
                var instance = _factory.GetInstance(definition);
                if (instance is SpotifySavedAlbums saved)
                {
                    List<SpotifyImportListItemInfo> items;
                    using (var api = saved.GetApi())
                    {
                        items = saved.Fetch(api).Where(i => !string.IsNullOrEmpty(i.AlbumSpotifyId)).ToList();
                    }

                    mapped = Map(items, i => i.AlbumSpotifyId, i => i.AlbumMusicBrainzId, unknown => saved.MapSpotifyReleases(unknown));
                    list.Albums = items.Select(i => new SpotifyLibraryItem
                    {
                        SpotifyId = i.AlbumSpotifyId, Mbid = Mbid(mapped, i.AlbumSpotifyId), Artist = i.Artist, Album = i.Album
                    }).ToList();
                }
                else if (instance is SpotifyFollowedArtists followed)
                {
                    List<SpotifyImportListItemInfo> items;
                    using (var api = followed.GetApi())
                    {
                        items = followed.Fetch(api).Where(i => !string.IsNullOrEmpty(i.ArtistSpotifyId)).ToList();
                    }

                    mapped = Map(items, i => i.ArtistSpotifyId, i => i.ArtistMusicBrainzId, unknown => followed.MapSpotifyReleases(unknown));
                    list.Artists = items.Select(i => new SpotifyLibraryItem
                    {
                        SpotifyId = i.ArtistSpotifyId, Mbid = Mbid(mapped, i.ArtistSpotifyId), Artist = i.Artist
                    }).ToList();
                }
                else
                {
                    return false;
                }

                _failed.Remove(definition.Id);
                var changed = _store.Update(d =>
                {
                    foreach (var kv in mapped)
                    {
                        if (!d.SpotifyMap.TryGetValue(kv.Key, out var m) || m.Mbid != kv.Value)
                        {
                            d.SpotifyMap[kv.Key] = new SpotifyMapping { Mbid = kv.Value, At = started };
                        }
                    }

                    var before = d.SpotifyLists.GetValueOrDefault(definition.Id);

                    // As with playlists: a list that suddenly reads empty is more likely Spotify refusing.
                    if (before != null && list.Albums.Count + list.Artists.Count == 0 && before.Albums.Count + before.Artists.Count > 0)
                    {
                        _logger.Warn("Playlists: \"{0}\" read empty; keeping what it held", definition.Name);
                        before.ReadAt = started;
                        return (false, true);
                    }

                    d.SpotifyLists[definition.Id] = list;
                    return (before == null || Signature(before) != Signature(list), true);
                });
                if (changed)
                {
                    _logger.Info("Playlists: read \"{0}\": {1} saved albums, {2} followed artists",
                        definition.Name, list.Albums.Count, list.Artists.Count);
                }

                return changed;
            }
            catch (Exception ex)
            {
                _failed[definition.Id] = DateTime.UtcNow;
                _logger.Warn(ex, "Playlists: \"{0}\" could not be read", definition.Name);
                return false;
            }
        }

        // Spotify id -> MusicBrainz id ("0": none), asking Lidarr's lookup only for ids not known yet.
        private Dictionary<string, string> Map(List<SpotifyImportListItemInfo> items,
                                               Func<SpotifyImportListItemInfo, string> id,
                                               Func<SpotifyImportListItemInfo, string> mbid,
                                               Action<IList<SpotifyImportListItemInfo>> lookUp)
        {
            var ids = items.Select(id).ToHashSet();
            var known = _store.Read(d => d.SpotifyMap
                .Where(kv => ids.Contains(kv.Key) && (kv.Value.Mbid != "0" || DateTime.UtcNow - kv.Value.At < RetryUnmapped))
                .ToDictionary(kv => kv.Key, kv => kv.Value.Mbid));
            var unknown = items.Where(i => !known.ContainsKey(id(i))).ToList();
            if (unknown.Count > 0)
            {
                // Fills the items in place; those the server failed on stay empty and are asked again.
                lookUp(unknown);
                foreach (var item in unknown.Where(i => !string.IsNullOrEmpty(mbid(i))))
                {
                    known[id(item)] = mbid(item);
                }
            }

            return known;
        }

        private static string Mbid(Dictionary<string, string> mapped, string spotifyId) =>
            mapped.TryGetValue(spotifyId, out var mbid) && mbid != "0" ? mbid : null;

        private static string Signature(SpotifyLibraryList list) =>
            string.Join("\n", list.Albums.Concat(list.Artists).Select(i => i.SpotifyId + " " + i.Mbid).OrderBy(s => s, StringComparer.Ordinal));

        // An artist the playlists added has Lidarr's "None" metadata profile, so only their playlist albums
        // are listed. Once followed, they get the followed list's profile (Lidarr then refreshes them).
        private void CompleteFollowed(List<ImportListDefinition> definitions)
        {
            var none = _metadataProfiles.All().FirstOrDefault(p => p.Name == "None")?.Id;
            if (none == null)
            {
                return;
            }

            var added = _store.Read(d => d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase));
            if (added.Count == 0)
            {
                return;
            }

            foreach (var definition in definitions.Where(d => d.Implementation == nameof(SpotifyFollowedArtists) && d.MetadataProfileId != none))
            {
                var library = _store.Read(d => SpotifyLibrary.Of(new PlaylistData
                {
                    SpotifyLists = d.SpotifyLists.Where(kv => kv.Key == definition.Id).ToDictionary(kv => kv.Key, kv => kv.Value)
                }));
                foreach (var artist in _artistService.GetAllArtists()
                             .Where(a => a.MetadataProfileId == none && added.Contains(a.Metadata?.Value?.ForeignArtistId ?? string.Empty) && library.Followed(a))
                             .ToList())
                {
                    artist.MetadataProfileId = definition.MetadataProfileId;
                    artist.MonitorNewItems = definition.MonitorNewItems;
                    _artistService.UpdateArtist(artist);
                    _logger.Info("Playlists: {0} is followed on Spotify; their metadata profile is now that of \"{1}\"", artist.Name, definition.Name);
                }
            }
        }
    }
}
