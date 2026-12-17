using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lidarr.Plugin.AlbumManager.Rules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NzbDrone.Core.Configuration;

namespace Lidarr.Plugin.AlbumManager
{
    // Lidarr registers every type in a plugin assembly with its DI container, so ASP.NET Core
    // picks this filter up and lets us put middleware in front of Lidarr's own pipeline.
    // It runs before UsePathBase, so request paths still include any configured UrlBase.
    public sealed class AlbumManagerStartupFilter : IStartupFilter
    {
        private const string AssetPrefix = "/albummanager/";

        // Loader reads urlBase from the page so it works behind a reverse proxy sub-path. data-repo: the
        // plugin's GitHub repository, for the release rules' "More Info" links (Lidarr points those at
        // its own wiki, built from the implementation name).
        // Lidarr doesn't wait for the script, so its own page would show first: the page area stays
        // hidden (html.av-loading) until the script has done its first pass, 5 seconds at most.
        private const string Loader =
            "<style>html.av-loading [class*=\"Page-main-\"]{visibility:hidden}</style>" +
            "<script>(function(){var d=document.documentElement,show=function(){d.classList.remove('av-loading')};" +
            "d.classList.add('av-loading');setTimeout(show,5000);" +
            "var s=document.createElement('script');s.onerror=show;" +
            "s.src=((window.Lidarr&&window.Lidarr.urlBase)||'')+'/albummanager/albummanager.js?v=" + "{VERSION}" + "';" +
            "s.setAttribute('data-repo',{REPO});" +
            "document.head.appendChild(s);})();</script>";

        // Content hash of the script, so every build gets a new URL and browsers (notably
        // mobile Chrome, which restores tabs from cache) can't keep running an old copy.
        private static readonly string Version = ComputeVersion();

        private static string ComputeVersion()
        {
            var assembly = typeof(AlbumManagerStartupFilter).Assembly;
            try
            {
                using var stream = assembly.GetManifestResourceStream("AlbumManager.albummanager.js");
                if (stream != null)
                {
                    return Convert.ToHexString(SHA256.HashData(stream)).Substring(0, 12).ToLowerInvariant();
                }
            }
            catch (IOException)
            {
            }

            return assembly.GetName().Version?.ToString() ?? "0";
        }

        private const string ApiPrefix = "/albummanager/api/";

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private static IServiceProvider _services;
        private static bool _albumListFailed;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            _services = app.ApplicationServices;
            app.Use(HandleAsync);
            next(app);
        };

