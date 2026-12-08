using System.Net;
using System.Text.Json;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Spotify;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.ThingiProvider.Events;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    public interface ISpotifySignInShare
    {
        void Share();
    }

    // One sign-in for all Spotify import lists of an account: the newest one is copied to the others,
    // after Authenticate + Save and after Lidarr has renewed one. Each list asks Spotify for its own
    // permission only, so the plugin widens every Authenticate to AllScopes (AlbumManagerStartupFilter),
    // and only a sign-in that has them is copied.
    public class SpotifySignInShare : ISpotifySignInShare,
                                      IHandle<ProviderAddedEvent<IImportList>>,
                                      IHandle<ProviderUpdatedEvent<IImportList>>,
                                      IHandleAsync<ApplicationStartedEvent>
    {
        public const string AllScopes = "playlist-read-private user-library-read user-follow-read";

        private const string Api = "https://api.spotify.com/v1/";

        private static readonly string[] Implementations =
        {
            nameof(SpotifyFollowedArtists), nameof(SpotifySavedAlbums), nameof(SpotifyPlaylist), nameof(SpotifyPlaylistTracks)
        };

        private readonly IImportListRepository _importLists;
        private readonly IPlaylistStore _store;
        private readonly IHttpClient _http;
        private readonly Logger _logger;

        private readonly object _lock = new object();

        // By access token: its account, and whether it has the permissions of all lists. Only Spotify's
        // answers are kept, so each token is asked about once.
        private readonly Dictionary<string, string> _accounts = new Dictionary<string, string>();
        private readonly Dictionary<string, bool> _complete = new Dictionary<string, bool>();

        public SpotifySignInShare(IImportListRepository importLists, IPlaylistStore store, IHttpClient http, Logger logger)
        {
            _importLists = importLists;
            _store = store;
            _http = http;
            _logger = logger;
        }

        public void Handle(ProviderAddedEvent<IImportList> message) => Share();

        public void Handle(ProviderUpdatedEvent<IImportList> message) => Share();

        public void HandleAsync(ApplicationStartedEvent message) => Share();

        public void Share()
        {
            lock (_lock)
            {
                try
                {
                    ShareLocked();
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: sharing the Spotify sign-in failed");
                }
            }
        }

        private void ShareLocked()
        {
            var lists = _importLists.All()
                .Where(d => Implementations.Contains(d.Implementation) && d.Settings != null)
                .Select(d => new SignIn(d))
                .Where(s => !string.IsNullOrEmpty(s.AccessToken) && !string.IsNullOrEmpty(s.RefreshToken))
                .ToList();
            if (lists.Count < 2)
            {
                return;
            }

            // Whose each list is, noted while its sign-in works: a list of another account is left alone.
            var now = DateTime.UtcNow;
            var known = _store.Read(d => new Dictionary<int, string>(d.SpotifyAccounts));
            foreach (var list in lists.Where(l => l.Expires > now))
            {
                if (Account(list.AccessToken) is string account)
                {
                    Remember(known, list.Definition.Id, account);
                }
            }

            foreach (var source in lists.Where(l => l.Expires > now).OrderByDescending(l => l.Expires).ToList())
            {
                var targets = lists.Where(t => t.Expires < source.Expires && t.AccessToken != source.AccessToken).ToList();
                if (targets.Count == 0 || Account(source.AccessToken) is not string account || !Complete(source.AccessToken))
                {
                    continue;
                }

                // A list whose account was never seen (signed out all along) counts as the same one.
                foreach (var target in targets.Where(t => known.GetValueOrDefault(t.Definition.Id, account) == account))
                {
                    target.Take(source);
                    _importLists.UpdateSettings(target.Definition);
                    Remember(known, target.Definition.Id, account);
                    _logger.Info("Playlists: \"{0}\" now uses the Spotify sign-in of \"{1}\"", target.Definition.Name, source.Definition.Name);
                }
            }
        }

        private void Remember(Dictionary<int, string> known, int listId, string account)
        {
            if (known.GetValueOrDefault(listId) == account)
            {
                return;
            }

            known[listId] = account;
            _store.Update(d =>
            {
                d.SpotifyAccounts[listId] = account;
                return (true, true);
            });
        }

        // The Spotify user the token signs in; null when Spotify doesn't say.
        private string Account(string token)
        {
            if (_accounts.TryGetValue(token, out var known))
            {
                return known;
            }

            var response = Get(token, "me");
            if (response?.StatusCode != HttpStatusCode.OK)
            {
                return null;
            }

            using var json = JsonDocument.Parse(response.Content);
            var id = json.RootElement.TryGetProperty("id", out var value) ? value.GetString() : null;
            if (!string.IsNullOrEmpty(id))
            {
                _accounts[token] = id;
            }

            return id;
        }

        // May read the followed artists and the saved albums: no list's own Authenticate gives both, so
        // such a sign-in came from a widened one and reads the playlists too.
        private bool Complete(string token)
        {
            if (_complete.TryGetValue(token, out var known))
            {
                return known;
            }

            foreach (var path in new[] { "me/following?type=artist&limit=1", "me/albums?limit=1" })
            {
                var status = Get(token, path)?.StatusCode;
                if (status == HttpStatusCode.Forbidden)
                {
                    return _complete[token] = false;
                }

                if (status != HttpStatusCode.OK)
                {
                    return false;
                }
            }

            return _complete[token] = true;
        }

        private HttpResponse Get(string token, string path)
        {
            try
            {
                var request = new HttpRequest(Api + path)
                {
                    SuppressHttpError = true,
                    LogHttpError = false,
                    RequestTimeout = TimeSpan.FromSeconds(10)
                };
                request.Headers["Authorization"] = "Bearer " + token;
                return _http.Execute(request);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Playlists: asking Spotify about a sign-in failed");
                return null;
            }
        }

        // The sign-in of one list. Lidarr's Spotify settings share no type that is usable here.
        private sealed class SignIn
        {
            public SignIn(ImportListDefinition definition) => Definition = definition;

            public ImportListDefinition Definition { get; }
            public string AccessToken => Read<string>(nameof(AccessToken));
            public string RefreshToken => Read<string>(nameof(RefreshToken));
            public DateTime Expires => Read<DateTime>(nameof(Expires));

            public void Take(SignIn other)
            {
                Write(nameof(AccessToken), other.AccessToken);
                Write(nameof(RefreshToken), other.RefreshToken);
                Write(nameof(Expires), other.Expires);
            }

            private T Read<T>(string name) => Definition.Settings.GetType().GetProperty(name)?.GetValue(Definition.Settings) is T value ? value : default;

            private void Write(string name, object value) => Definition.Settings.GetType().GetProperty(name)?.SetValue(Definition.Settings, value);
        }
    }
}
