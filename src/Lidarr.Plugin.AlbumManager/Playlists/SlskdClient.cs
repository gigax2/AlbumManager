using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // The few calls of slskd's HTTP API (v0) a single-song download needs: search, queue a download,
    // read the transfers. Address and API key come from Lidarr's slskd download client (Tubifarry).
    internal sealed class SlskdClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly string _baseUrl;
        private readonly string _apiKey;

        public SlskdClient(string baseUrl, string apiKey)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _apiKey = apiKey;
        }

        public string Host => new Uri(_baseUrl).Host;

        // slskd's folder for finished downloads (as slskd sees it; Lidarr's remote path mappings map it).
        public string DownloadsDirectory()
        {
            using var doc = JsonDocument.Parse(Send(HttpMethod.Get, "/api/v0/options"));
            return doc.RootElement.GetProperty("directories").GetProperty("downloads").GetString();
        }

        // Runs a search to its end (or the time limit) and returns the responses.
        public List<SlskdResponse> Search(string text, int timeoutSeconds, CancellationToken token = default)
        {
            var id = Guid.NewGuid().ToString();
            Send(HttpMethod.Post, "/api/v0/searches", new
            {
                id,
                searchText = text,
                searchTimeout = timeoutSeconds * 1000,
                responseLimit = 100,
                fileLimit = 10000,
                filterResponses = true
            });
            try
            {
                var until = DateTime.UtcNow.AddSeconds(timeoutSeconds + 15);
                while (DateTime.UtcNow < until)
                {
                    Thread.Sleep(1000);
                    token.ThrowIfCancellationRequested();
                    using var state = JsonDocument.Parse(Send(HttpMethod.Get, "/api/v0/searches/" + id));
                    if ((state.RootElement.GetProperty("state").GetString() ?? string.Empty).Contains("Completed"))
                    {
                        break;
                    }
                }

                return JsonSerializer.Deserialize<List<SlskdResponse>>(Send(HttpMethod.Get, $"/api/v0/searches/{id}/responses"), Json)
                       ?? new List<SlskdResponse>();
            }
            finally
            {
                try
                {
                    Send(HttpMethod.Delete, "/api/v0/searches/" + id);
                }
                catch (Exception)
                {
                    // Only tidying up slskd's search list.
                }
            }
        }

        public void Enqueue(string username, string filename, long size)
        {
            Send(HttpMethod.Post, "/api/v0/transfers/downloads/" + Uri.EscapeDataString(username), new[] { new { filename, size } });
        }

        // The user's download of this file (null: slskd doesn't list it).
        public SlskdTransfer Transfer(string username, string filename)
        {
            string body;
            try
            {
                body = Send(HttpMethod.Get, "/api/v0/transfers/downloads/" + Uri.EscapeDataString(username));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }

            var user = JsonSerializer.Deserialize<SlskdUserTransfers>(body, Json);
            return user?.Directories?.SelectMany(d => d.Files ?? new List<SlskdTransfer>()).LastOrDefault(f => f.Filename == filename);
        }

        // Cancels the user's download of this file and takes it off slskd's list.
        public void Cancel(string username, string filename)
        {
            var id = Transfer(username, filename)?.Id;
            if (id != null)
            {
                Send(HttpMethod.Delete, $"/api/v0/transfers/downloads/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(id)}?remove=true");
            }
        }

        private string Send(HttpMethod method, string path, object body = null)
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            request.Headers.Add("X-API-Key", _apiKey);
            if (body != null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
            }

            using var response = Http.Send(request);
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"slskd: {method} {path}: {(int)response.StatusCode} {text}", null, response.StatusCode);
            }

            return text;
        }
    }

    internal sealed class SlskdResponse
    {
        public string Username { get; set; }
        public bool HasFreeUploadSlot { get; set; }
        public long UploadSpeed { get; set; }
        public int QueueLength { get; set; }
        public List<SlskdFile> Files { get; set; }
    }

    internal sealed class SlskdFile
    {
        public string Filename { get; set; }
        public long Size { get; set; }
        public int? BitRate { get; set; }
        public int? BitDepth { get; set; }
        public int? SampleRate { get; set; }

        // Seconds.
        public int? Length { get; set; }
        public bool IsLocked { get; set; }
    }

    internal sealed class SlskdUserTransfers
    {
        public List<SlskdDirectory> Directories { get; set; }
    }

    internal sealed class SlskdDirectory
    {
        public List<SlskdTransfer> Files { get; set; }
    }

    internal sealed class SlskdTransfer
    {
        public string Id { get; set; }
        public string Filename { get; set; }

        // "Requested", "Queued, Remotely", "InProgress", "Completed, Succeeded", "Completed, Errored"…
        public string State { get; set; }
        public double PercentComplete { get; set; }

        [JsonIgnore]
        public bool Done => State != null && State.StartsWith("Completed", StringComparison.Ordinal);

        [JsonIgnore]
        public bool Succeeded => State != null && State.Contains("Succeeded");
    }
}