        private static async Task HandleAsync(HttpContext context, Func<Task> next)
        {
            var path = context.Request.Path.Value ?? string.Empty;

            var apiIndex = path.IndexOf(ApiPrefix, StringComparison.OrdinalIgnoreCase);
            if (apiIndex >= 0)
            {
                var name = path.Substring(apiIndex + ApiPrefix.Length);
                try
                {
                    await ServeApiAsync(context, name);
                }
                catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
                {
                    // This runs outside Lidarr's error handling: log it, and give the page the reason.
                    NLog.LogManager.GetCurrentClassLogger().Error(ex, "AlbumManager: {0} failed", name);
                    context.Response.Clear();
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message }, Json), "application/json; charset=utf-8");
                }

                return;
            }

            // Authenticate with Spotify: ask for what all Spotify lists need (SpotifySignInShare).
            if (HttpMethods.IsPost(context.Request.Method) &&
                path.EndsWith("/api/v1/importlist/action/startOAuth", StringComparison.OrdinalIgnoreCase))
            {
                await WidenSpotifyScopeAsync(context, next);
                return;
            }

            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                await next();
                return;
            }

            // Interactive search (GET /api/v1/release?albumId= or ?artistId=): match the release first,
            // as SearchReleaseGuard does for the search commands. Only for requests carrying the API key
            // (Lidarr's UI sends it), since this middleware runs before Lidarr's authentication.
            if (path.EndsWith("/api/v1/release", StringComparison.OrdinalIgnoreCase) && HasValidApiKey(context))
            {
                ApplyRulesBeforeInteractiveSearch(context);
            }

            var assetIndex = path.IndexOf(AssetPrefix, StringComparison.OrdinalIgnoreCase);
            if (assetIndex >= 0)
            {
                await ServeAssetAsync(context, path.Substring(assetIndex + AssetPrefix.Length));
                return;
            }

            if (IsApiOrStaticPath(path))
            {
                await next();
                return;
            }

            await InjectAsync(context, next);
        }

        // Lidarr answers with the Spotify page to open ({"oauthUrl": ...}); only its scope is replaced.
        private static async Task WidenSpotifyScopeAsync(HttpContext context, Func<Task> next)
        {
            context.Request.Headers.Remove("Accept-Encoding");

            var originalBody = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            try
            {
                await next();
            }
            finally
            {
                context.Response.Body = originalBody;
            }

            var body = buffer.ToArray();
            if (context.Response.StatusCode == StatusCodes.Status200OK && body.Length > 0)
            {
                try
                {
                    using var json = JsonDocument.Parse(body);
                    if (json.RootElement.ValueKind == JsonValueKind.Object &&
                        json.RootElement.TryGetProperty("oauthUrl", out var value) &&
                        value.GetString() is string url &&
                        url.StartsWith("https://accounts.spotify.com/", StringComparison.OrdinalIgnoreCase))
                    {
                        url = Regex.Replace(url, "(?<=[?&]scope=)[^&]*", Uri.EscapeDataString(Playlists.SpotifySignInShare.AllScopes));
                        body = JsonSerializer.SerializeToUtf8Bytes(new { oauthUrl = url });
                    }
                }
                catch (JsonException)
                {
                }
            }

            if (!context.Response.HasStarted)
            {
                context.Response.ContentLength = body.Length;
            }

            await originalBody.WriteAsync(body);
        }

        private static bool IsApiOrStaticPath(string path)
        {
            if (path.Contains("/api/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/feed/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/content/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/mediacover/", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("/signalr/", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/login", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Anything with a file extension (js, css, map, png, ico, json...) is not the SPA shell.
            var lastSegment = path.Substring(path.LastIndexOf('/') + 1);
            return lastSegment.Contains('.');
        }

        private static async Task InjectAsync(HttpContext context, Func<Task> next)
        {
            // Make sure the inner response compression middleware leaves the body readable.
            context.Request.Headers.Remove("Accept-Encoding");

            var originalBody = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;

            try
            {
                await next();
            }
            finally
            {
                context.Response.Body = originalBody;
            }

            var body = buffer.ToArray();
            var response = context.Response;

            // Upgraded/streamed responses (websockets, long polling) have already sent headers:
            // pass whatever was buffered through untouched.
            if (response.HasStarted)
            {
                if (body.Length > 0)
                {
                    await originalBody.WriteAsync(body);
                }

                return;
            }

            if (response.StatusCode == StatusCodes.Status200OK &&
                response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true &&
                !response.Headers.ContainsKey("Content-Encoding"))
            {
                var html = Encoding.UTF8.GetString(body);
                var marker = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);

                if (marker >= 0 && html.Contains("window.Lidarr", StringComparison.Ordinal))
                {
                    html = html.Insert(marker, Loader.Replace("{VERSION}", Version).Replace("{REPO}", JsonSerializer.Serialize(AlbumManagerPlugin.RepositoryUrl)));
                    body = Encoding.UTF8.GetBytes(html);
                }
            }

            response.ContentLength = body.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await originalBody.WriteAsync(body);
            }
        }

        // Small JSON API for the frontend. This middleware runs before Lidarr's authentication,
        // so every call must carry Lidarr's API key (the frontend reads it from initialize.json).
        private static async Task ServeApiAsync(HttpContext context, string name)
        {
            if (!HasValidApiKey(context))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            object payload;
            var post = HttpMethods.IsPost(context.Request.Method);
            switch (name)
            {
                // The album list with the release check (Library/AlbumList).
                // Built with Lidarr's API types: should a Lidarr update change them, the frontend
                // falls back to Lidarr's own list (logged once).
                case "albums" when !post:
                    byte[] albums;
                    try
                    {
                        albums = Library.AlbumList.Get(_services, Json);
                    }
                    catch (Exception ex)
                    {
                        if (!_albumListFailed)
                        {
                            _albumListFailed = true;
                            NLog.LogManager.GetCurrentClassLogger().Warn(ex, "AlbumManager: album list failed, the pages use Lidarr's");
                        }

                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(new { error = ex.Message }, Json), "application/json; charset=utf-8");
                        return;
                    }

                    context.Response.Headers.CacheControl = "no-store";
                    await WriteAsync(context, albums, "application/json; charset=utf-8");
                    return;

                case "release-check" when !post:
                    payload = _services.GetRequiredService<IReleaseRulesService>().Check();
                    break;

                // Activity → History by album: page, pageSize, sortDirection and eventType as Lidarr's
                // own history request sends them.
                case "history-albums" when !post:
                    var hq = context.Request.Query;
                    payload = _services.GetRequiredService<History.IHistoryAlbumsService>().Get(
                        int.TryParse(hq["page"], out var hPage) ? hPage : 1,
                        int.TryParse(hq["pageSize"], out var hSize) ? hSize : 20,
                        string.Equals(hq["sortDirection"], "ascending", StringComparison.OrdinalIgnoreCase),
                        int.TryParse(hq["eventType"], out var hType) ? (NzbDrone.Core.History.EntityHistoryEventType?)hType : null);
                    break;

                // Interactive Search: the search results' files next to the album's selected release.
                case "search-files" when !post:
                    payload = SearchFiles.Get(
                        int.TryParse(context.Request.Query["albumId"], out var sfAlbum) ? sfAlbum : 0,
                        _services.GetRequiredService<NzbDrone.Core.Music.IReleaseService>(),
                        _services.GetRequiredService<NzbDrone.Core.Music.ITrackService>());
                    break;

                // Interactive Search with the user's own artist/album words (CustomSearch); answers
                // like GET /api/v1/release?albumId=, after the release rules, as that request gets them.
                case "release-search" when !post:
                    var rsq = context.Request.Query;
                    ApplyRulesBeforeInteractiveSearch(context);
                    var found = await CustomSearch.Run(_services,
                        int.TryParse(rsq["albumId"], out var rsAlbum) ? rsAlbum : 0, rsq["artist"], rsq["album"],
                        rsq["albumOnly"] == "1");
                    context.Response.Headers.CacheControl = "no-store";
                    await WriteAsync(context, found, "application/json; charset=utf-8");
                    return;

                // Sent with fetch keepalive, so it completes even when the page is left or reloaded.
                case "set-release" when post:
                    SetReleaseRequest request;
                    try
                    {
                        request = await JsonSerializer.DeserializeAsync<SetReleaseRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        request = null;
                    }

                    if (request == null || request.AlbumId <= 0 || request.ReleaseId <= 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    SetReleaseResult set;
                    try
                    {
                        set = _services.GetRequiredService<IReleaseRulesService>().SetRelease(request.AlbumId, request.ReleaseId, request.RemoveFiles);
                    }
                    catch (Exception ex)
                    {
                        // e.g. a file that can't be deleted; tell the UI why.
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = ex.Message }, Json));
                        return;
                    }

                    if (set == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }

                    // "Confirm & Search": search right away (SearchReleaseGuard keeps the chosen release).
                    var searched = false;
                    if (request.Search)
                    {
                        _services.GetRequiredService<NzbDrone.Core.Messaging.Commands.IManageCommandQueue>()
                            .Push(new NzbDrone.Core.IndexerSearch.AlbumSearchCommand { AlbumIds = new List<int> { request.AlbumId } });
                        searched = true;
                    }

                    payload = new { ok = true, set.Mode, set.Files, set.Removed, set.Managed, set.TracklistDiffers, set.Unmapped, searched };
                    break;

                // "Auto Release" checkboxes: Lidarr's Automatically Switch Release flag = the rules manage the album.
                case "set-managed" when post:
                    SetManagedRequest managedRequest;
                    try
                    {
                        managedRequest = await JsonSerializer.DeserializeAsync<SetManagedRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        managedRequest = null;
                    }

                    if (managedRequest?.AlbumIds == null || managedRequest.AlbumIds.Count == 0)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    try
                    {
                        var managed = _services.GetRequiredService<IReleaseRulesService>().SetManaged(managedRequest.AlbumIds, managedRequest.Managed);
                        payload = new { ok = true, managed.Switched, managed.KeptTitles };
                    }
                    catch (Exception ex)
                    {
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = ex.Message }, Json));
                        return;
                    }

                    break;

                // Manual Import: files that don't match their track or the target release (ImportFit).
                case "import-fit" when post:
                    ImportFitRequest fitRequest;
                    try
                    {
                        fitRequest = await JsonSerializer.DeserializeAsync<ImportFitRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        fitRequest = null;
                    }

                    if (fitRequest == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    payload = ImportFit.Check(_services.GetRequiredService<NzbDrone.Core.Music.ITrackService>(), fitRequest);
                    break;

                // Library → Playlists (Playlists/PlaylistService).
                case "playlists" when !post:
                    payload = _services.GetRequiredService<Playlists.IPlaylistService>().Overview();
                    break;

                case "playlist" when !post:
                    var playlist = _services.GetRequiredService<Playlists.IPlaylistService>().Detail(context.Request.Query["id"].ToString());
                    if (playlist == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }

                    payload = playlist;
                    break;

                // Wanted → Playlist Songs (?kind=wanted), Activity → Queue (?kind=activity) and the
                // playlist markers on Lidarr's pages (?kind=library).
                case "playlist-status" when !post:
                    payload = _services.GetRequiredService<Playlists.IPlaylistService>().SearchStatus();
                    break;

                case "playlist-songs" when !post:
                    payload = _services.GetRequiredService<Playlists.IPlaylistService>().Songs(context.Request.Query["kind"].ToString());
                    break;

                // Activity → Queue → Remove Selected, for playlist songs.
                case "playlist-searches-remove" when post:
                    PlaylistRemoveRequest removeRequest;
                    try
                    {
                        removeRequest = await JsonSerializer.DeserializeAsync<PlaylistRemoveRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        removeRequest = null;
                    }

                    if (removeRequest?.TrackIds == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    _services.GetRequiredService<Playlists.IPlaylistSearchService>().Remove(removeRequest.TrackIds);
                    payload = new { ok = true };
                    break;

                // Link… on the playlists page: the downloaded tracks to choose from.
                case "playlist-link-files" when !post:
                    payload = new
                    {
                        files = _services.GetRequiredService<Playlists.IPlaylistService>()
                            .LinkFiles(context.Request.Query["id"].ToString(), context.Request.Query["q"].ToString())
                    };
                    break;

                // The playlist's monitored toggle.
                case "playlist-monitor" when post:
                    Playlists.PlaylistMonitorRequest monitorRequest;
                    try
                    {
                        monitorRequest = await JsonSerializer.DeserializeAsync<Playlists.PlaylistMonitorRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        monitorRequest = null;
                    }

                    if (monitorRequest?.SpotifyId == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    _services.GetRequiredService<Playlists.IPlaylistService>().Monitor(monitorRequest.SpotifyId, monitorRequest.Monitored);
                    payload = new { ok = true };
                    break;

                // Playlists page → a playlist → Delete: what to do with its files.
                case "playlist-delete" when post:
                    Playlists.PlaylistDeleteRequest deleteRequest;
                    try
                    {
                        deleteRequest = await JsonSerializer.DeserializeAsync<Playlists.PlaylistDeleteRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        deleteRequest = null;
                    }

                    if (deleteRequest?.SpotifyId == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    _services.GetRequiredService<Playlists.IPlaylistService>().ChooseDelete(deleteRequest);
                    payload = new { ok = true };
                    break;

                // Playlists page → a playlist → Edit.
                case "playlist-edit" when post:
                    Playlists.PlaylistEditRequest editRequest;
                    try
                    {
                        editRequest = await JsonSerializer.DeserializeAsync<Playlists.PlaylistEditRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        editRequest = null;
                    }

                    if (editRequest?.SpotifyId == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    _services.GetRequiredService<Playlists.IPlaylistService>().Edit(editRequest);
                    payload = new { ok = true };
                    break;

                // Find album… on the playlists page: albums with their tracks.
                case "playlist-albums" when !post:
                    try
                    {
                        payload = new
                        {
                            albums = _services.GetRequiredService<Playlists.IPlaylistService>()
                                .FindAlbums(context.Request.Query["id"].ToString(), context.Request.Query["q"].ToString())
                        };
                    }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetCurrentClassLogger().Warn(ex, "Playlists: searching albums failed");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = ex.Message }, Json));
                        return;
                    }

                    break;

                // Find album…: this track is the song.
                case "playlist-pick" when post:
                    Playlists.PlaylistPickRequest pickRequest;
                    try
                    {
                        pickRequest = await JsonSerializer.DeserializeAsync<Playlists.PlaylistPickRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        pickRequest = null;
                    }

                    if (pickRequest?.SpotifyId == null || pickRequest.AlbumMbid == null || pickRequest.RecordingId == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    try
                    {
                        _services.GetRequiredService<Playlists.IPlaylistService>().Pick(pickRequest);
                        payload = new { ok = true };
                    }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetCurrentClassLogger().Warn(ex, "Playlists: picking a track failed");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = ex.Message }, Json));
                        return;
                    }

                    break;

                // Link… on the playlists page.
                case "playlist-link" when post:
                    Playlists.PlaylistLinkRequest linkRequest;
                    try
                    {
                        linkRequest = await JsonSerializer.DeserializeAsync<Playlists.PlaylistLinkRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        linkRequest = null;
                    }

                    if (linkRequest?.SpotifyId == null)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    try
                    {
                        _services.GetRequiredService<Playlists.IPlaylistService>().Link(linkRequest);
                        payload = new { ok = true };
                    }
                    catch (Exception ex)
                    {
                        NLog.LogManager.GetCurrentClassLogger().Warn(ex, "Playlists: linking a song failed");
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/json; charset=utf-8";
                        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = ex.Message }, Json));
                        return;
                    }

                    break;

                // Sync: Lidarr's Import List Sync for our lists (all, or { listId }).
                case "playlists-sync" when post:
                    PlaylistSyncRequest syncRequest;
                    try
                    {
                        syncRequest = await JsonSerializer.DeserializeAsync<PlaylistSyncRequest>(context.Request.Body, Json);
                    }
                    catch (JsonException)
                    {
                        syncRequest = null;
                    }

                    payload = new { commandIds = _services.GetRequiredService<Playlists.IPlaylistService>().SyncLists(syncRequest?.ListId) };
                    break;

                // Refresh → confirmed: the empty root folders really are empty.
                case "playlists-forget-files" when post:
                    _services.GetRequiredService<Playlists.IPlaylistService>().ForgetFiles();
                    payload = new { ok = true };
                    break;

                // Look at the library and update Jellyfin now; runs in the background.
                case "playlists-refresh" when post:
                    var playlists = _services.GetRequiredService<Playlists.IPlaylistService>();
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            playlists.Refresh();
                        }
                        catch (Exception ex)
                        {
                            NLog.LogManager.GetCurrentClassLogger().Error(ex, "Playlists: refresh failed");
                        }
                    });
                    payload = new { ok = true, unscannedFolders = playlists.UnscannedFolders() };
                    break;
                default:
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }

            context.Response.Headers.CacheControl = "no-store";
            await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(payload, Json), "application/json; charset=utf-8");
        }

        // Gzipped when the browser takes it and it's worth it: this middleware runs before Lidarr's
        // response compression.
        private static async Task WriteAsync(HttpContext context, byte[] body, string contentType, byte[] gzipped = null)
        {
            var response = context.Response;
            response.ContentType = contentType;
            response.Headers.Vary = "Accept-Encoding";
            if (body.Length > 1024 && context.Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                body = gzipped ?? Gzip(body);
                response.Headers.ContentEncoding = "gzip";
            }

            response.ContentLength = body.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await response.Body.WriteAsync(body);
            }
        }

        private static byte[] Gzip(byte[] body)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
            {
                gzip.Write(body, 0, body.Length);
            }

            return output.ToArray();
        }

        private static bool HasValidApiKey(HttpContext context)
        {
            var config = _services?.GetService<IConfigFileProvider>();
            var given = context.Request.Headers["X-Api-Key"].ToString();
            if (string.IsNullOrEmpty(given))
            {
                given = context.Request.Query["apikey"].ToString();
            }

            return config != null && !string.IsNullOrEmpty(config.ApiKey) && !string.IsNullOrEmpty(given) &&
                   CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(config.ApiKey));
        }

        private static void ApplyRulesBeforeInteractiveSearch(HttpContext context)
        {
            try
            {
                var albumService = _services.GetRequiredService<NzbDrone.Core.Music.IAlbumService>();
                List<NzbDrone.Core.Music.Album> albums = null;
                if (int.TryParse(context.Request.Query["albumId"], out var albumId))
                {
                    albums = albumService.ExistingAlbums(new[] { albumId });
                }
                else if (int.TryParse(context.Request.Query["artistId"], out var artistId))
                {
                    albums = albumService.GetAlbumsByArtist(artistId).Where(a => a.Monitored).ToList();
                }

                if (albums != null && albums.Count > 0)
                {
                    _services.GetRequiredService<IReleaseRulesService>().ApplyToAlbums(albums);
                }
            }
            catch (Exception ex)
            {
                // Never block the search itself.
                NLog.LogManager.GetCurrentClassLogger().Error(ex, "Release rules: could not apply them before an interactive search");
            }
        }

        private sealed class PlaylistRemoveRequest
        {
            public List<string> TrackIds { get; set; }
        }

        private sealed class PlaylistSyncRequest
        {
            public int? ListId { get; set; }
        }

        private sealed class SetManagedRequest
        {
            public List<int> AlbumIds { get; set; }
            public bool Managed { get; set; }
        }

        private sealed class SetReleaseRequest
        {
            public int AlbumId { get; set; }
            public int ReleaseId { get; set; }
            public bool RemoveFiles { get; set; }
            public bool Search { get; set; }
        }

        // Embedded files, read and gzipped once.
        private static readonly Dictionary<string, (byte[] Body, byte[] Gzipped)> Assets = new Dictionary<string, (byte[], byte[])>();

        private static async Task ServeAssetAsync(HttpContext context, string name)
        {
            (byte[] Body, byte[] Gzipped) asset;
            lock (Assets)
            {
                if (!Assets.TryGetValue(name, out asset))
                {
                    using var stream = name.Contains('/') || name.Contains("..")
                        ? null
                        : typeof(AlbumManagerStartupFilter).Assembly.GetManifestResourceStream("AlbumManager." + name);
                    if (stream != null)
                    {
                        using var copy = new MemoryStream();
                        stream.CopyTo(copy);
                        var bytes = copy.ToArray();
                        asset = (bytes, Gzip(bytes));
                        Assets[name] = asset;
                    }
                }
            }

            if (asset.Body == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // The page asks for the script with its content hash (Loader): that URL never changes
            // content, so the browser keeps it instead of downloading it on every page load.
            context.Response.Headers.CacheControl = context.Request.Query["v"] == Version
                ? "public, max-age=31536000, immutable"
                : "no-cache";
            var type = Path.GetExtension(name).ToLowerInvariant() switch
            {
                ".js" => "application/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                _ => "application/octet-stream"
            };
            await WriteAsync(context, asset.Body, type, asset.Gzipped);
        }
    }
}
