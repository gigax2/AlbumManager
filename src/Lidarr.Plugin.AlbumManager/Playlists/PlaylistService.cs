using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Emby;
using NzbDrone.Core.Queue;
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

        // Queues Lidarr's Import List Sync for every enabled playlist list (or one); returns the command ids.
        List<int> SyncLists(int? listId);

        // Looks at the library and updates Jellyfin now (Playlists page → Update Jellyfin).
        void Refresh();
    }

    public class PlaylistService : IPlaylistService,
                                   IHandle<TrackFileAddedEvent>,
                                   IHandle<TrackFileDeletedEvent>,
                                   IHandle<TrackFileRenamedEvent>,
                                   IHandle<ArtistRenamedEvent>,
                                   IHandle<ArtistMovedEvent>,
                                   IHandle<ArtistAddedEvent>,
                                   IHandle<ArtistsDeletedEvent>,
                                   IHandle<AlbumAddedEvent>,
                                   IHandle<AlbumDeletedEvent>,
                                   IHandle<AlbumEditedEvent>,
                                   IHandle<AlbumUpdatedEvent>,
                                   IHandle<AlbumInfoRefreshedEvent>,
                                   IHandle<ProviderDeletedEvent<IImportList>>
    {
        // A failed Spotify -> MusicBrainz lookup is tried again after this.
        private static readonly TimeSpan RetryUnmapped = TimeSpan.FromDays(7);

        // After a whole-album search ends, its download takes this long at most to show in the queue.
        private static readonly TimeSpan AlbumSearchGrace = TimeSpan.FromMinutes(3);

        // Library changes come in bursts (an import, a scan): one look after they settle.
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(15);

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
        private readonly Logger _logger;

        // One library pass or Jellyfin update at a time.
        private readonly SemaphoreSlim _work = new SemaphoreSlim(1, 1);
        private readonly Timer _timer;
        // Per list: how often Jellyfin was asked about files it didn't list, and which files they were
        // (other files start the count again).
        private readonly Dictionary<int, (int Count, string Files)> _jellyfinRetries = new Dictionary<int, (int, string)>();

        // Per list: what Jellyfin was last brought up to date with (only used with _work held).
        private readonly Dictionary<int, string> _jellyfinDone = new Dictionary<int, string>();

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
            _logger = logger;
            _timer = new Timer(_ => RunLater(), null, Timeout.Infinite, Timeout.Infinite);
        }

        // ------------------------------------------------------------ sync

        public void Synced(int listId, List<FetchedPlaylist> fetched,
                           Func<IEnumerable<string>, IEnumerable<string>, Dictionary<string, string>> mapIds,
                           SpotifyPlaylistTracksSettings settings)
        {
            var read = fetched.Where(p => p.Error == null).ToList();
            var tracks = read.SelectMany(p => p.Tracks).Where(t => !t.Local).ToList();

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

                    foreach (var f in fetched)
                    {
                        var stored = data.Playlists.FirstOrDefault(p => p.SpotifyId == f.SpotifyId);
                        if (stored == null)
                        {
                            stored = new StoredPlaylist { SpotifyId = f.SpotifyId, Name = f.SpotifyId };
                            data.Playlists.Add(stored);
                        }

                        stored.ListId = listId;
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
                        stored.SyncedAt = now;
                        stored.SyncError = null;
                        foreach (var t in f.Tracks)
                        {
                            t.AlbumMbid = Mbid(data, t.AlbumSpotifyId);
                            t.ArtistMbid = Mbid(data, t.AlbumArtistSpotifyId);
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
                    foreach (var gone in data.Playlists.Where(p => p.ListId == listId && !wanted.Contains(p.SpotifyId)).ToList())
                    {
                        data.Playlists.Remove(gone);
                        Leaving(gone.Tracks);
                        if (!string.IsNullOrEmpty(gone.Jellyfin.PlaylistId))
                        {
                            data.JellyfinDeletes.Add(gone.Jellyfin.PlaylistId);
                        }

                        _logger.Info("Playlists: \"{0}\" is no longer synced", gone.Name);
                    }

                    NewResolver().Resolve(data.Playlists.SelectMany(p => p.Tracks));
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

                    return (true, true);
                });

                removed.ExceptWith(used);
                if (settings?.DeleteRemovedSongs != false)
                {
                    if (removed.Count > 0)
                    {
                        DeleteRemoved(removed, usedTracks);
                    }

                    if (before.Count > 0 && after != null)
                    {
                        RemoveUnneeded(before, after);
                    }
                }

                foreach (var p in fetched)
                {
                    _logger.ProgressInfo(p.Error == null
                        ? $"Playlists: synced \"{p.Name}\" ({p.Tracks.Count} tracks)"
                        : $"Playlists: \"{p.SpotifyId}\" could not be read: {p.Error}");
                }

                UpdateJellyfin(listId, settings, new JellyfinPass(), false);
            }
            finally
            {
                _work.Release();
            }
        }

        // Deletes the files of songs no playlist has any more, when the plugin brought them in: the album
        // is unmonitored and was added by Add (or its artist was), and no playlist wants a track the file
        // holds. Files that were in the library before, or of albums wanted whole, stay.
        private void DeleteRemoved(HashSet<int> fileIds, HashSet<int> usedTracks)
        {
            var (addedAlbums, addedArtists) = _store.Read(d => (
                d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase)));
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
                    if (artist == null || !(addedAlbums.Contains(album.ForeignAlbumId) || addedArtists.Contains(artist.ForeignArtistId)))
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
            var (addedAlbums, addedArtists) = _store.Read(d => (
                d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase)));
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

            var goneAlbums = new List<string>();
            var goneArtists = new List<string>();
            foreach (var album in albums.Values)
            {
                if (!addedAlbums.Contains(album.ForeignAlbumId) || usedAlbumIds.Contains(album.Id) || usedMbids.Contains(album.ForeignAlbumId)
                    || album.Monitored || _mediaFileService.GetFilesByAlbum(album.Id).Count > 0)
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
                    || artist.Monitored)
                {
                    continue;
                }

                var own = _albumService.GetAlbumsByArtist(artist.Id);
                if (own.Any(a => a.Monitored || usedAlbumIds.Contains(a.Id) || usedMbids.Contains(a.ForeignAlbumId))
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
        }

        private PlaylistResolver NewResolver() =>
            new PlaylistResolver(_artistService, _albumService, _releaseService, _trackService, _mediaFileService);

        public List<int> SyncLists(int? listId)
        {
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

        // A release switched with its files moved along (the release rules) publishes only this.
        public void Handle(AlbumUpdatedEvent message) => Later();
        public void Handle(AlbumInfoRefreshedEvent message) => Later();

        // An import list deleted: its playlists go at the next look (Refresh → DropOrphans).
        public void Handle(ProviderDeletedEvent<IImportList> message) => Later();

        // Runs on Lidarr's event threads (imports, renames): only moves the timer, never waits for the
        // store's lock (a sync may hold it for a while). Refresh finds out whether there is anything to do.
        private void Later(TimeSpan? delay = null)
        {
            _timer.Change(delay ?? Settle, Timeout.InfiniteTimeSpan);
        }

        private void RunLater()
        {
            try
            {
                Refresh(true);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Playlists: updating after library changes failed");
            }
        }

        public void Refresh() => Refresh(false);

        // onlyChanges: Jellyfin is only asked about lists whose songs on disk changed.
        private void Refresh(bool onlyChanges)
        {
            _work.Wait();
            try
            {
                if (_store.Read(d => d.Playlists.Count == 0 && d.JellyfinDeletes.Count == 0))
                {
                    return;
                }

                var lists = Lists();
                DropOrphans(lists.Select(l => l.Id).ToHashSet());
                _store.Update(data => (true, NewResolver().Resolve(data.Playlists.SelectMany(p => p.Tracks))));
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
            }
            finally
            {
                _work.Release();
            }
        }

        // Playlists whose import list was deleted: dropped, their Jellyfin playlists deleted at the next
        // Jellyfin update. Their files stay: deleting a whole list isn't saying the music should go.
        private void DropOrphans(HashSet<int> listIds)
        {
            _store.Update(data =>
            {
                var orphans = data.Playlists.Where(p => !listIds.Contains(p.ListId)).ToList();
                if (orphans.Count == 0)
                {
                    return (0, false);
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

            var mappings = (settings.JellyfinPathMappings ?? Enumerable.Empty<KeyValuePair<string, string>>())
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .OrderByDescending(kv => kv.Key.Length)
                .ToList();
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

            // The user and the audio files, asked once per pass: a Jellyfin that is down is waited for
            // once, not for every playlist.
            var userKey = settings.JellyfinUser ?? string.Empty;
            if (!pass.Users.TryGetValue(userKey, out var user))
            {
                try
                {
                    var id = client.UserIdAsync(settings.JellyfinUser).GetAwaiter().GetResult();
                    user = (id, client.AudioByPathAsync(id).GetAwaiter().GetResult(), null);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: Jellyfin playlists could not be updated");
                    user = (null, null, ex.Message);
                }

                pass.Users[userKey] = user;
            }

            var (userId, byPath, down) = user;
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
                    foreach (var path in job.Paths)
                    {
                        var jellyfinPath = JellyfinClient.NormalizePath(MapPath(path, mappings));
                        if (byPath.TryGetValue(jellyfinPath, out var itemId))
                        {
                            ids.Add(itemId);
                        }
                        else
                        {
                            job.NotFound++;
                            unseen.Add(jellyfinPath);
                        }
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
            Later(JellyfinRetry);
        }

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
            public readonly Dictionary<string, (string Id, Dictionary<string, string> ByPath, string Error)> Users =
                new Dictionary<string, (string, Dictionary<string, string>, string)>();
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
            var (addedAlbums, addedArtists) = _store.Read(d => (d.AddedAlbums.ToHashSet(StringComparer.OrdinalIgnoreCase),
                                                                d.AddedArtists.ToHashSet(StringComparer.OrdinalIgnoreCase)));
            if (addedAlbums.Count == 0 && addedArtists.Count == 0)
            {
                return new HashSet<int>();
            }

            return albums.Where(a => !a.Monitored &&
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
                foreach (var p in d.Playlists)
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
                CanSearch = PlaylistSearchService.CanSearch(t),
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
        public Dictionary<string, int> Counts { get; set; }
        public PlaylistJellyfinInfo Jellyfin { get; set; }
    }

    public class PlaylistDetail : PlaylistSummary
    {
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
        public bool Adding { get; set; }

        // Search can download it (Missing); Search: the last search's state.
        public bool CanSearch { get; set; }
        public SongSearch Search { get; set; }

        // Songs(): the playlists that have the song (its position is in the first).
        public List<PlaylistLink> Playlists { get; set; }
    }
}
