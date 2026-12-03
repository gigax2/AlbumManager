using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // The few Jellyfin API calls the playlist sync needs (Jellyfin 10.9 or newer), with an API key.
    internal sealed class JellyfinClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        // Ids per request: they go into the query string.
        private const int IdsPerCall = 100;

        private readonly string _baseUrl;
        private readonly string _apiKey;

        public JellyfinClient(string url, string apiKey)
        {
            _baseUrl = url.TrimEnd('/');
            _apiKey = apiKey;
        }

        // The user named in the settings, else the first administrator.
        public async Task<string> UserIdAsync(string name)
        {
            var users = (await SendAsync(HttpMethod.Get, "/Users")).AsArray();
            var user = !string.IsNullOrWhiteSpace(name)
                ? users.FirstOrDefault(u => string.Equals((string)u?["Name"], name.Trim(), StringComparison.OrdinalIgnoreCase))
                : users.FirstOrDefault(u => (bool?)u?["Policy"]?["IsAdministrator"] == true);
            if (user == null)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(name)
                    ? "Jellyfin has no administrator user"
                    : $"Jellyfin has no user \"{name.Trim()}\"");
            }

            return (string)user["Id"];
        }

        // Every audio item's path -> its id.
        public async Task<Dictionary<string, string>> AudioByPathAsync(string userId)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            const int pageSize = 5000;
            for (var start = 0; ; start += pageSize)
            {
                var page = await SendAsync(HttpMethod.Get,
                    $"/Items?userId={userId}&Recursive=true&IncludeItemTypes=Audio&Fields=Path&EnableImages=false&EnableUserData=false&StartIndex={start}&Limit={pageSize}");
                var items = page?["Items"]?.AsArray() ?? new JsonArray();
                foreach (var item in items)
                {
                    var path = (string)item?["Path"];
                    if (!string.IsNullOrEmpty(path))
                    {
                        result[NormalizePath(path)] = (string)item["Id"];
                    }
                }

                if (items.Count < pageSize)
                {
                    return result;
                }
            }
        }

        // The playlist's entries in order (item id, entry id), or null when the playlist is gone.
        public async Task<List<(string ItemId, string EntryId)>> PlaylistItemsAsync(string playlistId, string userId)
        {
            var node = await SendAsync(HttpMethod.Get, $"/Playlists/{playlistId}/Items?userId={userId}&EnableImages=false&EnableUserData=false", allowNotFound: true);
            if (node == null)
            {
                return null;
            }

            return (node["Items"]?.AsArray() ?? new JsonArray())
                .Select(i => ((string)i?["Id"], (string)i?["PlaylistItemId"]))
                .ToList();
        }

        public async Task<string> CreatePlaylistAsync(string name, string userId, List<string> itemIds)
        {
            var body = new JsonObject
            {
                ["Name"] = name,
                ["UserId"] = userId,
                ["MediaType"] = "Audio",
                ["Ids"] = new JsonArray(itemIds.Take(IdsPerCall).Select(i => (JsonNode)i).ToArray())
            };
            var created = await SendAsync(HttpMethod.Post, "/Playlists", body);
            var id = (string)created?["Id"];
            if (string.IsNullOrEmpty(id))
            {
                throw new InvalidOperationException("Jellyfin didn't return the new playlist's id");
            }

            await AddAsync(id, userId, itemIds.Skip(IdsPerCall).ToList());
            return id;
        }

        // POST /Playlists/{id} refuses an API key (it wants the owner's session): the item is updated
        // as a whole instead, which an administrator's key may.
        public async Task RenameAsync(string playlistId, string userId, string name)
        {
            var item = await SendAsync(HttpMethod.Get, $"/Items/{playlistId}?userId={userId}");
            if (item is JsonObject obj && (string)obj["Name"] != name)
            {
                obj["Name"] = name;
                await SendAsync(HttpMethod.Post, $"/Items/{playlistId}", obj);
            }
        }

        // Sets the playlist's items: Jellyfin has no "replace", so all entries go and the new list is added.
        public async Task ReplaceItemsAsync(string playlistId, string userId, List<string> entryIds, List<string> itemIds)
        {
            foreach (var chunk in entryIds.Chunk(IdsPerCall))
            {
                await SendAsync(HttpMethod.Delete, $"/Playlists/{playlistId}/Items?entryIds={string.Join(",", chunk)}");
            }

            await AddAsync(playlistId, userId, itemIds);
        }

        public async Task DeleteItemAsync(string itemId)
        {
            await SendAsync(HttpMethod.Delete, $"/Items/{itemId}", allowNotFound: true);
        }

        // Asks Jellyfin to look at new files now instead of at its next scan.
        public async Task MediaUpdatedAsync(IEnumerable<string> paths)
        {
            var updates = new JsonArray(paths.Select(p => (JsonNode)new JsonObject { ["Path"] = p, ["UpdateType"] = "Created" }).ToArray());
            if (updates.Count > 0)
            {
                await SendAsync(HttpMethod.Post, "/Library/Media/Updated", new JsonObject { ["Updates"] = updates });
            }
        }

        // Lidarr may keep "//" in a path ("/music/Artist//01. Song.mp3"); Jellyfin doesn't.
        public static string NormalizePath(string path)
        {
            while (path.Contains("//", StringComparison.Ordinal))
            {
                path = path.Replace("//", "/", StringComparison.Ordinal);
            }

            return path;
        }

        private async Task AddAsync(string playlistId, string userId, List<string> itemIds)
        {
            foreach (var chunk in itemIds.Chunk(IdsPerCall))
            {
                await SendAsync(HttpMethod.Post, $"/Playlists/{playlistId}/Items?userId={userId}&ids={string.Join(",", chunk)}");
            }
        }

        private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode body = null, bool allowNotFound = false)
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("MediaBrowser", $"Token=\"{_apiKey}\"");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (body != null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await Http.SendAsync(request);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var text = await response.Content.ReadAsStringAsync();
                throw new InvalidOperationException($"Jellyfin {method} {path.Split('?')[0]}: HTTP {(int)response.StatusCode}" +
                    (string.IsNullOrWhiteSpace(text) ? string.Empty : " " + text.Trim().Substring(0, Math.Min(200, text.Trim().Length))));
            }

            var content = await response.Content.ReadAsStringAsync();
            return string.IsNullOrWhiteSpace(content) ? null : JsonNode.Parse(content);
        }
    }
}
