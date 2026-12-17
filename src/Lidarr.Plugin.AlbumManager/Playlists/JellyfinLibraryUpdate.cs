using NLog;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Emby;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Lidarr's own "Update Library" (Settings → Connect → Emby / Jellyfin) calls Jellyfin under
    // /mediabrowser/..., which Jellyfin 12 no longer serves (HTTP 404), so Jellyfin never hears of
    // Lidarr's changes. While that option is on, this does the same with Jellyfin's current API:
    // changed files (imported, upgraded, renamed, retagged, deleted) are collected and, once they
    // settle, sent to /Library/Media/Updated as Jellyfin sees them. Paths are translated with the
    // Jellyfin Path Mappings of the Spotify Playlists lists, else by the library folder whose name
    // appears in the path; with no match Jellyfin scans every library (at most every 10 minutes).
    public class JellyfinLibraryUpdate : IHandle<TrackFileAddedEvent>,
                                         IHandle<TrackFileDeletedEvent>,
                                         IHandle<TrackFileRenamedEvent>,
                                         IHandle<TrackFileRetaggedEvent>,
                                         IHandle<ArtistMovedEvent>,
                                         IHandle<ArtistsDeletedEvent>
    {
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan FullScanEvery = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan LibrariesFor = TimeSpan.FromMinutes(10);
        private const int PerCall = 200;

        private readonly INotificationRepository _notifications;
        private readonly IImportListRepository _importLists;
        private readonly Logger _logger;

        private readonly object _lock = new object();

        // Path -> UpdateType; a later change of the same path wins.
        private readonly Dictionary<string, string> _pending = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Timer _timer;
        private bool _sending;

        private List<string> _libraries;
        private DateTime _librariesAt;
        private DateTime _lastFullScan;
        private string _lastError;

        public JellyfinLibraryUpdate(INotificationRepository notifications, IImportListRepository importLists, Logger logger)
        {
            _notifications = notifications;
            _importLists = importLists;
            _logger = logger;
            _timer = new Timer(_ => Flush());
        }

        public void Handle(TrackFileAddedEvent message) => Add(message.TrackFile?.Path, "Created");

        public void Handle(TrackFileDeletedEvent message) => Add(message.TrackFile?.Path, "Deleted");

        public void Handle(TrackFileRenamedEvent message)
        {
            Add(message.OriginalPath, "Deleted");
            Add(message.TrackFile?.Path, "Created");
        }

        public void Handle(TrackFileRetaggedEvent message) => Add(message.TrackFile?.Path, "Modified");

        public void Handle(ArtistMovedEvent message)
        {
            Add(message.SourcePath, "Deleted");
            Add(message.DestinationPath, "Created");
        }

        public void Handle(ArtistsDeletedEvent message)
        {
            if (message.DeleteFiles)
            {
                (message.Artists ?? new List<NzbDrone.Core.Music.Artist>()).ForEach(a => Add(a.Path, "Deleted"));
            }
        }

        private void Add(string path, string type)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            lock (_lock)
            {
                _pending[path] = type;
                _timer.Change(Settle, Timeout.InfiniteTimeSpan);
            }
        }

        private void Flush()
        {
            Dictionary<string, string> changes;
            lock (_lock)
            {
                if (_sending || _pending.Count == 0)
                {
                    return;
                }

                _sending = true;
                changes = new Dictionary<string, string>(_pending, StringComparer.Ordinal);
                _pending.Clear();
            }

            try
            {
                Send(changes);
            }
            catch (Exception ex)
            {
                // Logged once per kind of error, not for every batch.
                var text = ex.Message;
                if (text != _lastError)
                {
                    _lastError = text;
                    _logger.Warn(ex, "Jellyfin library update failed: {0}", text);
                }
            }
            finally
            {
                lock (_lock)
                {
                    _sending = false;
                    if (_pending.Count > 0)
                    {
                        _timer.Change(Settle, Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }

        private void Send(Dictionary<string, string> changes)
        {
            var connection = _notifications.All()
                .Where(d => d.Implementation == nameof(MediaBrowser) && d.Settings is MediaBrowserSettings)
                .OrderBy(d => d.Id)
                .Select(d => (MediaBrowserSettings)d.Settings)
                .FirstOrDefault(s => s.UpdateLibrary && !string.IsNullOrWhiteSpace(s.Host) && !string.IsNullOrWhiteSpace(s.ApiKey));
            if (connection == null)
            {
                return;
            }

            var client = new JellyfinClient((connection.UseSsl ? "https://" : "http://") + connection.Address, connection.ApiKey);
            var libraries = Libraries(client);
            var mappings = Mappings();

            var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
            var unmatched = new List<string>();
            foreach (var change in changes)
            {
                var path = ToJellyfin(JellyfinClient.NormalizePath(change.Key), mappings, libraries);
                if (path == null)
                {
                    unmatched.Add(change.Key);
                }
                else
                {
                    mapped[path] = change.Value;
                }
            }

            foreach (var chunk in mapped.Chunk(PerCall))
            {
                client.MediaUpdatedAsync(chunk.Select(kv => (kv.Key, kv.Value))).GetAwaiter().GetResult();
            }

            if (mapped.Count > 0)
            {
                _lastError = null;
                _logger.Debug("Jellyfin library update: {0} changed file(s) sent", mapped.Count);
            }

            if (unmatched.Count > 0 && DateTime.UtcNow - _lastFullScan > FullScanEvery)
            {
                _lastFullScan = DateTime.UtcNow;
                _logger.Info("Jellyfin library update: {0} path(s) are in no Jellyfin library (e.g. {1}); asked Jellyfin to scan all libraries. " +
                             "Set the Jellyfin Path Mappings of a Spotify Playlists list to update just the changed files.",
                             unmatched.Count, unmatched[0]);
                client.RefreshLibraryAsync().GetAwaiter().GetResult();
            }
        }

        private List<string> Libraries(JellyfinClient client)
        {
            if (_libraries == null || DateTime.UtcNow - _librariesAt > LibrariesFor)
            {
                _libraries = client.LibraryFoldersAsync().GetAwaiter().GetResult();
                _librariesAt = DateTime.UtcNow;
            }

            return _libraries;
        }

        // Every Spotify Playlists list's Jellyfin Path Mappings, longest Lidarr path first.
        private List<KeyValuePair<string, string>> Mappings() =>
            _importLists.All()
                .Where(d => d.Implementation == nameof(SpotifyPlaylistTracks))
                .Select(d => d.Settings as SpotifyPlaylistTracksSettings)
                .Where(s => s != null)
                .SelectMany(s => s.JellyfinPathMappings ?? Enumerable.Empty<KeyValuePair<string, string>>())
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .OrderByDescending(kv => kv.Key.Length)
                .ToList();

        // The path as Jellyfin sees it, or null when it is in none of Jellyfin's libraries.
        internal static string ToJellyfin(string path, List<KeyValuePair<string, string>> mappings, List<string> libraries)
        {
            if (InLibrary(path, libraries))
            {
                return path;
            }

            foreach (var kv in mappings)
            {
                var from = kv.Key.TrimEnd('/', '\\');
                if (Under(path, from))
                {
                    var mapped = kv.Value.TrimEnd('/', '\\') + path.Substring(from.Length);
                    if (InLibrary(mapped, libraries))
                    {
                        return mapped;
                    }
                }
            }

            // A library folder whose last part is also a folder in the path: "/data/music/main" for
            // "/media/Music/main/Artist/x.flac" gives "/data/music/main/Artist/x.flac".
            foreach (var library in libraries.OrderByDescending(l => l.Length))
            {
                var name = library.Substring(library.LastIndexOfAny(new[] { '/', '\\' }) + 1);
                if (name.Length == 0)
                {
                    continue;
                }

                foreach (var sep in new[] { '/', '\\' })
                {
                    var marker = sep + name + sep;
                    var at = path.IndexOf(marker, StringComparison.Ordinal);
                    if (at >= 0)
                    {
                        return library + path.Substring(at + marker.Length - 1);
                    }

                    if (path.EndsWith(sep + name, StringComparison.Ordinal))
                    {
                        return library;
                    }
                }
            }

            return null;
        }

        private static bool InLibrary(string path, List<string> libraries) => libraries.Any(l => path == l || Under(path, l));

        private static bool Under(string path, string folder) =>
            path.StartsWith(folder + "/", StringComparison.Ordinal) || path.StartsWith(folder + "\\", StringComparison.Ordinal);
    }
}
