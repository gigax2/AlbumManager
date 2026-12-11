using System.Text.Json;
using NLog;
using NzbDrone.Common.EnvironmentInfo;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    public interface IPlaylistStore
    {
        // Runs `change` on the data under the store's lock and saves it afterwards when it returns true.
        T Update<T>(Func<PlaylistData, (T Result, bool Changed)> change);

        // A copy-free read under the lock: `read` must not keep references to the data.
        T Read<T>(Func<PlaylistData, T> read);
    }

    // The playlists as one JSON file: <Lidarr app data>/albummanager/playlists.json. Lidarr's own backup
    // doesn't include it. Written to a temp file first, so a crash never leaves half a file.
    public class PlaylistStore : IPlaylistStore
    {
        // Not indented: it's megabytes with many playlists, and saved at every change.
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly string _path;
        private readonly Logger _logger;
        private readonly object _lock = new object();
        private PlaylistData _data;

        public PlaylistStore(IAppFolderInfo appFolderInfo, Logger logger)
        {
            _path = Path.Combine(appFolderInfo.AppDataFolder, "albummanager", "playlists.json");
            _logger = logger;
        }

        public T Update<T>(Func<PlaylistData, (T Result, bool Changed)> change)
        {
            lock (_lock)
            {
                var (result, changed) = change(Load());
                if (changed)
                {
                    Save();
                }

                return result;
            }
        }

        public T Read<T>(Func<PlaylistData, T> read)
        {
            lock (_lock)
            {
                return read(Load());
            }
        }

        private PlaylistData Load()
        {
            if (_data != null)
            {
                return _data;
            }

            try
            {
                if (File.Exists(_path))
                {
                    _data = JsonSerializer.Deserialize<PlaylistData>(File.ReadAllText(_path), Json);
                }
            }
            catch (Exception ex) when (ex is not IOException && ex is not UnauthorizedAccessException)
            {
                // Keep the broken file for a look, start empty: the next sync fills it again. A file that
                // only can't be read right now (locked, share away) throws instead, and nothing is cached:
                // starting empty would save the empty store over it.
                _logger.Error(ex, "Playlists: {0} could not be read; kept as .broken, starting empty", _path);
                try
                {
                    File.Copy(_path, _path + ".broken", true);
                }
                catch (IOException)
                {
                }
            }

            _data ??= new PlaylistData();
            _data.Playlists ??= new List<StoredPlaylist>();
            _data.Playlists.RemoveAll(p => p == null);
            _data.SpotifyMap ??= new Dictionary<string, SpotifyMapping>();
            _data.JellyfinDeletes ??= new List<string>();
            _data.AddedAlbums ??= new List<string>();
            _data.AddedArtists ??= new List<string>();
            _data.SpotifyLists ??= new Dictionary<int, SpotifyLibraryList>();
            _data.ThisIs ??= new Dictionary<string, ThisIsPlaylist>();
            _data.SpotifyAccounts ??= new Dictionary<int, string>();
            _data.Adding ??= new Dictionary<string, DateTime>();
            _data.DeleteChoices ??= new Dictionary<string, PlaylistDeleteChoice>();
            _data.Searches ??= new Dictionary<string, SongSearch>();
            _data.Links ??= new Dictionary<string, ManualLink>();
            _data.FoundAlbums ??= new Dictionary<string, string>();
            _data.NoAlbum ??= new Dictionary<string, DateTime>();
            _data.AutoAdded ??= new Dictionary<string, DateTime>();
            _data.AutoSearched ??= new Dictionary<string, DateTime>();
            _data.SearchAfterAdd ??= new Dictionary<string, DateTime>();
            foreach (var l in _data.SpotifyLists.Values.Where(l => l != null))
            {
                l.Albums ??= new List<SpotifyLibraryItem>();
                l.Artists ??= new List<SpotifyLibraryItem>();
            }

            if (_data.LookupVersion < PlaylistData.CurrentLookupVersion)
            {
                _data.NoAlbum?.Clear();
                _data.Playlists.ForEach(p => p.Tracks?.ForEach(t => t.NoAlbum = false));
                _data.LookupVersion = PlaylistData.CurrentLookupVersion;
            }

            foreach (var p in _data.Playlists)
            {
                p.Tracks ??= new List<PlaylistEntry>();
                p.Tracks.RemoveAll(t => t == null);
                p.Tags ??= new List<string>();
                p.Jellyfin ??= new JellyfinState();
                p.Jellyfin.ItemIds ??= new List<string>();
                foreach (var t in p.Tracks)
                {
                    t.Artists ??= new List<string>();
                    t.Link = t.SpotifyId != null ? _data.Links.GetValueOrDefault(t.SpotifyId) : null;
                }
            }

            return _data;
        }

        private void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path));
            var temp = _path + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_data, Json));
            File.Move(temp, _path, true);
        }
    }
}
