using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;
using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Emby;
using NzbDrone.Core.Queue;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.ThingiProvider;
using NzbDrone.Core.ThingiProvider.Events;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    public interface IPlaylistService
    {
        // A sync of one import list (SpotifyPlaylistTracks.Fetch): store the playlists, look up their
        // songs in the library, update Jellyfin. mapIds: Spotify album ids, artist ids -> MusicBrainz ids.
        void Synced(int listId, List<FetchedPlaylist> fetched,
                    Func<IEnumerable<string>, IEnumerable<string>, Dictionary<string, string>> mapIds,
                    SpotifyPlaylistTracksSettings settings);

        PlaylistsOverview Overview();

        // Ids of the albums that are in Lidarr only for playlist songs (the Hide filter "Playlist-only"):
        // not monitored, and added by the playlists or (without files) of an artist they added.
        HashSet<int> PlaylistOnlyAlbums(IEnumerable<Album> albums, IReadOnlyDictionary<int, Artist> artistByMetadata, Func<int, int> trackFiles);
        PlaylistDetail Detail(string spotifyId);

        // The songs of all playlists, each once (Wanted → Playlist Songs, Activity → Queue): "wanted": not
        // downloaded (Missing, Not in Lidarr, No match); "activity": searched in the last days.
        PlaylistSongs Songs(string kind);

        // For the Activity badge: whether a search runs, and how many songs are in progress.
        PlaylistSearchStatus SearchStatus();

        // Whether Spotify is to be asked about this playlist now (else the saved copy serves): never
        // read yet, last asked longer than `every` ago, or asked for with Sync. snapshot: the version
        // saved, when its songs are.
        bool Due(string spotifyId, TimeSpan every, bool asked, out string snapshot);

        // True once after Sync asked for this list.
        bool TakeAsked(int listId);

        // Link… on the playlists page: the downloaded tracks matching the words, the likeliest for the
        // song first; and linking the song to one by hand (or taking the link away).
        List<PlaylistLinkFile> LinkFiles(string spotifyId, string words);
        void Link(PlaylistLinkRequest request);

        // The playlist's monitored flag; turned on, its songs are added and searched right away.
        void Monitor(string spotifyId, bool monitored);

        // Delete, before the page takes the playlist out of its import list: whether the sync that
        // drops it deletes the files of its songs, whatever the list's Delete Removed Songs says.
        void ChooseDelete(PlaylistDeleteRequest request);

        // Edit: the playlist's monitored flag, quality profile, root folder and tags.
        void Edit(PlaylistEditRequest request);

        // Find album…: albums with their tracks for the words; and taking one of those tracks for the
        // song (its album is added if Lidarr lacks it).
        List<PlaylistAlbumChoice> FindAlbums(string spotifyId, string words);
        void Pick(PlaylistPickRequest request);

        // Spotify's "This Is <artist>" playlists of the followed artists, to sync besides the picked ones.
        // Only one playlist list takes them (ThisIsListId): the first one Lidarr syncs.
        List<string> ThisIsPlaylists(int listId);
        int? ThisIsListId();

        // Queues Lidarr's Import List Sync for every enabled playlist list (or one); returns the command ids.
        List<int> SyncLists(int? listId);

        // Looks at the library and updates Jellyfin now (Playlists page → Update Jellyfin, and Refresh
        // after its scan).
        void Refresh();

        // Root folders a scan leaves alone: Lidarr has files there, but none is found on disk.
        List<string> UnscannedFolders();

        // The user says those are really empty: Lidarr forgets the files it has there.
        void ForgetFiles();
    }

    public class PlaylistService : IPlaylistService,
                                   IHandle<TrackFileAddedEvent>,
                                   IHandle<TrackFileDeletedEvent>,
                                   IHandle<TrackFileRenamedEvent>,
                                   IHandle<ArtistRenamedEvent>,
                                   IHandle<ArtistEditedEvent>,
                                   IHandle<ArtistMovedEvent>,
                                   IHandle<ArtistAddedEvent>,
                                   IHandle<ArtistsDeletedEvent>,
                                   IHandle<AlbumAddedEvent>,
                                   IHandle<AlbumDeletedEvent>,
                                   IHandle<AlbumEditedEvent>,
                                   IHandle<AlbumUpdatedEvent>,
                                   IHandle<AlbumInfoRefreshedEvent>,
                                   IHandle<ApplicationStartedEvent>,
                                   IHandle<ProviderAddedEvent<IImportList>>,
                                   IHandle<ProviderUpdatedEvent<IImportList>>,
                                   IHandle<ProviderDeletedEvent<IImportList>>
    {
        // A failed Spotify -> MusicBrainz lookup is tried again after this.
        private static readonly TimeSpan RetryUnmapped = TimeSpan.FromDays(7);

        // After a whole-album search ends, its download takes this long at most to show in the queue.
        private static readonly TimeSpan AlbumSearchGrace = TimeSpan.FromMinutes(3);

        // Library changes come in bursts (an import, a scan): one look after they settle.
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(15);

        // A steady stream of changes (a long download run) is looked at after this at the latest.
        private static readonly TimeSpan SettleAtMost = TimeSpan.FromMinutes(1);

        // Files Jellyfin hasn't listed yet: asked again after this, a few times.
        private static readonly TimeSpan JellyfinRetry = TimeSpan.FromMinutes(2);
        private const int JellyfinRetries = 5;

        private readonly IPlaylistStore _store;
        // The repository, not the factory: the factory builds every import list, ours included, which
        // needs this service.
        private readonly IImportListRepository _importLists;

        // Lidarr's connections (the Emby / Jellyfin one gives Jellyfin's address and key); the
        // repository for the same reason as above.
        private readonly INotificationRepository _notifications;
        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly IReleaseService _releaseService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IDeleteMediaFiles _deleteMediaFiles;
        private readonly IManageCommandQueue _commandQueue;
        private readonly IQueueService _queue;
        // Releases held back (delay profile). The repository: the service builds the import lists too.
        private readonly IPendingReleaseRepository _pendingReleases;
        private readonly ISearchForNewAlbum _albumSearch;
        private readonly IProvideAlbumInfo _albumInfo;
        private readonly ITrackRepository _trackRepository;
        private readonly IRootFolderService _rootFolders;
        private readonly IMediaFileTableCleanupService _fileCleanup;
        private readonly Logger _logger;

        // One library pass or Jellyfin update at a time.
        private readonly SemaphoreSlim _work = new SemaphoreSlim(1, 1);
        // Two timers: a Jellyfin retry must not put off the look a library change asked for.
        private readonly Timer _timer;
        private readonly Timer _retryTimer;

        // Environment.TickCount64 of the first change not looked at yet (0: none).
        private long _changedSince;
        // Per list: how often Jellyfin was asked about files it didn't list, and which files they were
        // (other files start the count again).
        private readonly Dictionary<int, (int Count, string Files)> _jellyfinRetries = new Dictionary<int, (int, string)>();

        // Per list: what Jellyfin was last brought up to date with (only used with _work held).
        private readonly Dictionary<int, string> _jellyfinDone = new Dictionary<int, string>();

        // The Jellyfin tags that say how music came: in a playlist, a saved album, a followed artist (one
        // prefix, so Jellyfin lists them together). The
        // last is the tag of earlier versions, taken off everything. And what was last tagged.
        private const string PlaylistTag = "spotify-playlist";
        private const string AlbumTag = "spotify-album";
        private const string ArtistTag = "spotify-artist";
        // ThisIsTag: on the Jellyfin playlists of Spotify's "This Is <artist>", which the Hide Tagged plugin
        // shows on the artist's page.
        private const string ThisIsTag = "spotify-this-is";
        private static readonly string[] JellyfinTags = { PlaylistTag, AlbumTag, ArtistTag, ThisIsTag, "playlist-only" };
        private string _jellyfinTagged;

        // Key in _jellyfinRetries for files only the tags wait for (not in a playlist).
        private const int TagRetries = -1;

        public PlaylistService(IPlaylistStore store,
                               IImportListRepository importLists,
                               INotificationRepository notifications,
                               IArtistService artistService,
                               IAlbumService albumService,
                               IReleaseService releaseService,
                               ITrackService trackService,
                               IMediaFileService mediaFileService,
                               IDeleteMediaFiles deleteMediaFiles,
                               IManageCommandQueue commandQueue,
                               IQueueService queue,
                               IPendingReleaseRepository pendingReleases,
                               ISearchForNewAlbum albumSearch,
                               IProvideAlbumInfo albumInfo,
                               ITrackRepository trackRepository,
                               IRootFolderService rootFolders,
                               IMediaFileTableCleanupService fileCleanup,
                               Logger logger)
        {
            _store = store;
            _importLists = importLists;
            _notifications = notifications;
            _artistService = artistService;
            _albumService = albumService;
            _releaseService = releaseService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
            _deleteMediaFiles = deleteMediaFiles;
            _commandQueue = commandQueue;
            _queue = queue;
            _pendingReleases = pendingReleases;
            _albumSearch = albumSearch;
            _albumInfo = albumInfo;
            _trackRepository = trackRepository;
            _rootFolders = rootFolders;
            _fileCleanup = fileCleanup;
            _logger = logger;
            _timer = new Timer(_ => RunLater(), null, Timeout.Infinite, Timeout.Infinite);
            _retryTimer = new Timer(_ => RunLater(), null, Timeout.Infinite, Timeout.Infinite);
        }

        // ------------------------------------------------------------ sync

        // Lists Sync asked for: their next sync asks Spotify whatever the interval says.
        private readonly HashSet<int> _asked = new HashSet<int>();

        public List<string> ThisIsPlaylists(int listId)
        {
            if (ThisIsListId() != listId)
            {
                return new List<string>();
            }

            return _store.Read(d =>
            {
                var followed = d.SpotifyLists.Values.SelectMany(l => l.Artists).Select(a => a.SpotifyId).ToHashSet();
                return d.ThisIs.Where(kv => followed.Contains(kv.Key) && kv.Value.PlaylistId != null)
                    .Select(kv => kv.Value.PlaylistId).Distinct().ToList();
            });
        }

        // Not a list Lidarr skips (Enable Automatic Add off): nobody would sync them. Also the list the
        // "This Is" search (SpotifyLibraryService) signs in with.
        public int? ThisIsListId()
        {
            return Lists().Where(l => l.EnableAutomaticAdd).OrderBy(l => l.Id).FirstOrDefault()?.Id;
        }

        // Playlists other enabled lists sync, with the first such list: those of their picks, and the
        // "This Is" ones when another list takes them. One that leaves a list for another is handed over
        // rather than dropped with its songs.
        private Dictionary<string, int> SyncedElsewhere(int listId)
        {
            var result = new Dictionary<string, int>();
            var thisIsList = ThisIsListId();
            foreach (var other in Lists().Where(l => l.EnableAutomaticAdd && l.Id != listId).OrderBy(l => l.Id))
            {
                var ids = (other.Settings as SpotifyPlaylistTracksSettings)?.PlaylistIds ?? Enumerable.Empty<string>();
                if (other.Id == thisIsList)
                {
                    ids = ids.Concat(ThisIsPlaylists(other.Id));
                }

                foreach (var id in ids.Where(id => !string.IsNullOrEmpty(id)))
                {
                    result.TryAdd(id, other.Id);
                }
            }

            return result;
        }

        public bool TakeAsked(int listId)
        {
            lock (_asked)
            {
                return _asked.Remove(listId);
            }
        }

        public bool Due(string spotifyId, TimeSpan every, bool asked, out string snapshot)
        {
            var (checkedAt, saved, readable) = _store.Read(d =>
            {
                var p = d.Playlists.FirstOrDefault(x => x.SpotifyId == spotifyId);
                return (p?.CheckedAt ?? p?.SyncedAt, p?.Tracks.Count > 0 && p.ReadVersion == StoredPlaylist.CurrentReadVersion ? p.SnapshotId : null, p != null);
            });
            snapshot = saved;
            return asked || !readable || checkedAt == null || DateTime.UtcNow - checkedAt >= every;
        }

        public void Synced(int listId, List<FetchedPlaylist> fetched,
                           Func<IEnumerable<string>, IEnumerable<string>, Dictionary<string, string>> mapIds,
                           SpotifyPlaylistTracksSettings settings)
        {
            // The songs as read now, and the saved ones of playlists not read (not due, unchanged, failed).
            var saved = fetched.Where(p => p.Saved || p.Error != null).Select(p => p.SpotifyId).ToHashSet();
            var tracks = fetched.Where(p => !saved.Contains(p.SpotifyId)).SelectMany(p => p.Tracks)
                .Concat(_store.Read(d => d.Playlists.Where(p => saved.Contains(p.SpotifyId)).SelectMany(p => p.Tracks).ToList()))
                .Where(t => !t.Local).ToList();

            // Only ids not looked up yet (or not found a while ago) go to Lidarr's metadata server.
            var known = _store.Read(d => d.SpotifyMap.Where(kv => kv.Value.Mbid != "0" || DateTime.UtcNow - kv.Value.At < RetryUnmapped)
                .Select(kv => kv.Key).ToHashSet());
            var albumIds = tracks.Select(t => t.AlbumSpotifyId).Where(id => !string.IsNullOrEmpty(id) && !known.Contains(id)).Distinct().ToList();
            var artistIds = tracks.Select(t => t.AlbumArtistSpotifyId).Where(id => !string.IsNullOrEmpty(id) && !known.Contains(id)).Distinct().ToList();
            Dictionary<string, string> mapped = null;
            if (albumIds.Count + artistIds.Count > 0)
            {
                _logger.Debug("Playlists: looking up {0} albums and {1} artists", albumIds.Count, artistIds.Count);
                mapped = mapIds(albumIds, artistIds);
            }

            var byName = SearchByName(tracks, mapped);
            var elsewhere = SyncedElsewhere(listId);

            _work.Wait();
            try
            {
                // Files of songs that were on disk before this sync (the playlists read now, and those no
                // longer synced): the ones no playlist has any more are deleted after it (DeleteRemoved).
                var removed = new HashSet<int>();
                var used = new HashSet<int>();
                var usedTracks = new HashSet<int>();

                // Where the songs that were in those playlists are in Lidarr: the albums and artists no
                // playlist song needs any more may go too (RemoveUnneeded).
                var before = new List<SongPlace>();
                SongPlace[] after = null;
                void Leaving(IEnumerable<PlaylistEntry> tracks)
                {
                    var list = tracks.ToList();
                    removed.UnionWith(list.Where(t => t.Status == EntryStatus.OnDisk && t.TrackFileId > 0).Select(t => t.TrackFileId));
                    before.AddRange(list.Select(SongPlace.Of));
                }

                // The same for playlists deleted with "delete the songs", whatever the list's setting.
                var asked = new HashSet<int>();
                var askedPlaces = new List<SongPlace>();
                var dropped = new List<string>();

                _store.Update(data =>
                {
                    var now = DateTime.UtcNow;
                    if (mapped != null)
                    {
                        // Only the server's answers ("0": no match, asked again after RetryUnmapped). Ids it
                        // didn't answer (server down) stay unknown and are asked at the next sync.
                        foreach (var kv in mapped)
                        {
                            data.SpotifyMap[kv.Key] = new SpotifyMapping { Mbid = kv.Value, At = now };
                        }
                    }

                    foreach (var (song, album) in byName)
                    {
                        if (!data.SpotifyMap.TryGetValue(song.AlbumSpotifyId, out var mapping))
                        {
                            continue;
                        }

                        mapping.NameSearched = true;
                        if (album == null)
                        {
                            continue;
                        }

                        mapping.Mbid = album.ForeignAlbumId;
                        var artist = album.ArtistMetadata?.Value?.ForeignArtistId;
                        if (!string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(song.AlbumArtistSpotifyId) &&
                            Mbid(data, song.AlbumArtistSpotifyId) == null)
                        {
                            data.SpotifyMap[song.AlbumArtistSpotifyId] = new SpotifyMapping { Mbid = artist, At = now };
                        }
                    }

                    foreach (var f in fetched)
                    {
                        var stored = data.Playlists.FirstOrDefault(p => p.SpotifyId == f.SpotifyId);
                        if (stored == null)
                        {
                            stored = new StoredPlaylist { SpotifyId = f.SpotifyId, Name = f.SpotifyId };
                            data.Playlists.Add(stored);
                        }

                        stored.ListId = listId;
                        stored.ThisIs = data.ThisIs.Values.Any(t => t.PlaylistId == f.SpotifyId);
                        if (!f.Cached && !f.NotAsked)
                        {
                            stored.CheckedAt = now;
                        }

                        if (f.Cached)
                        {
                            continue;
                        }

                        if (f.Error != null)
                        {
                            stored.SyncError = f.Error;
                            continue;
                        }

                        stored.Name = f.Name ?? stored.Name;
                        stored.Description = f.Description;
                        stored.Owner = f.Owner;
                        stored.ImageUrl = f.ImageUrl;
                        stored.SnapshotId = f.SnapshotId;
                        if (!f.Saved)
                        {
                            stored.ReadVersion = StoredPlaylist.CurrentReadVersion;
                        }

                        stored.SyncedAt = now;
                        stored.SyncError = null;
                        if (f.Saved)
                        {
                            // Unchanged since the saved copy.
                            continue;
                        }

                        // A playlist that suddenly reads empty is more likely Spotify refusing than the user
                        // emptying it: its stored songs stay as they were (files, Jellyfin playlist, states).
                        if (f.Tracks.Count == 0 && stored.Tracks.Count > 0)
                        {
                            _logger.Warn("Playlists: \"{0}\" read without songs; keeping its songs", stored.Name);
                            continue;
                        }

                        Leaving(stored.Tracks);

                        // What the last pass found stays until the next one (just below).
                        var before = stored.Tracks.Where(t => t.SpotifyId != null).GroupBy(t => t.SpotifyId).ToDictionary(g => g.Key, g => g.First());
                        foreach (var t in f.Tracks.Where(t => t.SpotifyId != null && before.ContainsKey(t.SpotifyId)))
                        {
                            Carry(before[t.SpotifyId], t);
                        }

                        stored.Tracks = f.Tracks;
                    }

                    // Playlists taken out of this list's settings.
                    var wanted = fetched.Select(f => f.SpotifyId).ToHashSet();
                    var followed = data.SpotifyLists.Values.Any(l => l.Artists.Count > 0);
                    foreach (var gone in data.Playlists.Where(p => p.ListId == listId && !wanted.Contains(p.SpotifyId)).ToList())
                    {
                        // Moved to another list, or "This Is" taken over by another (this one turned off
                        // and on again, say): that list syncs it from now on, songs and files as they are.
                        if (gone.SpotifyId != null && elsewhere.TryGetValue(gone.SpotifyId, out var other))
                        {
                            gone.ListId = other;
                            _logger.Info("Playlists: \"{0}\" is synced by another import list now", gone.Name);
                            continue;
                        }

                        data.Playlists.Remove(gone);
                        dropped.AddRange(gone.Tracks.Select(t => t.SpotifyId).Where(id => id != null));
                        var choice = data.DeleteChoices.TryGetValue(gone.SpotifyId, out var c) && c.Fresh ? c : null;
                        data.DeleteChoices.Remove(gone.SpotifyId);
                        if (choice == null && gone.ThisIs && !followed)
                        {
                            // A "This Is" playlist whose Followed Artists list was deleted: as the playlists of
                            // a deleted list (DropOrphans), its files stay. An artist unfollowed is a song
                            // removed: below.
                            _logger.Info("Playlists: \"{0}\" dropped, no Followed Artists list any more (files kept)", gone.Name);
                        }
                        else if (choice == null)
                        {
                            Leaving(gone.Tracks);
                        }
                        else if (choice.DeleteFiles)
                        {
                            asked.UnionWith(gone.Tracks.Where(t => t.Status == EntryStatus.OnDisk && t.TrackFileId > 0).Select(t => t.TrackFileId));
                            askedPlaces.AddRange(gone.Tracks.Select(SongPlace.Of));
                        }
                        else
                        {
                            // Its files stay; albums and artists without any may still go.
                            before.AddRange(gone.Tracks.Select(SongPlace.Of));
                        }

                        if (!string.IsNullOrEmpty(gone.Jellyfin.PlaylistId))
                        {
                            data.JellyfinDeletes.Add(gone.Jellyfin.PlaylistId);
                        }

                        _logger.Info("Playlists: \"{0}\" is no longer synced", gone.Name);
                    }

                    Resolve(data);
                    var all = data.Playlists.SelectMany(p => p.Tracks).ToList();
                    used.UnionWith(all.Where(t => t.TrackFileId > 0).Select(t => t.TrackFileId));
                    usedTracks.UnionWith(all.Where(t => t.TrackId > 0).Select(t => t.TrackId));
                    after = all.Select(SongPlace.Of).ToArray();

                    // Search and Add states of songs no playlist has any more.
                    var ids = all.Select(t => t.SpotifyId).Where(id => id != null).ToHashSet();
                    foreach (var id in data.Searches.Keys.Where(k => !ids.Contains(k)).ToList())
                    {
                        data.Searches.Remove(id);
                    }

                    foreach (var id in data.Adding.Keys.Where(k => !ids.Contains(k)).ToList())
                    {
                        data.Adding.Remove(id);
                    }

                    foreach (var times in new[] { data.AutoAdded, data.AutoSearched })
                    {
                        foreach (var id in times.Keys.Where(k => !ids.Contains(k)).ToList())
                        {
                            times.Remove(id);
                        }
                    }

                    return (true, true);
                });

                // Searches and downloads of songs no playlist has any more are given up.
                if (dropped.Count > 0)
                {
                    var still = _store.Read(d => d.Playlists.SelectMany(p => p.Tracks).Select(t => t.SpotifyId).ToHashSet());
                    PlaylistSearchService.Remove(_store, dropped.Where(id => !still.Contains(id)).ToList());
                }

                if (settings?.DeleteRemovedSongs != false)
                {
                    asked.UnionWith(removed);
                    askedPlaces.AddRange(before);
                }

                asked.ExceptWith(used);
                if (asked.Count > 0)
                {
                    DeleteRemoved(asked, usedTracks);
                }

                if (askedPlaces.Count > 0 && after != null)
                {
                    RemoveUnneeded(askedPlaces, after);
                }

                // The playlists read anew, one line each; the others (most syncs: saved copy, unchanged on
                // Spotify) in the debug log. Read errors were logged where they happened.
                var names = _store.Read(d => d.Playlists.Where(x => x.SpotifyId != null).GroupBy(x => x.SpotifyId)
                    .ToDictionary(g => g.Key, g => (g.First().Name, g.First().Tracks.Count)));
                foreach (var p in fetched)
                {
                    var (name, count) = names.TryGetValue(p.SpotifyId, out var n) ? n : (p.SpotifyId, 0);
                    var state = p.Error != null ? $"not read: {p.Error}" : p.Cached ? "saved copy" : p.Unchanged ? "unchanged on Spotify" : "read";
                    if (p.Error == null && !p.Saved)
                    {
                        _logger.Info("Playlists: synced \"{0}\" ({1} tracks, read from Spotify)", name, count);
                    }
                    else
                    {
                        _logger.Debug("Playlists: synced \"{0}\" ({1} tracks, {2})", name, count, state);
                    }
                }

                var failedCount = fetched.Count(p => p.Error != null);
                var readCount = fetched.Count(p => p.Error == null && !p.Saved);
                _logger.ProgressInfo($"Playlists: synced {fetched.Count} playlists ({readCount} read from Spotify, " +
                                     $"{fetched.Count(p => p.Saved)} unchanged or not due{(failedCount > 0 ? $", {failedCount} not read" : string.Empty)})");

                var pass = new JellyfinPass();
                UpdateJellyfin(listId, settings, pass, false);
                TagJellyfin(pass, false);
                BringInSongs();
            }
            finally
            {
                _work.Release();
            }
        }

        // The albums of songs Lidarr's Spotify lookup doesn't know, looked up by name: once per lookup answer. One entry per album searched, with what
        // was found (or null). A search that fails is tried again at the next sync.
        private List<(PlaylistEntry Song, Album Album)> SearchByName(List<PlaylistEntry> tracks, Dictionary<string, string> mapped)
        {
            var songs = _store.Read(d =>
            {
                bool Unknown(string id) => mapped != null && mapped.TryGetValue(id, out var fresh)
                    ? fresh == "0"
                    : d.SpotifyMap.TryGetValue(id, out var m) && m.Mbid == "0";
                bool Searched(string id) => (mapped == null || !mapped.ContainsKey(id)) && d.SpotifyMap[id].NameSearched;
                return tracks.Where(t => !string.IsNullOrEmpty(t.AlbumSpotifyId) && Unknown(t.AlbumSpotifyId) && !Searched(t.AlbumSpotifyId))
                    .GroupBy(t => t.AlbumSpotifyId).Select(g => g.First()).ToList();
            });

            var result = new List<(PlaylistEntry, Album)>();
            var failures = 0;
            foreach (var song in songs)
            {
                try
                {
                    var album = AlbumByName.Find(_albumSearch, song);
                    result.Add((song, album));
                    failures = 0;
                    if (album != null)
                    {
                        _logger.Info("Playlists: found \"{0}\" by {1} by name", song.Album, song.AlbumArtist);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: looking for album \"{0}\" by {1} failed", song.Album, song.AlbumArtist);

                    // The metadata server is down: the rest at the next sync.
                    if (++failures >= 3)
                    {
                        break;
                    }
                }
            }

            return result;
        }

        // Deletes the files of songs no playlist has any more, when the plugin brought them in: the album
        // is unmonitored and was added by Add (or its artist was), and no playlist wants a track the file
        // holds. Files that were in the library before, or of albums wanted whole, stay.
        private void DeleteRemoved(HashSet<int> fileIds, HashSet<int> usedTracks)
        {
            var (addedAlbums, addedArtists, library) = _store.Read(d => (
                d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase),
                SpotifyLibrary.Of(d)));
            var deleted = new List<string>();
            foreach (var file in _mediaFileService.ExistingFiles(fileIds))
            {
                try
                {
                    var album = _albumService.GetAlbum(file.AlbumId);
                    if (album == null || album.Monitored)
                    {
                        continue;
                    }

                    var artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
                    if (artist == null || !(addedAlbums.Contains(album.ForeignAlbumId) || addedArtists.Contains(artist.ForeignArtistId))
                        || library.Saved(album, artist) || library.Followed(artist))
                    {
                        continue;
                    }

                    if (_trackService.GetTracksByFileId(file.Id).Any(t => usedTracks.Contains(t.Id)))
                    {
                        continue;
                    }

                    _deleteMediaFiles.DeleteTrackFile(artist, file);
                    deleted.Add(file.Path);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: could not delete {0}", file.Path);
                }
            }

            if (deleted.Count > 0)
            {
                _logger.ProgressInfo($"Playlists: deleted {deleted.Count} files of songs no longer in a playlist");
                foreach (var path in deleted)
                {
                    _logger.Info("Playlists: deleted {0} (no longer in a playlist)", path);
                }
            }
        }

        // Takes albums and artists Add brought in out of Lidarr once no playlist song needs them: an album
        // only while unmonitored and without files, an artist only while it and all its albums are
        // unmonitored and it has no files. Anything monitored or with files stays (and stays listed, so
        // the Playlist-only filter still knows it). A song counts by Lidarr's ids and by MusicBrainz ids
        // (Spotify's lookup may name another artist id than the one Lidarr has).
        private void RemoveUnneeded(List<SongPlace> before, SongPlace[] now)
        {
            var (addedAlbums, addedArtists, library) = _store.Read(d => (
                d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase),
                SpotifyLibrary.Of(d)));
            if (addedAlbums.Count == 0 && addedArtists.Count == 0)
            {
                return;
            }

            // The library read once: a lookup per song would be thousands of queries at every sync.
            var libraryAlbums = _albumService.GetAllAlbums();
            var libraryArtists = _artistService.GetAllArtists();
            var albumById = libraryAlbums.ToDictionary(a => a.Id);
            var albumByMbid = libraryAlbums.Where(a => !string.IsNullOrEmpty(a.ForeignAlbumId))
                .GroupBy(a => a.ForeignAlbumId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var artistById = libraryArtists.ToDictionary(a => a.Id);
            var artistByMetadata = libraryArtists.GroupBy(a => a.ArtistMetadataId).ToDictionary(g => g.Key, g => g.First());
            var artistByMbid = libraryArtists.Where(a => !string.IsNullOrEmpty(a.Metadata?.Value?.ForeignArtistId))
                .GroupBy(a => a.ForeignArtistId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var usedAlbumIds = now.Where(p => p.AlbumId > 0).Select(p => p.AlbumId).ToHashSet();
            var usedArtistIds = now.Where(p => p.ArtistId > 0).Select(p => p.ArtistId).ToHashSet();
            var usedMbids = now.SelectMany(p => new[] { p.AlbumMbid, p.ArtistMbid }).Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var albums = new Dictionary<int, Album>();
            var artists = new Dictionary<int, Artist>();
            foreach (var place in before)
            {
                var album = place.AlbumId > 0 ? albumById.GetValueOrDefault(place.AlbumId)
                    : string.IsNullOrEmpty(place.AlbumMbid) ? null : albumByMbid.GetValueOrDefault(place.AlbumMbid);
                if (album != null)
                {
                    albums[album.Id] = album;
                }

                var artist = place.ArtistId > 0 ? artistById.GetValueOrDefault(place.ArtistId)
                    : album != null ? artistByMetadata.GetValueOrDefault(album.ArtistMetadataId)
                    : string.IsNullOrEmpty(place.ArtistMbid) ? null : artistByMbid.GetValueOrDefault(place.ArtistMbid);
                if (artist != null)
                {
                    artists[artist.Id] = artist;
                }
            }

            bool Kept(Album album, Artist artist) => library.Saved(album, artist) || library.Followed(artist);

            var goneAlbums = new List<string>();
            var goneArtists = new List<string>();
            foreach (var album in albums.Values)
            {
                if (!addedAlbums.Contains(album.ForeignAlbumId) || usedAlbumIds.Contains(album.Id) || usedMbids.Contains(album.ForeignAlbumId)
                    || album.Monitored || _mediaFileService.GetFilesByAlbum(album.Id).Count > 0
                    || Kept(album, artistByMetadata.GetValueOrDefault(album.ArtistMetadataId)))
                {
                    continue;
                }

                try
                {
                    _albumService.DeleteAlbum(album.Id, false);
                    goneAlbums.Add(album.ForeignAlbumId);
                    _logger.Info("Playlists: removed \"{0}\" from Lidarr (no playlist song left)", album.Title);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: could not remove \"{0}\"", album.Title);
                }
            }

            foreach (var artist in artists.Values)
            {
                if (!addedArtists.Contains(artist.ForeignArtistId) || usedArtistIds.Contains(artist.Id) || usedMbids.Contains(artist.ForeignArtistId)
                    || artist.Monitored || library.Followed(artist))
                {
                    continue;
                }

                var own = _albumService.GetAlbumsByArtist(artist.Id);
                if (own.Any(a => a.Monitored || usedAlbumIds.Contains(a.Id) || usedMbids.Contains(a.ForeignAlbumId) || library.Saved(a, artist))
                    || _mediaFileService.GetFilesByArtist(artist.Id).Count > 0)
                {
                    continue;
                }

                try
                {
                    _artistService.DeleteArtist(artist.Id, false);
                    goneArtists.Add(artist.ForeignArtistId);
                    goneAlbums.AddRange(own.Select(a => a.ForeignAlbumId));
                    _logger.Info("Playlists: removed {0} from Lidarr (no playlist song left)", artist.Name);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: could not remove {0}", artist.Name);
                }
            }

            if (goneAlbums.Count + goneArtists.Count > 0)
            {
                var albumSet = goneAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var artistSet = goneArtists.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _store.Update(d =>
                {
                    d.AddedAlbums.RemoveAll(albumSet.Contains);
                    d.AddedArtists.RemoveAll(artistSet.Contains);
                    return (true, true);
                });
                _logger.ProgressInfo($"Playlists: removed {albums.Values.Count(a => albumSet.Contains(a.ForeignAlbumId))} albums and {goneArtists.Count} artists no playlist needs any more");
            }
        }

        // Where a playlist song is in Lidarr (ids), for RemoveUnneeded.
        private sealed class SongPlace
        {
            public int AlbumId;
            public int ArtistId;
            public string AlbumMbid;
            public string ArtistMbid;

            public static SongPlace Of(PlaylistEntry t) => new SongPlace
            {
                AlbumId = t.AlbumId,
                ArtistId = t.ArtistId,
                AlbumMbid = t.AlbumMbid,
                ArtistMbid = t.ArtistMbid
            };
        }

        private static string Mbid(PlaylistData data, string spotifyId) =>
            spotifyId != null && data.SpotifyMap.TryGetValue(spotifyId, out var m) && m.Mbid != "0" ? m.Mbid : null;

        private static void Carry(PlaylistEntry from, PlaylistEntry to)
        {
            to.Status = from.Status;
            to.ArtistId = from.ArtistId;
            to.AlbumId = from.AlbumId;
            to.TrackId = from.TrackId;
            to.TrackFileId = from.TrackFileId;
            to.Path = from.Path;
            to.OtherAlbum = from.OtherAlbum;
            to.OtherVersionMs = from.OtherVersionMs;
            to.RecordingId = from.RecordingId;
            to.NoAlbum = from.NoAlbum;
        }

        private PlaylistResolver NewResolver() =>
            new PlaylistResolver(_artistService, _albumService, _releaseService, _trackService, _mediaFileService);

        // Every saved song: its MusicBrainz ids and manual link, then its place in the library. Store
        // lock held.
        private bool Resolve(PlaylistData data)
        {
            var changed = ForgetDeletedPicks(data);
            foreach (var t in data.Playlists.SelectMany(p => p.Tracks))
            {
                t.Link = t.SpotifyId != null ? data.Links.GetValueOrDefault(t.SpotifyId) : null;
                // An album read and found to have the song counts before the one Spotify's lookup named.
                var album = (t.Link?.Picked == true ? t.Link.AlbumMbid : null) ?? (t.SpotifyId != null ? data.FoundAlbums.GetValueOrDefault(t.SpotifyId) : null) ?? Mbid(data, t.AlbumSpotifyId);
                var noAlbum = t.SpotifyId != null && data.NoAlbum.TryGetValue(t.SpotifyId, out var at) &&
                              DateTime.UtcNow - at < PlaylistData.RetryNoAlbum;
                changed |= t.NoAlbum != noAlbum;
                t.NoAlbum = noAlbum;
                var artist = Mbid(data, t.AlbumArtistSpotifyId);
                changed |= t.AlbumMbid != album || t.ArtistMbid != artist;
                t.AlbumMbid = album;
                t.ArtistMbid = artist;
            }

            return NewResolver().Resolve(data.Playlists.SelectMany(p => p.Tracks)) || changed;
        }

        // A picked album deleted from Lidarr isn't wanted: without this the next automatic search
        // would add it again.
        private bool ForgetDeletedPicks(PlaylistData data)
        {
            var changed = false;
            foreach (var (id, link) in data.Links.Where(l => l.Value.Picked).ToList())
            {
                if (_albumService.FindById(link.AlbumMbid) != null)
                {
                    changed |= !link.InLidarr;
                    link.InLidarr = true;
                }
                else if (link.InLidarr)
                {
                    Forget(data, id);
                    _logger.Info("Playlists: \"{0}\" was deleted from Lidarr, no longer picked for its song", link.AlbumTitle);
                    changed = true;
                }
            }

            return changed;
        }

        // Drops a song's link, and the album a pick had set as the song's.
        private static void Forget(PlaylistData data, string id)
        {
            if (data.Links.Remove(id, out var link) && link.Picked)
            {
                if (data.FoundAlbums.GetValueOrDefault(id) == link.AlbumMbid)
                {
                    data.FoundAlbums.Remove(id);
                }

                data.SearchAfterAdd.Remove(id);
            }
        }

        public List<PlaylistLinkFile> LinkFiles(string spotifyId, string words)
        {
            var song = _store.Read(d => d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId == spotifyId)
                .Select(t => new PlaylistEntry { Title = t.Title, Artists = t.Artists, Album = t.Album, DurationMs = t.DurationMs })
                .FirstOrDefault());
            var query = TrackMatch.AllWords(words);
            if (song == null || query.Count == 0)
            {
                return new List<PlaylistLinkFile>();
            }

            var artists = _artistService.GetAllArtists().GroupBy(a => a.ArtistMetadataId).ToDictionary(g => g.Key, g => g.First());
            var albums = _albumService.GetAllAlbums().ToDictionary(a => a.Id);
            var albumOfRelease = _releaseService.GetAllReleases().Where(r => r.Monitored).ToDictionary(r => r.Id, r => r.AlbumId);
            var songArtists = (song.Artists ?? new List<string>()).Select(PlaylistResolver.NameKey).ToHashSet();
            var title = PlaylistResolver.NameKey(song.Title);
            var albumName = PlaylistResolver.NameKey(song.Album);

            var found = new List<(PlaylistLinkFile File, int Score, int Difference)>();
            foreach (var track in _trackRepository.All().Where(t => t.TrackFileId > 0))
            {
                if (!albumOfRelease.TryGetValue(track.AlbumReleaseId, out var albumId) || !albums.TryGetValue(albumId, out var album) ||
                    !artists.TryGetValue(album.ArtistMetadataId, out var artist))
                {
                    continue;
                }

                var text = string.Join(" ", TrackMatch.AllWords(artist.Name + " " + album.Title + " " + track.Title));
                if (!query.All(text.Contains))
                {
                    continue;
                }

                var difference = Math.Abs(track.Duration - song.DurationMs);
                var score = (difference <= 10000 ? 8 : 0) +
                            (PlaylistResolver.NameKey(track.Title) == title ? 4 : 0) +
                            (songArtists.Contains(PlaylistResolver.NameKey(artist.Name)) ? 2 : 0) +
                            (PlaylistResolver.NameKey(album.Title) == albumName ? 1 : 0);
                found.Add((new PlaylistLinkFile
                {
                    TrackId = track.Id,
                    TrackFileId = track.TrackFileId,
                    Title = track.Title,
                    Artist = artist.Name,
                    Album = album.Title,
                    DurationMs = track.Duration
                }, score, difference));
            }

            var result = found.OrderByDescending(x => x.Score).ThenBy(x => x.Difference).Take(50).Select(x => x.File).ToList();
            var names = _mediaFileService.ExistingFiles(result.Select(r => r.TrackFileId)).ToDictionary(x => x.Id, x => Path.GetFileName(x.Path));
            result.ForEach(r => r.File = names.GetValueOrDefault(r.TrackFileId));
            return result;
        }

        public void Link(PlaylistLinkRequest request)
        {
            var id = request.SpotifyId;
            if (id == null || !_store.Read(d => d.Playlists.Any(p => p.Tracks.Any(t => t.SpotifyId == id))))
            {
                throw new InvalidOperationException("The song is in no playlist");
            }

            ManualLink link = null;
            if (!request.Unlink)
            {
                var track = _trackService.GetTrack(request.TrackId);
                if (track.TrackFileId <= 0)
                {
                    throw new InvalidOperationException("That track isn't downloaded");
                }

                var album = _albumService.GetAlbum(track.AlbumId);
                var artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
                link = new ManualLink
                {
                    AlbumMbid = album.ForeignAlbumId,
                    AlbumTitle = album.Title,
                    ArtistName = artist.Name,
                    RecordingId = track.ForeignRecordingId,
                    TrackTitle = track.Title,
                    DurationMs = track.Duration
                };
            }

            // A search still running for the song ends.
            PlaylistSearchService.Remove(_store, new List<string> { id });

            var wasPicked = _store.Read(d => d.Links.GetValueOrDefault(id)?.Picked == true);
            _work.Wait();
            try
            {
                var before = new List<SongPlace>();
                SongPlace[] after = null;
                _store.Update(d =>
                {
                    before.AddRange(d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId == id).Select(SongPlace.Of));
                    if (link == null)
                    {
                        Forget(d, id);
                    }
                    else
                    {
                        d.Links[id] = link;
                    }

                    d.Adding.Remove(id);
                    Resolve(d);
                    after = d.Playlists.SelectMany(p => p.Tracks).Select(SongPlace.Of).ToArray();
                    return (true, true);
                });

                // Albums and artists Add brought in for the song before, still without files.
                if (link != null || wasPicked)
                {
                    RemoveUnneeded(before, after);
                }
            }
            finally
            {
                _work.Release();
            }

            Later(TimeSpan.FromSeconds(1));
        }

        public List<PlaylistAlbumChoice> FindAlbums(string spotifyId, string words)
        {
            var song = ForMatching(spotifyId);
            return song == null
                ? new List<PlaylistAlbumChoice>()
                : PlaylistAlbumSearch.Find(_albumSearch, _albumInfo, song, words?.Trim() ?? string.Empty);
        }

        private PlaylistEntry ForMatching(string spotifyId) =>
            _store.Read(d => d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId == spotifyId).Select(t => t.ForMatching()).FirstOrDefault());

        public void Pick(PlaylistPickRequest request)
        {
            var id = request.SpotifyId;
            var song = ForMatching(id) ?? throw new InvalidOperationException("The song is in no playlist");
            var data = _albumInfo.GetAlbumInfo(request.AlbumMbid);
            var track = data.Item2.AlbumReleases.Value.SelectMany(r => r.Tracks.Value).FirstOrDefault(t => t.ForeignRecordingId == request.RecordingId)
                        ?? throw new InvalidOperationException("The album has no such track any more");
            var link = new ManualLink
            {
                Picked = true,
                AlbumMbid = data.Item2.ForeignAlbumId,
                AlbumTitle = data.Item2.Title,
                ArtistMbid = data.Item1,
                ArtistName = data.Item3?.FirstOrDefault(m => m.ForeignArtistId == data.Item1)?.Name,
                RecordingId = track.ForeignRecordingId,
                TrackTitle = track.Title,
                DurationMs = track.Duration
            };

            PlaylistSearchService.Remove(_store, new List<string> { id });
            var playlists = new List<string>();
            var add = false;
            _work.Wait();
            try
            {
                _store.Update(d =>
                {
                    d.Links[id] = link;
                    d.FoundAlbums[id] = link.AlbumMbid;
                    d.NoAlbum.Remove(id);
                    d.Adding.Remove(id);
                    d.SearchAfterAdd[id] = DateTime.UtcNow;

                    // The picked album counts over Spotify's own match.
                    Resolve(d);
                    var mine = d.Playlists.Where(p => p.Tracks.Any(t => t.SpotifyId == id)).ToList();
                    playlists.AddRange(mine.Select(p => p.SpotifyId));
                    add = mine.SelectMany(p => p.Tracks).Any(t => t.SpotifyId == id && PlaylistAddService.CanAdd(t));
                    return (true, true);
                });
            }
            finally
            {
                _work.Release();
            }

            if (add)
            {
                _commandQueue.Push(new AddPlaylistSongsCommand { PlaylistId = playlists[0], TrackIds = new List<string> { id } });
            }

            _logger.Info("Playlists: \"{0}\" picked as \"{1}\" on \"{2}\"", song.Title, link.TrackTitle, link.AlbumTitle);
            Later(TimeSpan.FromSeconds(1));
        }

        public List<int> SyncLists(int? listId)
        {
            lock (_asked)
            {
                _asked.UnionWith(Lists().Where(l => listId == null || l.Id == listId).Select(l => l.Id));
            }

            // Lidarr skips a list without Enable Automatic Add even when asked for it alone.
            return Lists().Where(l => l.EnableAutomaticAdd && (listId == null || l.Id == listId))
                .Select(l => _commandQueue.Push(new ImportListSyncCommand(l.Id)).Id)
                .ToList();
        }

        // The "Spotify Playlists (AlbumManager)" import lists.
        private List<ImportListDefinition> Lists()
        {
            return _importLists.All().Where(d => d.Implementation == nameof(SpotifyPlaylistTracks)).ToList();
        }

        // ------------------------------------------------------------ library changes

        public void Handle(TrackFileAddedEvent message) => Later();
        public void Handle(TrackFileDeletedEvent message) => Later();
        public void Handle(TrackFileRenamedEvent message) => Later();
        public void Handle(ArtistRenamedEvent message) => Later();
        public void Handle(ArtistMovedEvent message) => Later();
        public void Handle(ArtistAddedEvent message) => Later();
        public void Handle(ArtistsDeletedEvent message) => Later();
        public void Handle(AlbumAddedEvent message) => Later();
        public void Handle(AlbumDeletedEvent message) => Later();
        public void Handle(AlbumEditedEvent message) => Later();
        public void Handle(ArtistEditedEvent message) => Later();

        // A release switched with its files moved along (the release rules) publishes only this.
        public void Handle(AlbumUpdatedEvent message) => Later();
        public void Handle(AlbumInfoRefreshedEvent message) => Later();

        // A restart drops a look that was still waiting.
        public void Handle(ApplicationStartedEvent message) => Later();

        public void Handle(ProviderAddedEvent<IImportList> message) => ListSaved(message.Definition);
        public void Handle(ProviderUpdatedEvent<IImportList> message) => ListSaved(message.Definition);

        // A playlist list saved with other playlists picked: synced at once. Lidarr's Import List Sync
        // would leave the list alone until its hour is up. New playlists are listed right away, their
        // songs once read.
        private void ListSaved(ProviderDefinition definition)
        {
            if (definition is not ImportListDefinition list || list.Settings is not SpotifyPlaylistTracksSettings settings ||
                !list.EnableAutomaticAdd)
            {
                return;
            }

            var picked = (settings.PlaylistIds ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
            var changed = _store.Update(d =>
            {
                var added = picked.Where(id => d.Playlists.All(p => p.SpotifyId != id)).ToList();
                d.Playlists.AddRange(added.Select(id => new StoredPlaylist { SpotifyId = id, ListId = list.Id, Name = "New playlist" }));
                var removed = d.Playlists.Any(p => p.ListId == list.Id && !picked.Contains(p.SpotifyId));
                return (added.Count > 0 || removed, added.Count > 0);
            });
            if (changed)
            {
                _commandQueue.Push(new ImportListSyncCommand(list.Id));
                return;
            }

            // Other settings (Jellyfin user, path mappings): the Jellyfin playlists follow them at once.
            Task.Run(() =>
            {
                try
                {
                    Refresh();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Playlists: updating Jellyfin after the list was saved failed");
                }
            });
        }

        // An import list deleted: its playlists go at the next look (Refresh → DropOrphans).
        public void Handle(ProviderDeletedEvent<IImportList> message) => Later();

        // Runs on Lidarr's event threads (imports, renames): only moves the timer, never waits for the
        // store's lock (a sync may hold it for a while). Refresh finds out whether there is anything to do.
        private void Later(TimeSpan? delay = null)
        {
            lock (_timer)
            {
                var now = Environment.TickCount64;
                _changedSince = _changedSince == 0 ? now : _changedSince;
                var latest = Math.Max(0, _changedSince + (long)SettleAtMost.TotalMilliseconds - now);
                _timer.Change(Math.Min((long)(delay ?? Settle).TotalMilliseconds, latest), Timeout.Infinite);
            }
        }

        private void RunLater()
        {
            lock (_timer)
            {
                _changedSince = 0;
            }

            try
            {
                Refresh(true);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Playlists: updating after library changes failed");
            }
        }

        public List<string> UnscannedFolders()
        {
            var audio = MediaFileExtensions.Extensions;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            return _rootFolders.All().Select(r => r.Path)
                .Where(path => _mediaFileService.GetFilesWithBasePath(path).Count > 0 &&
                               !(Directory.Exists(path) &&
                                 Directory.EnumerateFiles(path, "*", options).Any(f => audio.Contains(Path.GetExtension(f)))))
                .ToList();
        }

        // Looked up again here, so a folder that has files by now keeps its records. A folder that
        // isn't there at all is never cleared.
        public void ForgetFiles()
        {
            foreach (var path in UnscannedFolders().Where(Directory.Exists))
            {
                _logger.Info("Playlists: {0} has no music files, removing Lidarr's records of the files there", path);
                _fileCleanup.Clean(path, new List<string>());
            }
        }

        public void Refresh() => Refresh(false);

        // onlyChanges: Jellyfin is only asked about lists whose songs on disk changed.
        private void Refresh(bool onlyChanges)
        {
            _work.Wait();
            try
            {
                if (_store.Read(d => d.Playlists.Count == 0 && d.JellyfinDeletes.Count == 0 && d.SpotifyLists.Count == 0))
                {
                    return;
                }

                var lists = Lists();
                DropOrphans(lists.Select(l => l.Id).ToHashSet());
                _store.Update(data => (true, Resolve(data)));
                var pass = new JellyfinPass();
                foreach (var list in lists)
                {
                    UpdateJellyfin(list.Id, list.Settings as SpotifyPlaylistTracksSettings, pass, onlyChanges);
                }

                if (lists.Count == 0)
                {
                    // Only the deletes of playlists whose list is gone.
                    UpdateJellyfin(0, null, pass, onlyChanges);
                }

                TagJellyfin(pass, onlyChanges);
                BringInSongs();
            }
            finally
            {
                _work.Release();
            }
        }

        public void ChooseDelete(PlaylistDeleteRequest request)
        {
            _store.Update(d =>
            {
                if (d.Playlists.All(p => p.SpotifyId != request.SpotifyId))
                {
                    throw new InvalidOperationException("No such playlist");
                }

                d.DeleteChoices[request.SpotifyId] = new PlaylistDeleteChoice { DeleteFiles = request.DeleteFiles, At = DateTime.UtcNow };
                return (true, true);
            });
        }

        public void Edit(PlaylistEditRequest request)
        {
            var turned = _store.Update(d =>
            {
                var playlist = d.Playlists.FirstOrDefault(p => p.SpotifyId == request.SpotifyId)
                               ?? throw new InvalidOperationException("No such playlist");
                playlist.QualityProfileId = Math.Max(0, request.QualityProfileId);
                playlist.RootFolderPath = string.IsNullOrWhiteSpace(request.RootFolderPath) ? null : request.RootFolderPath;

                // As Lidarr's own tag input takes them.
                playlist.Tags = (request.Tags ?? new List<string>())
                    .Select(t => Regex.Replace((t ?? string.Empty).Trim().ToLowerInvariant(), @"\s+", "-"))
                    .Select(t => Regex.Replace(t, "[^a-z0-9-]", string.Empty))
                    .Where(t => t.Length > 0)
                    .Distinct()
                    .ToList();
                return (playlist.Monitored != request.Monitored, true);
            });

            // Last, so a search it starts already adds with the new settings.
            if (turned)
            {
                Monitor(request.SpotifyId, request.Monitored);
            }
        }

        public void Monitor(string spotifyId, bool monitored)
        {
            _work.Wait();
            try
            {
                _store.Update(d =>
                {
                    var playlist = d.Playlists.FirstOrDefault(p => p.SpotifyId == spotifyId)
                                   ?? throw new InvalidOperationException("No such playlist");
                    playlist.Monitored = monitored;
                    if (monitored)
                    {
                        // Turned on: everything is tried now, whenever it was last.
                        foreach (var id in playlist.Tracks.Select(t => t.SpotifyId).Where(id => id != null))
                        {
                            d.AutoAdded.Remove(id);
                            d.AutoSearched.Remove(id);
                        }
                    }

                    return (true, true);
                });
                if (monitored)
                {
                    BringInSongs();
                }
            }
            finally
            {
                _work.Release();
            }
        }

        // Songs asked for before they were in Lidarr are searched once they are. Monitored playlists: Add for their songs that aren't in Lidarr and Search for the missing
        // ones, as the buttons would, each song at most once per MonitorRetry (a song Add can't bring
        // in, or no source has, isn't asked for at every library change). Called after every look at
        // the library, so songs are searched as soon as their album has arrived. _work held.
        private void BringInSongs()
        {
            var commands = _store.Update(d =>
            {
                var now = DateTime.UtcNow;
                bool Due(Dictionary<string, DateTime> asked, PlaylistEntry t) =>
                    t.SpotifyId != null && (!asked.TryGetValue(t.SpotifyId, out var at) || now - at >= PlaylistData.MonitorRetry);

                var result = new List<Command>();
                var entries = d.Playlists.SelectMany(p => p.Tracks).Where(t => t.SpotifyId != null).ToLookup(t => t.SpotifyId);
                var arrived = new List<string>();
                var changed = false;
                foreach (var (id, at) in d.SearchAfterAdd.ToList())
                {
                    var song = entries[id].FirstOrDefault();
                    var ready = song != null && PlaylistSearchService.CanSearch(song);
                    if (ready)
                    {
                        arrived.Add(id);
                        d.AutoSearched[id] = now;
                    }

                    if (ready || song == null || song.Status == EntryStatus.OnDisk || now - at > PlaylistData.MonitorRetry)
                    {
                        d.SearchAfterAdd.Remove(id);
                        changed = true;
                    }
                }

                if (arrived.Count > 0)
                {
                    result.Add(new SearchPlaylistSongsCommand { PlaylistId = string.Empty, TrackIds = arrived });
                }

                foreach (var p in d.Playlists.Where(p => p.Monitored))
                {
                    var add = p.Tracks.Where(t => PlaylistAddService.CanAdd(t) && Due(d.AutoAdded, t)).Select(t => t.SpotifyId).Distinct().ToList();
                    var search = p.Tracks.Where(t => PlaylistSearchService.CanSearch(t) && Due(d.AutoSearched, t)).Select(t => t.SpotifyId).Distinct().ToList();
                    if (add.Count > 0)
                    {
                        add.ForEach(id => d.AutoAdded[id] = now);
                        result.Add(new AddPlaylistSongsCommand { PlaylistId = p.SpotifyId, TrackIds = add });
                    }

                    if (search.Count > 0)
                    {
                        search.ForEach(id => d.AutoSearched[id] = now);
                        result.Add(new SearchPlaylistSongsCommand { PlaylistId = p.SpotifyId, TrackIds = search });
                    }
                }

                return (result, changed || result.Count > 0);
            });

            foreach (var command in commands)
            {
                if (command is AddPlaylistSongsCommand add)
                {
                    _commandQueue.Push(add);
                }
                else
                {
                    _commandQueue.Push((SearchPlaylistSongsCommand)command);
                }
            }
        }

        // Playlists whose import list was deleted: dropped, their Jellyfin playlists deleted at the next
        // Jellyfin update. Their files stay: deleting a whole list isn't saying the music should go.
        private void DropOrphans(HashSet<int> listIds)
        {
            // What deleted Saved Albums and Followed Artists lists held.
            var all = _importLists.All().Select(l => l.Id).ToHashSet();
            _store.Update(data =>
            {
                var gone = data.SpotifyLists.Keys.Where(id => !all.Contains(id)).ToList();
                gone.ForEach(id => data.SpotifyLists.Remove(id));
                return (0, gone.Count > 0);
            });
            if (!_store.Read(d => d.Playlists.Any(p => !listIds.Contains(p.ListId))))
            {
                return;
            }

            // One another list syncs as well is handed over to it, with its songs and settings.
            var elsewhere = SyncedElsewhere(0);
            _store.Update(data =>
            {
                var orphans = data.Playlists.Where(p => !listIds.Contains(p.ListId)).ToList();
                foreach (var moved in orphans.Where(p => p.SpotifyId != null && elsewhere.ContainsKey(p.SpotifyId)).ToList())
                {
                    moved.ListId = elsewhere[moved.SpotifyId];
                    orphans.Remove(moved);
                    _logger.Info("Playlists: \"{0}\": its import list is gone, another one syncs it now", moved.Name);
                }

                if (orphans.Count == 0)
                {
                    return (0, true);
                }

                foreach (var gone in orphans)
                {
                    data.Playlists.Remove(gone);
                    if (!string.IsNullOrEmpty(gone.Jellyfin.PlaylistId) && !data.JellyfinDeletes.Contains(gone.Jellyfin.PlaylistId))
                    {
                        data.JellyfinDeletes.Add(gone.Jellyfin.PlaylistId);
                    }

                    _logger.Info("Playlists: \"{0}\" dropped, its import list is gone (files kept)", gone.Name);
                }

                // Search and Add states of songs no playlist has any more.
                var ids = data.Playlists.SelectMany(p => p.Tracks).Select(t => t.SpotifyId).Where(id => id != null).ToHashSet();
                foreach (var id in data.Searches.Keys.Where(k => !ids.Contains(k)).ToList())
                {
                    data.Searches.Remove(id);
                }

                foreach (var id in data.Adding.Keys.Where(k => !ids.Contains(k)).ToList())
                {
                    data.Adding.Remove(id);
                }

                lock (_jellyfinRetries)
                {
                    foreach (var id in orphans.Select(p => p.ListId).Distinct())
                    {
                        _jellyfinRetries.Remove(id);
                    }
                }

                return (orphans.Count, true);
            });
        }

        // ------------------------------------------------------------ Jellyfin

        // Each playlist of the list as a Jellyfin playlist of the files on disk, in Spotify's order.
        // Called with _work held; the store lock is only taken to read and to write the results.
        private void UpdateJellyfin(int listId, SpotifyPlaylistTracksSettings settings, JellyfinPass pass, bool onlyChanges)
        {
            var connection = Jellyfin();
            if (connection == null)
            {
                return;
            }

            var client = new JellyfinClient(connection.Url, connection.ApiKey);
            if (!pass.Deleted)
            {
                pass.Deleted = true;
                DeletePending(client);
            }

            if (settings == null)
            {
                return;
            }

            var jobs = _store.Read(d => d.Playlists.Where(p => p.ListId == listId).Select(p => new JellyfinJob
            {
                SpotifyId = p.SpotifyId,
                Name = p.Name,
                PlaylistId = p.Jellyfin.PlaylistId,
                Paths = p.Tracks.Where(t => t.Path != null).Select(t => t.Path).ToList()
            }).ToList());

            var mappings = Mappings(settings);
            var unseen = new HashSet<string>();
            if (jobs.Count == 0)
            {
                return;
            }

            var signature = string.Join("\n", new[] { connection.Url, connection.ApiKey, settings.JellyfinUser }
                .Concat(mappings.Select(m => m.Key + "\t" + m.Value))
                .Concat(jobs.SelectMany(j => new[] { j.SpotifyId, j.Name }.Concat(j.Paths))));
            if (onlyChanges && _jellyfinDone.TryGetValue(listId, out var done) && done == signature)
            {
                return;
            }

            _jellyfinDone.Remove(listId);

            var (userId, byPath, down) = JellyfinFiles(client, settings, pass);
            foreach (var job in jobs)
            {
                if (down != null)
                {
                    job.Error = down;
                    continue;
                }

                try
                {
                    var ids = new List<string>();
                    string outside = null;
                    foreach (var path in job.Paths)
                    {
                        var jellyfinPath = JellyfinClient.NormalizePath(MapPath(path, mappings));
                        if (byPath.TryGetValue(jellyfinPath, out var item))
                        {
                            ids.Add(item.Id);
                        }
                        else
                        {
                            job.NotFound++;
                            unseen.Add(jellyfinPath);
                            outside ??= OutsideLibraries(client, pass, jellyfinPath) ? jellyfinPath : null;
                        }
                    }

                    // No scan would ever find those: the path mapping is what's wrong.
                    if (outside != null)
                    {
                        job.Error = $"no library has {outside.Substring(0, outside.LastIndexOfAny(new[] { '/', '\\' }) + 1)} " +
                                    $"(its libraries: {string.Join(", ", pass.Libraries)}). Set Jellyfin Path Mappings in the playlist list's settings.";
                    }

                    // Jellyfin keeps a file once in a playlist (two songs may share one).
                    ids = ids.Distinct().ToList();

                    var items = string.IsNullOrEmpty(job.PlaylistId) ? null : client.PlaylistItemsAsync(job.PlaylistId, userId).GetAwaiter().GetResult();
                    if (items == null)
                    {
                        if (ids.Count == 0)
                        {
                            // Nothing on disk yet: the playlist is made once there is.
                            job.PlaylistId = null;
                            job.Done = true;
                            continue;
                        }

                        job.PlaylistId = client.CreatePlaylistAsync(job.Name, userId, ids).GetAwaiter().GetResult();
                        _logger.Info("Playlists: created Jellyfin playlist \"{0}\" ({1} tracks)", job.Name, ids.Count);
                    }
                    else
                    {
                        if (!items.Select(i => i.ItemId).SequenceEqual(ids))
                        {
                            client.ReplaceItemsAsync(job.PlaylistId, userId, items.Select(i => i.EntryId).ToList(), ids).GetAwaiter().GetResult();
                            _logger.Info("Playlists: updated Jellyfin playlist \"{0}\" ({1} tracks)", job.Name, ids.Count);
                        }

                        var storedName = _store.Read(d => d.Playlists.FirstOrDefault(p => p.SpotifyId == job.SpotifyId)?.Jellyfin.Name);
                        if (storedName != null && storedName != job.Name)
                        {
                            client.RenameAsync(job.PlaylistId, userId, job.Name).GetAwaiter().GetResult();
                        }
                    }

                    job.ItemIds = ids;
                    job.Done = true;
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: Jellyfin playlist \"{0}\" could not be updated", job.Name);
                    job.Error = ex.Message;
                }
            }

            _store.Update(data =>
            {
                foreach (var job in jobs)
                {
                    var p = data.Playlists.FirstOrDefault(x => x.SpotifyId == job.SpotifyId);
                    if (p == null)
                    {
                        continue;
                    }

                    p.Jellyfin.Error = job.Error;
                    p.Jellyfin.NotFound = job.NotFound;
                    if (job.Done)
                    {
                        p.Jellyfin.PlaylistId = job.PlaylistId;
                        p.Jellyfin.Name = job.PlaylistId != null ? job.Name : null;
                        p.Jellyfin.ItemIds = job.ItemIds ?? new List<string>();
                        p.Jellyfin.SyncedAt = DateTime.UtcNow;
                    }
                }

                return (true, true);
            });

            // Files Jellyfin doesn't list yet: tell it about them, and look again in a bit (a few times
            // for the same files; a wrong path mapping would never resolve).
            lock (_jellyfinRetries)
            {
                var ok = jobs.All(j => j.Error == null);
                if (unseen.Count == 0)
                {
                    _jellyfinRetries.Remove(listId);
                    if (ok)
                    {
                        _jellyfinDone[listId] = signature;
                    }

                    return;
                }

                var files = string.Join("\n", unseen.OrderBy(p => p, StringComparer.Ordinal));
                var retry = _jellyfinRetries.TryGetValue(listId, out var r) && r.Files == files ? r : (Count: 0, Files: files);
                if (retry.Count >= JellyfinRetries)
                {
                    if (ok)
                    {
                        _jellyfinDone[listId] = signature;
                    }

                    return;
                }

                _jellyfinRetries[listId] = (retry.Count + 1, files);
            }

            try
            {
                client.MediaUpdatedAsync(unseen.Take(500)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Playlists: Jellyfin didn't take the new files");
            }

            _logger.Debug("Playlists: Jellyfin doesn't list {0} files yet, e.g. {1}; checking again in {2}", unseen.Count, unseen.First(), JellyfinRetry);
            _retryTimer.Change(JellyfinRetry, Timeout.InfiniteTimeSpan);
        }

        // Whether no Jellyfin library holds the path. False when Jellyfin doesn't say (asked once per pass).
        private bool OutsideLibraries(JellyfinClient client, JellyfinPass pass, string path)
        {
            if (pass.Libraries == null)
            {
                try
                {
                    pass.Libraries = client.LibraryFoldersAsync().GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: Jellyfin's libraries");
                    pass.Libraries = new List<string>();
                }
            }

            return pass.Libraries.Count > 0 &&
                   !pass.Libraries.Any(l => path.StartsWith(l + "/", StringComparison.OrdinalIgnoreCase) ||
                                            path.StartsWith(l + "\\", StringComparison.OrdinalIgnoreCase));
        }

        // The user and the audio files, asked once per pass: a Jellyfin that is down is waited for once,
        // not for every playlist.
        private (string Id, Dictionary<string, AudioItem> ByPath, string Error) JellyfinFiles(JellyfinClient client, SpotifyPlaylistTracksSettings settings, JellyfinPass pass)
        {
            var key = settings.JellyfinUser ?? string.Empty;
            if (!pass.Users.TryGetValue(key, out var user))
            {
                try
                {
                    var id = client.UserIdAsync(settings.JellyfinUser).GetAwaiter().GetResult();
                    user = (id, client.AudioByPathAsync(id, JellyfinTags).GetAwaiter().GetResult(), null);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: Jellyfin playlists could not be updated");
                    user = (null, null, ex.Message);
                }

                pass.Users[key] = user;
            }

            return user;
        }

        // Tags in Jellyfin where each song comes from: PlaylistTag when a playlist has it, AlbumTag when
        // its album is in the Saved Albums list, ArtistTag when its artist is in the Followed Artists list;
        // every one that applies. Albums and artists carry their songs' tags, but ArtistTag only a followed
        // artist (not others named on their songs), and AlbumTag only album artists. Everything else loses
        // the tags. Called with _work held.
        private void TagJellyfin(JellyfinPass pass, bool onlyChanges)
        {
            var connection = Jellyfin();
            var lists = Lists().Where(l => l.Settings is SpotifyPlaylistTracksSettings)
                .ToDictionary(l => l.Id, l => (SpotifyPlaylistTracksSettings)l.Settings);
            if (connection == null || lists.Count == 0)
            {
                return;
            }

            var defaults = lists.OrderBy(l => l.Key).First().Value;
            var (wanted, playlistPaths, followed, followedFiles) = TaggedFiles(lists, defaults);
            var playlists = _store.Read(d => d.Playlists.Where(p => !string.IsNullOrEmpty(p.Jellyfin.PlaylistId))
                .ToDictionary(p => p.Jellyfin.PlaylistId, p => p.ThisIs));
            var signature = string.Join("\n", new[] { connection.Url, connection.ApiKey }
                .Concat(playlists.Where(p => p.Value).Select(p => p.Key).OrderBy(id => id, StringComparer.Ordinal))
                .Concat(followed.OrderBy(name => name, StringComparer.Ordinal))
                .Concat(wanted.Select(w => w.Key + "\t" + string.Join(",", w.Value.OrderBy(t => t, StringComparer.Ordinal)))
                    .OrderBy(line => line, StringComparer.Ordinal)));
            if (onlyChanges && _jellyfinTagged == signature)
            {
                return;
            }

            _jellyfinTagged = null;
            var client = new JellyfinClient(connection.Url, connection.ApiKey);
            var (userId, byPath, down) = JellyfinFiles(client, defaults, pass);
            if (down != null)
            {
                return;
            }

            try
            {
                var none = new HashSet<string>();
                var songs = byPath.Values.Select(item => (Item: item, Tags: wanted.GetValueOrDefault(item.Path) ?? none)).ToList();
                var containers = new Dictionary<string, HashSet<string>>();
                void Give(string id, IEnumerable<string> tags)
                {
                    if (!containers.TryGetValue(id, out var has))
                    {
                        containers[id] = has = new HashSet<string>();
                    }

                    has.UnionWith(tags);
                }

                // Followed artists Jellyfin names as Lidarr does on at least one of their songs.
                var named = byPath.Values
                    .Where(item => followedFiles.TryGetValue(item.Path, out var owner) && item.Artists.Any(a => SpotifyLibrary.NameKey(a.Name) == owner))
                    .Select(item => followedFiles[item.Path])
                    .ToHashSet();

                foreach (var (item, tags) in songs)
                {
                    if (item.AlbumId != null && tags.Count > 0)
                    {
                        Give(item.AlbumId, tags);
                    }

                    foreach (var (id, name) in item.Artists)
                    {
                        var albumArtist = item.AlbumArtistIds.Contains(id);
                        var give = tags.Where(t => t == PlaylistTag || (t == AlbumTag && albumArtist)).ToList();
                        // One Jellyfin spells otherwise throughout: the sole album artist of their songs.
                        var key = SpotifyLibrary.NameKey(name) ?? string.Empty;
                        if (followed.Contains(key) ||
                            (albumArtist && item.AlbumArtistIds.Count == 1 && key != "various artists" &&
                             followedFiles.TryGetValue(item.Path, out var owner) && !named.Contains(owner)))
                        {
                            give.Add(ArtistTag);
                        }

                        if (give.Count > 0)
                        {
                            Give(id, give);
                        }
                    }
                }

                var changes = songs.Where(s => !s.Item.Tags.SetEquals(s.Tags)).Select(s => (s.Item.Id, s.Tags)).ToList();
                var current = client.AlbumTagsAsync(userId, JellyfinTags).GetAwaiter().GetResult()
                    .Concat(client.ArtistTagsAsync(userId, JellyfinTags).GetAwaiter().GetResult());
                changes.AddRange(current.Where(c => !c.Value.SetEquals(containers.GetValueOrDefault(c.Key) ?? none))
                    .Select(c => (c.Key, containers.GetValueOrDefault(c.Key) ?? none)));
                var thisIs = new HashSet<string> { ThisIsTag };
                changes.AddRange(client.PlaylistTagsAsync(userId, JellyfinTags).GetAwaiter().GetResult()
                    .Where(c => c.Value.SetEquals(playlists.GetValueOrDefault(c.Key) ? thisIs : none) == false)
                    .Select(c => (c.Key, playlists.GetValueOrDefault(c.Key) ? thisIs : none)));
                if (changes.Count > 0)
                {
                    _logger.Info("Playlists: updating the Jellyfin tags of {0} songs, albums, artists and playlists", changes.Count);
                }

                foreach (var (id, tags) in changes)
                {
                    client.SetTagsAsync(id, userId, JellyfinTags, tags).GetAwaiter().GetResult();
                }

                var unseen = wanted.Keys.Where(path => !byPath.ContainsKey(path)).ToList();
                if (unseen.Count == 0)
                {
                    _jellyfinTagged = signature;
                    lock (_jellyfinRetries)
                    {
                        _jellyfinRetries.Remove(TagRetries);
                    }

                    return;
                }

                // Files Jellyfin doesn't list yet are tagged at a later pass. For playlist songs
                // UpdateJellyfin asks for one; for the other saved or followed files it is asked here.
                var others = unseen.Where(path => !playlistPaths.Contains(path)).OrderBy(path => path, StringComparer.Ordinal).ToList();
                if (others.Count == 0)
                {
                    return;
                }

                var files = string.Join("\n", others);
                lock (_jellyfinRetries)
                {
                    var retry = _jellyfinRetries.TryGetValue(TagRetries, out var r) && r.Files == files ? r : (Count: 0, Files: files);
                    if (retry.Count >= JellyfinRetries)
                    {
                        _jellyfinTagged = signature;
                        return;
                    }

                    _jellyfinRetries[TagRetries] = (retry.Count + 1, files);
                }

                client.MediaUpdatedAsync(others.Take(500)).GetAwaiter().GetResult();
                _retryTimer.Change(JellyfinRetry, Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: Jellyfin tags could not be updated");
            }
        }

        // Jellyfin path -> the tags its file should have; which of those paths are playlist songs; the
        // names of the followed artists in the library; and the path -> name of their files.
        private (Dictionary<string, HashSet<string>> Tags, HashSet<string> PlaylistPaths, HashSet<string> Followed,
                 Dictionary<string, string> FollowedFiles) TaggedFiles(
            Dictionary<int, SpotifyPlaylistTracksSettings> lists, SpotifyPlaylistTracksSettings defaults)
        {
            var (songs, library) = _store.Read(d => (
                d.Playlists.SelectMany(p => p.Tracks.Where(t => t.Path != null).Select(t => (p.ListId, t.Path))).ToList(),
                SpotifyLibrary.Of(d)));

            var tags = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var playlistPaths = new HashSet<string>(StringComparer.Ordinal);
            var followed = new HashSet<string>(StringComparer.Ordinal);
            var followedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
            string Tag(string path, SpotifyPlaylistTracksSettings settings, string tag)
            {
                var seen = JellyfinClient.NormalizePath(MapPath(path, Mappings(settings)));
                if (!tags.TryGetValue(seen, out var has))
                {
                    tags[seen] = has = new HashSet<string>();
                }

                has.Add(tag);
                return seen;
            }

            foreach (var song in songs.Where(s => lists.ContainsKey(s.ListId)))
            {
                playlistPaths.Add(Tag(song.Path, lists[song.ListId], PlaylistTag));
            }

            var artists = _artistService.GetAllArtists();
            foreach (var artist in artists.Where(library.Followed))
            {
                var name = SpotifyLibrary.NameKey(artist.Name) ?? string.Empty;
                if (name.Length > 0)
                {
                    followed.Add(name);
                }

                foreach (var file in _mediaFileService.GetFilesByArtist(artist.Id))
                {
                    followedFiles[Tag(file.Path, defaults, ArtistTag)] = name;
                }
            }

            var artistByMetadata = artists.GroupBy(a => a.ArtistMetadataId).ToDictionary(g => g.Key, g => g.First());
            foreach (var album in _albumService.GetAllAlbums().Where(a => library.Saved(a, artistByMetadata.GetValueOrDefault(a.ArtistMetadataId))))
            {
                foreach (var file in _mediaFileService.GetFilesByAlbum(album.Id))
                {
                    Tag(file.Path, defaults, AlbumTag);
                }
            }

            return (tags, playlistPaths, followed, followedFiles);
        }

        private static List<KeyValuePair<string, string>> Mappings(SpotifyPlaylistTracksSettings settings) =>
            (settings.JellyfinPathMappings ?? Enumerable.Empty<KeyValuePair<string, string>>())
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .OrderByDescending(kv => kv.Key.Length)
                .ToList();

        // Jellyfin playlists of playlists no longer synced.
        private void DeletePending(JellyfinClient client)
        {
            var deleted = new List<string>();
            foreach (var id in _store.Read(d => d.JellyfinDeletes.ToList()))
            {
                try
                {
                    // Already gone counts as done.
                    client.DeleteItemAsync(id).GetAwaiter().GetResult();
                    deleted.Add(id);
                    _logger.Info("Playlists: deleted Jellyfin playlist {0} (no longer synced)", id);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: could not delete Jellyfin playlist {0}; trying again later", id);
                }
            }

            if (deleted.Count > 0)
            {
                _store.Update(d => (true, d.JellyfinDeletes.RemoveAll(deleted.Contains) > 0));
            }
        }

        // The first Emby / Jellyfin connection (Settings → Connect) with an API key.
        private JellyfinConnection Jellyfin()
        {
            return _notifications.All()
                .Where(d => d.Implementation == nameof(MediaBrowser) && d.Settings is MediaBrowserSettings)
                .OrderBy(d => d.Id)
                .Select(d => (Definition: d, Settings: (MediaBrowserSettings)d.Settings))
                .Where(x => !string.IsNullOrWhiteSpace(x.Settings.Host) && !string.IsNullOrWhiteSpace(x.Settings.ApiKey))
                .Select(x => new JellyfinConnection
                {
                    Name = x.Definition.Name,
                    Url = (x.Settings.UseSsl ? "https://" : "http://") + x.Settings.Address,
                    ApiKey = x.Settings.ApiKey
                })
                .FirstOrDefault();
        }

        private sealed class JellyfinConnection
        {
            public string Name;
            public string Url;
            public string ApiKey;
        }

        // Lidarr's path as Jellyfin sees it (the longest matching mapping).
        private static string MapPath(string path, List<KeyValuePair<string, string>> mappings)
        {
            foreach (var kv in mappings)
            {
                var from = kv.Key.TrimEnd('/', '\\');
                if (path.StartsWith(from + "/", StringComparison.Ordinal) || path.StartsWith(from + "\\", StringComparison.Ordinal))
                {
                    return kv.Value.TrimEnd('/', '\\') + path.Substring(from.Length);
                }
            }

            return path;
        }

        // What one update of Jellyfin shares between the lists.
        private sealed class JellyfinPass
        {
            public bool Deleted;
            public List<string> Libraries;
            public readonly Dictionary<string, (string Id, Dictionary<string, AudioItem> ByPath, string Error)> Users =
                new Dictionary<string, (string, Dictionary<string, AudioItem>, string)>();
        }

        private sealed class JellyfinJob
        {
            public string SpotifyId;
            public string Name;
            public string PlaylistId;
            public List<string> Paths;
            public List<string> ItemIds;
            public int NotFound;
            public bool Done;
            public string Error;
        }

        // ------------------------------------------------------------ Playlists page

        public HashSet<int> PlaylistOnlyAlbums(IEnumerable<Album> albums, IReadOnlyDictionary<int, Artist> artistByMetadata, Func<int, int> trackFiles)
        {
            var (addedAlbums, addedArtists, library) = _store.Read(d => (d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                                                                         d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase),
                                                                         SpotifyLibrary.Of(d)));
            if (addedAlbums.Count == 0 && addedArtists.Count == 0)
            {
                return new HashSet<int>();
            }

            bool Kept(Album a)
            {
                var artist = artistByMetadata.GetValueOrDefault(a.ArtistMetadataId);
                return library.Saved(a, artist) || library.Followed(artist);
            }

            return albums.Where(a => !a.Monitored && !Kept(a) &&
                                     (addedAlbums.Contains(a.ForeignAlbumId) ||
                                      (artistByMetadata.TryGetValue(a.ArtistMetadataId, out var artist) &&
                                       addedArtists.Contains(artist.ForeignArtistId) && trackFiles(a.Id) == 0)))
                .Select(a => a.Id)
                .ToHashSet();
        }

        public PlaylistsOverview Overview()
        {
            var lists = Lists();
            var result = _store.Read(d => new PlaylistsOverview
            {
                Playlists = d.Playlists.Select(p => new PlaylistSummary
                {
                    SpotifyId = p.SpotifyId,
                    ListId = p.ListId,
                    Name = p.Name,
                    Owner = p.Owner,
                    Description = p.Description,
                    ImageUrl = p.ImageUrl,
                    SyncedAt = p.SyncedAt,
                    SyncError = p.SyncError,
                    Monitored = p.Monitored,
                    ThisIs = p.ThisIs,
                    Counts = Counts(p.Tracks),
                    Jellyfin = JellyfinInfo(p)
                }).ToList()
            });
            var jellyfin = Jellyfin();
            result.Jellyfin = jellyfin?.Name;
            result.Lists = lists.Select(l => new PlaylistListInfo
            {
                Id = l.Id,
                Name = l.Name,
                Enabled = l.EnableAutomaticAdd,
                Jellyfin = jellyfin != null
            }).ToList();
            var names = result.Lists.ToDictionary(l => l.Id, l => l.Name);
            result.Playlists.ForEach(p => p.ListName = names.TryGetValue(p.ListId, out var n) ? n : null);
            return result;
        }

        public PlaylistDetail Detail(string spotifyId)
        {
            var now = DateTime.UtcNow;
            var detail = _store.Read(d =>
            {
                var p = d.Playlists.FirstOrDefault(x => x.SpotifyId == spotifyId);
                return p == null ? null : new PlaylistDetail
                {
                    SpotifyId = p.SpotifyId,
                    ListId = p.ListId,
                    Name = p.Name,
                    Owner = p.Owner,
                    Description = p.Description,
                    ImageUrl = p.ImageUrl,
                    SyncedAt = p.SyncedAt,
                    SyncError = p.SyncError,
                    Monitored = p.Monitored,
                    ThisIs = p.ThisIs,
                    QualityProfileId = p.QualityProfileId,
                    RootFolderPath = p.RootFolderPath,
                    Tags = p.Tags,
                    Counts = Counts(p.Tracks),
                    Jellyfin = JellyfinInfo(p),
                    Tracks = p.Tracks.Select((t, i) => TrackInfo(d, t, i + 1, now)).ToList()
                };
            });
            if (detail == null)
            {
                return null;
            }

            AddLibraryInfo(detail.Tracks);
            EndAlbumSearches(detail.Tracks);
            return detail;
        }

        // kind "wanted": the songs not downloaded; "activity": the songs searched in the last week;
        // "library": the songs in Lidarr (their album, or their file on another), for the markers on
        // Lidarr's pages.
        public PlaylistSongs Songs(string kind)
        {
            var activity = kind == "activity";
            var library = kind == "library";
            var now = DateTime.UtcNow;
            var result = _store.Read(d =>
            {
                var songs = new List<PlaylistTrackInfo>();
                var byId = new Dictionary<string, PlaylistTrackInfo>();
                // "This Is" playlists count as wanted only when monitored; a song searched from one is
                // activity like any other.
                foreach (var p in d.Playlists.Where(p => !p.ThisIs || library || activity || p.Monitored))
                {
                    var position = 0;
                    foreach (var t in p.Tracks)
                    {
                        position++;
                        if (activity
                                ? t.SpotifyId == null || !d.Searches.TryGetValue(t.SpotifyId, out var s) || now - s.At > ActivityFor
                                : library
                                    ? t.AlbumId == 0 && t.ArtistId == 0
                                    : t.Status is EntryStatus.OnDisk or EntryStatus.Unavailable)
                        {
                            continue;
                        }

                        var link = new PlaylistLink { SpotifyId = p.SpotifyId, Name = p.Name };
                        if (t.SpotifyId != null && byId.TryGetValue(t.SpotifyId, out var seen))
                        {
                            if (!seen.Playlists.Any(x => x.SpotifyId == p.SpotifyId))
                            {
                                seen.Playlists.Add(link);
                            }

                            continue;
                        }

                        var info = TrackInfo(d, t, position, now, activity);
                        info.Playlists = new List<PlaylistLink> { link };
                        songs.Add(info);
                        if (t.SpotifyId != null)
                        {
                            byId[t.SpotifyId] = info;
                        }
                    }
                }

                return new PlaylistSongs { Songs = songs };
            });
            AddLibraryInfo(result.Songs);
            EndAlbumSearches(result.Songs);
            return result;
        }

        public PlaylistSearchStatus SearchStatus()
        {
            var running = PlaylistSearchService.SearchRunning;
            // Without a run, a song still "in progress" was left by one that stopped (just started: the
            // command is on its way).
            var since = DateTime.UtcNow - (running ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(2));
            var active = _store.Read(d => d.Searches.Values.Count(s => s.At > since &&
                (s.State == SearchState.Queued || s.State == SearchState.Searching ||
                 s.State == SearchState.Downloading || s.State == SearchState.Importing)));
            return new PlaylistSearchStatus { Running = running, Active = active };
        }

        // Activity → Queue shows the searches of the last week (Wanted and the playlist page only the last day's).
        private static readonly TimeSpan ActivityFor = TimeSpan.FromDays(7);

        private static PlaylistTrackInfo TrackInfo(PlaylistData d, PlaylistEntry t, int position, DateTime now, bool activity = false)
        {
            // The last Search, while the song is still missing (and for a day, unless it's still running);
            // for Activity also once it's in (for a week).
            var search = t.SpotifyId != null && d.Searches.TryGetValue(t.SpotifyId, out var s) &&
                         (activity ? now - s.At < ActivityFor : t.Status != EntryStatus.OnDisk && now - s.At < TimeSpan.FromDays(1)) ? s : null;
            if (search != null && t.Status == EntryStatus.OnDisk && search.State != SearchState.Imported)
            {
                // In by the album search (or by hand) since: shown as done.
                search = new SongSearch { State = SearchState.Imported, Text = search.State == SearchState.AlbumSearch ? "Imported (whole album)" : "Imported", At = search.At };
            }

            var adding = t.Status == EntryStatus.NotInLibrary && t.AlbumId == 0 && t.SpotifyId != null &&
                         d.Adding.TryGetValue(t.SpotifyId, out var at) && now - at < PlaylistData.AddingFor;
            return new PlaylistTrackInfo
            {
                Position = position,
                SpotifyId = t.SpotifyId,
                Title = t.Title,
                Artists = t.Artists,
                Album = t.Album,
                AlbumType = t.AlbumType,
                DurationMs = t.DurationMs,
                AddedAt = t.AddedAt,
                Status = t.Status,
                ArtistId = t.ArtistId,
                AlbumId = t.AlbumId,
                TrackId = t.TrackId,
                OtherAlbum = t.OtherAlbum,
                OtherVersionMs = t.OtherVersionMs,
                File = t.Path != null ? Path.GetFileName(t.Path) : null,
                Mapped = t.AlbumMbid != null || t.ArtistMbid != null,
                Adding = adding,
                CanAdd = PlaylistAddService.CanAdd(t) && !adding,
                NoAlbumMatch = (t.Status == EntryStatus.NotInLibrary || t.Status == EntryStatus.Unmapped) && !t.Local && t.NoAlbum && !adding &&
                               (t.AlbumId == 0 ? t.AlbumMbid == null : PlaylistAddService.AlbumLacks(t)),
                AlbumLacks = PlaylistAddService.AlbumLacks(t),
                CanSearch = PlaylistSearchService.CanSearch(t),
                Picked = t.Link?.Picked == true,
                Linked = t.Link == null ? null : t.Link.ArtistName + " – " + t.Link.AlbumTitle + ": " + t.Link.TrackTitle,
                Search = search
            };
        }

        // A song searched as a whole album is followed through Lidarr: once no search command and no
        // download of the album is left, it is shown as failed (instead of "searching" for good). Only
        // what is shown changes.
        private void EndAlbumSearches(List<PlaylistTrackInfo> tracks)
        {
            var waiting = tracks.Where(t => t.Search?.State == SearchState.AlbumSearch).ToList();

            // A running song search asks for its albums only later.
            if (waiting.Count == 0 || PlaylistSearchService.SearchRunning)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var recent = now - AlbumSearchGrace;
            var busy = _commandQueue.All()
                .Where(c => c.Status == CommandStatus.Queued || c.Status == CommandStatus.Started || c.EndedAt > recent)
                .SelectMany(c => (c.Body as AlbumSearchCommand)?.AlbumIds ?? new List<int>())
                .ToHashSet();
            busy.UnionWith(_queue.GetQueue().Where(q => q.Album != null).Select(q => q.Album.Id));
            var held = _pendingReleases.All().Select(p => p.ArtistId).ToHashSet();
            foreach (var t in waiting.Where(t => t.Search.At < recent && !busy.Contains(t.AlbumId) && !held.Contains(t.ArtistId)))
            {
                t.Search = new SongSearch
                {
                    State = SearchState.Failed,
                    Text = (t.Search.Text ?? string.Empty).Replace("searching the whole album", "the album search brought no download"),
                    At = t.Search.At
                };
            }
        }

        // Links to Lidarr's artist and album pages, and the album's title there.
        private void AddLibraryInfo(List<PlaylistTrackInfo> tracks)
        {
            var albums = _albumService.ExistingAlbums(tracks.Where(t => t.AlbumId > 0).Select(t => t.AlbumId)).ToDictionary(a => a.Id);
            var artists = _artistService.ExistingArtists(tracks.Where(t => t.ArtistId > 0).Select(t => t.ArtistId)).ToDictionary(a => a.Id);
            foreach (var t in tracks)
            {
                if (albums.TryGetValue(t.AlbumId, out var album))
                {
                    t.LibraryAlbum = album.Title;
                    t.AlbumFid = album.ForeignAlbumId;
                    t.AlbumMonitored = album.Monitored;
                }

                if (artists.TryGetValue(t.ArtistId, out var artist))
                {
                    t.LibraryArtist = artist.Name;
                    t.ArtistFid = artist.Metadata?.Value?.ForeignArtistId;
                }
            }
        }

        private static Dictionary<string, int> Counts(List<PlaylistEntry> tracks) =>
            tracks.GroupBy(t => t.Status ?? EntryStatus.NotInLibrary).ToDictionary(g => g.Key, g => g.Count());

        private static PlaylistJellyfinInfo JellyfinInfo(StoredPlaylist p) => new PlaylistJellyfinInfo
        {
            PlaylistId = p.Jellyfin.PlaylistId,
            Tracks = p.Jellyfin.ItemIds.Count,
            SyncedAt = p.Jellyfin.SyncedAt,
            Error = p.Jellyfin.Error,
            NotFound = p.Jellyfin.NotFound
        };
    }

    // ---------------------------------------------------------------- page resources

    public class PlaylistsOverview
    {
        // The Emby / Jellyfin connection the playlists go to (its name), or null.
        public string Jellyfin { get; set; }
        public List<PlaylistListInfo> Lists { get; set; }
        public List<PlaylistSummary> Playlists { get; set; }
    }

    public class PlaylistListInfo
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public bool Jellyfin { get; set; }
    }

    public class PlaylistSummary
    {
        public string SpotifyId { get; set; }
        public int ListId { get; set; }
        public string ListName { get; set; }
        public string Name { get; set; }
        public string Owner { get; set; }
        public string Description { get; set; }
        public string ImageUrl { get; set; }
        public DateTime? SyncedAt { get; set; }
        public string SyncError { get; set; }
        public bool Monitored { get; set; }
        public bool ThisIs { get; set; }
        public Dictionary<string, int> Counts { get; set; }
        public PlaylistJellyfinInfo Jellyfin { get; set; }
    }

    public class PlaylistDetail : PlaylistSummary
    {
        public int QualityProfileId { get; set; }
        public string RootFolderPath { get; set; }
        public List<string> Tags { get; set; }
        public List<PlaylistTrackInfo> Tracks { get; set; }
    }

    public class PlaylistSongs
    {
        public List<PlaylistTrackInfo> Songs { get; set; }
    }

    public class PlaylistSearchStatus
    {
        public bool Running { get; set; }
        public int Active { get; set; }
    }

    public class PlaylistLink
    {
        public string SpotifyId { get; set; }
        public string Name { get; set; }
    }

    public class PlaylistJellyfinInfo
    {
        public string PlaylistId { get; set; }
        public int Tracks { get; set; }
        public DateTime? SyncedAt { get; set; }
        public string Error { get; set; }
        public int NotFound { get; set; }
    }

    public class PlaylistMonitorRequest
    {
        public string SpotifyId { get; set; }
        public bool Monitored { get; set; }
    }

    public class PlaylistDeleteRequest
    {
        public string SpotifyId { get; set; }
        public bool DeleteFiles { get; set; }
    }

    public class PlaylistEditRequest
    {
        public string SpotifyId { get; set; }
        public bool Monitored { get; set; }
        public int QualityProfileId { get; set; }
        public string RootFolderPath { get; set; }
        public List<string> Tags { get; set; }
    }

    public class PlaylistLinkRequest
    {
        // The song, and the downloaded track to link it to (or Unlink).
        public string SpotifyId { get; set; }
        public int TrackId { get; set; }
        public bool Unlink { get; set; }
    }

    // A downloaded track offered by Link….
    public class PlaylistLinkFile
    {
        public int TrackId { get; set; }
        public int TrackFileId { get; set; }
        public string Title { get; set; }
        public string Artist { get; set; }
        public string Album { get; set; }
        public int DurationMs { get; set; }
        public string File { get; set; }
    }

    public class PlaylistTrackInfo
    {
        public int Position { get; set; }
        public string SpotifyId { get; set; }
        public string Title { get; set; }
        public List<string> Artists { get; set; }
        public string Album { get; set; }
        public string AlbumType { get; set; }
        public int DurationMs { get; set; }
        public DateTime? AddedAt { get; set; }
        public string Status { get; set; }
        public bool Mapped { get; set; }
        public int ArtistId { get; set; }
        public int AlbumId { get; set; }

        // Lidarr's track (on the album's selected release), 0 when none matches.
        public int TrackId { get; set; }
        public bool OtherAlbum { get; set; }
        public int OtherVersionMs { get; set; }
        public string File { get; set; }
        public string LibraryArtist { get; set; }
        public string ArtistFid { get; set; }
        public string LibraryAlbum { get; set; }
        public string AlbumFid { get; set; }
        public bool AlbumMonitored { get; set; }

        // Add can bring it into Lidarr (its album or artist is known to Lidarr's metadata); Adding: asked,
        // waiting for Lidarr's refresh.
        public bool CanAdd { get; set; }

        // The link was picked with Find album….
        public bool Picked { get; set; }

        // Nothing to add: Add found no album of the artist with this song.
        public bool NoAlbumMatch { get; set; }
        public bool AlbumLacks { get; set; }
        public bool Adding { get; set; }

        // Search can download it (Missing); Search: the last search's state.
        public bool CanSearch { get; set; }
        public SongSearch Search { get; set; }

        // Linked by hand: what to (artist – album: track), else null.
        public string Linked { get; set; }

        // Songs(): the playlists that have the song (its position is in the first).
        public List<PlaylistLink> Playlists { get; set; }
    }
}
