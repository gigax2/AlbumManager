using FluentValidation;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Spotify;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using SpotifyAPI.Web;
using SpotifyAPI.Web.Models;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Settings → Import Lists → "Spotify Playlists (AlbumManager)". Built on Lidarr's own Spotify list
    // (sign-in, token renewal, playlist picker, the Spotify → MusicBrainz lookup), but it hands Lidarr
    // nothing: Lidarr would add every song's whole album. The tracks go to the PlaylistService instead,
    // which works per song. Lidarr calls Fetch on its Import List Sync schedule, or the Playlists page's
    // Sync button does.
    public class SpotifyPlaylistTracks : SpotifyImportListBase<SpotifyPlaylistTracksSettings>
    {
        private const string TrackFields =
            "next,items(added_at,is_local,track(id,name,duration_ms,disc_number,track_number,external_ids," +
            "artists(id,name),album(id,name,album_type,artists(id,name))))";

        private const string PlaylistFields = "id,name,description,snapshot_id,owner(display_name),images";

        private readonly IPlaylistService _playlists;

        public SpotifyPlaylistTracks(IPlaylistService playlists,
                                     ISpotifyProxy spotifyProxy,
                                     IMetadataRequestBuilder requestBuilder,
                                     IImportListStatusService importListStatusService,
                                     IImportListRepository importListRepository,
                                     IConfigService configService,
                                     IParsingService parsingService,
                                     IHttpClient httpClient,
                                     Logger logger)
            : base(spotifyProxy, requestBuilder, importListStatusService, importListRepository, configService, parsingService, httpClient, logger)
        {
            _playlists = playlists;
        }

        public override string Name => "Spotify Playlists (AlbumManager)";

        // Lidarr's default for Spotify lists is 12 hours; playlists change more often.
        public override TimeSpan MinRefreshInterval => TimeSpan.FromHours(1);

        public override IList<ImportListItemInfo> Fetch()
        {
            var fetched = new List<FetchedPlaylist>();
            var picked = (Settings.PlaylistIds ?? Enumerable.Empty<string>()).Concat(_playlists.ThisIsPlaylists(Definition.Id))
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();


            // A playlist that can't be read keeps its tracks, with the error shown.
            // Spotify is only asked about a playlist now and then (or when Sync asks): in between, the
            // saved copy serves, and the sync only looks at the library again.
            var asked = _playlists.TakeAsked(Definition.Id);
            var every = TimeSpan.FromHours(Math.Max(0, Settings.CheckHours));
            var snapshots = new Dictionary<string, string>();

            var ids = new List<string>();
            foreach (var id in picked)
            {
                if (_playlists.Due(id, every, asked, out var snapshot))
                {
                    ids.Add(id);
                    snapshots[id] = snapshot;
                }
                else
                {
                    fetched.Add(new FetchedPlaylist { SpotifyId = id, Cached = true });
                }
            }

            if (ids.Count > 0)
            {
                ReadFromSpotify(ids, snapshots, fetched);
            }

            _playlists.Synced(Definition.Id, fetched, MapIds, Settings);

            // Nothing for Lidarr to add itself.
            return new List<ImportListItemInfo>();
        }

        private void ReadFromSpotify(List<string> ids, Dictionary<string, string> snapshots, List<FetchedPlaylist> fetched)
        {
            SpotifyWebAPI client;
            try
            {
                client = GetApi();
            }
            catch (Exception ex)
            {
                // Not signed in, or the renewal through Lidarr's relay (spotify.lidarr.audio) failed, mostly a
                // timeout: Spotify wasn't asked, so the playlists are asked at the next sync, not after Check
                // Spotify Every.
                var error = ex is ValidationException
                    ? "Not signed in to Spotify: open the list in Settings → Import Lists and click Authenticate with Spotify"
                    : "Renewing the Spotify sign-in failed (" + ex.Message + "); trying again at the next sync";
                _logger.Warn(ex, "Playlists: {0}", error);
                ids.ForEach(id => fetched.Add(new FetchedPlaylist { SpotifyId = id, Error = error, NotAsked = true }));
                return;
            }

            using (client)
            {
                ids.ForEach(id => fetched.Add(FetchPlaylist(client, id, snapshots[id], RenewUser)));
            }
        }

        // Not used: Fetch above reads the playlists itself.
        public override IList<SpotifyImportListItemInfo> Fetch(SpotifyWebAPI api)
        {
            return new List<SpotifyImportListItemInfo>();
        }

        private FetchedPlaylist FetchPlaylist(SpotifyWebAPI api, string id, string snapshot, Func<string> renew)
        {
            var result = new FetchedPlaylist { SpotifyId = id };
            try
            {
                var info = Execute(api, a => a.GetPlaylist(playlistId: id, fields: PlaylistFields, market: ""), renew);
                result.Name = info.Name;
                result.Description = info.Description;
                result.SnapshotId = info.SnapshotId;
                result.Owner = info.Owner?.DisplayName;
                result.ImageUrl = info.Images?.OrderByDescending(i => i.Width).FirstOrDefault()?.Url;

                if (snapshot != null && info.SnapshotId == snapshot)
                {
                    // Not changed since it was saved: no need to read its songs.
                    result.Unchanged = true;
                    return result;
                }

                var page = Execute(api, a => a.GetPlaylistTracks(id, fields: TrackFields), renew);
                while (page?.Items != null)
                {
                    foreach (var item in page.Items)
                    {
                        var entry = Entry(item);
                        if (entry != null)
                        {
                            result.Tracks.Add(entry);
                        }
                    }

                    if (!page.HasNextPage())
                    {
                        break;
                    }

                    page = Execute(api, a => a.GetNextPage(page), renew);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: Spotify playlist {0} could not be read", id);
                result.Error = ex.Message.Contains("[404]")
                    ? "Spotify doesn't show this playlist: it is private, deleted, or one of Spotify's own (those can't be read by other apps)"
                    : ex.Message.Contains("[401]")
                        ? "Spotify no longer accepts the sign-in (even after renewing it): open the list in Settings → Import Lists and click Authenticate with Spotify again"
                        : ex.Message;
            }

            return result;
        }

        private static PlaylistEntry Entry(PlaylistTrack item)
        {
            var track = item?.Track;
            if (track == null || string.IsNullOrWhiteSpace(track.Name))
            {
                return null;
            }

            var albumArtist = track.Album?.Artists?.FirstOrDefault() ?? track.Artists?.FirstOrDefault();
            // Classical: Spotify names the composer first and files the album under whoever recorded it.
            if (Classical.Is(track.Name, track.Album?.Name, track.Artists?.Select(a => a.Name).ToList()))
            {
                albumArtist = track.Artists[0];
            }

            string isrc = null;
            track.ExternalIds?.TryGetValue("isrc", out isrc);

            return new PlaylistEntry
            {
                SpotifyId = track.Id,
                Title = track.Name,
                Artists = track.Artists?.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? new List<string>(),
                Album = track.Album?.Name,
                AlbumSpotifyId = track.Album?.Id,
                AlbumType = track.Album?.AlbumType,
                AlbumArtist = albumArtist?.Name,
                AlbumArtistSpotifyId = albumArtist?.Id,
                Isrc = isrc,
                DurationMs = track.DurationMs,
                DiscNumber = track.DiscNumber,
                TrackNumber = track.TrackNumber,
                AddedAt = item.AddedAt == default ? null : item.AddedAt,
                Local = item.IsLocal || string.IsNullOrEmpty(track.Id)
            };
        }

        // Spotify album and artist ids -> MusicBrainz ids, with Lidarr's lookup ("0" = no match).
        private Dictionary<string, string> MapIds(IEnumerable<string> albumIds, IEnumerable<string> artistIds)
        {
            var items = albumIds.Distinct().Select(id => new SpotifyImportListItemInfo { AlbumSpotifyId = id })
                .Concat(artistIds.Distinct().Select(id => new SpotifyImportListItemInfo { ArtistSpotifyId = id }))
                .ToList();
            var map = new Dictionary<string, string>();
            if (items.Count == 0)
            {
                return map;
            }

            // Fills the items in place: an MBID, or "0" when the server has no match. When the server
            // fails (it logs the error and returns), the items stay empty: those ids are left out of the
            // map, so they are asked again next sync instead of counting as not found.
            MapSpotifyReleases(items);
            foreach (var item in items)
            {
                if (item.AlbumSpotifyId != null && !string.IsNullOrEmpty(item.AlbumMusicBrainzId))
                {
                    map[item.AlbumSpotifyId] = item.AlbumMusicBrainzId;
                }
                else if (item.ArtistSpotifyId != null && !string.IsNullOrEmpty(item.ArtistMusicBrainzId))
                {
                    map[item.ArtistSpotifyId] = item.ArtistMusicBrainzId;
                }
            }

            return map;
        }

        // As Lidarr's SpotifyProxy.Execute: an expired token is renewed once (renew returns the new one),
        // other errors throw.
        private static T Execute<T>(SpotifyWebAPI api, Func<SpotifyWebAPI, T> call, Func<string> renew, bool retry = true)
            where T : BasicModel
        {
            T result;
            try
            {
                result = call(api);
            }
            catch (FormatException)
            {
                // SpotifyAPI.Web fails on an error reply that isn't JSON (Spotify's plain text refusals).
                throw new SpotifyException("Spotify refused the request");
            }

            if (result.HasError())
            {
                if (result.Error.Status == 401 && retry)
                {
                    api.AccessToken = renew();
                    return Execute(api, call, renew, false);
                }

                throw new SpotifyException("[{0}] {1}", result.Error.Status, result.Error.Message);
            }

            return result;
        }

        private string RenewUser()
        {
            RefreshToken();
            return AccessToken;
        }

        // The "This Is" search (SpotifyLibraryService): Spotify's playlists for the words, an expired
        // sign-in renewed once. Errors throw.
        public SearchItem SearchPlaylists(SpotifyWebAPI api, string words)
        {
            return Execute(api, a => a.SearchItems(words, SpotifyAPI.Web.Enums.SearchType.Playlist, 20), RenewUser);
        }

        // Settings → Test (and Save): the sign-in must work.
        protected override void Test(List<ValidationFailure> failures)
        {
            try
            {
                using var api = GetApi();
                Execute(api, a => a.GetPrivateProfile(), RenewUser);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: Spotify test failed");
                failures.Add(new ValidationFailure(string.Empty, ex.Message));
            }
        }

        // The playlist picker (FieldType.Playlist), as Lidarr's Spotify Playlists list does it.
        public override object RequestAction(string action, IDictionary<string, string> query)
        {
            if (action != "getPlaylists")
            {
                return base.RequestAction(action, query);
            }

            if (string.IsNullOrWhiteSpace(Settings.AccessToken))
            {
                return new { playlists = new List<object>() };
            }

            try
            {
                // Inside: a renewal that fails (relay timeout) is the picker's message, not a failed request.
                using var api = GetApi();
                var profile = Execute(api, a => a.GetPrivateProfile(), RenewUser);
                var page = Execute(api, a => a.GetUserPlaylists(profile.Id), RenewUser);
                var playlists = new List<SimplePlaylist>();
                while (page?.Items != null)
                {
                    playlists.AddRange(page.Items);
                    if (!page.HasNextPage())
                    {
                        break;
                    }

                    page = Execute(api, a => a.GetNextPage(page), RenewUser);
                }

                return new
                {
                    options = new
                    {
                        user = profile.DisplayName,
                        playlists = playlists.OrderBy(p => p.Name).Select(p => new { id = p.Id, name = p.Name })
                    }
                };
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: could not list the Spotify playlists");
                return new { };
            }
        }
    }

    // One playlist as read from Spotify.
    public class FetchedPlaylist
    {
        public string SpotifyId { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string SnapshotId { get; set; }
        public string Owner { get; set; }
        public string ImageUrl { get; set; }
        public List<PlaylistEntry> Tracks { get; set; } = new List<PlaylistEntry>();

        // The saved songs stay: Spotify wasn't asked (Cached), or says the playlist hasn't changed.
        public bool Cached { get; set; }
        public bool Unchanged { get; set; }
        public bool Saved => Cached || Unchanged;

        // With Error: the sign-in failed before Spotify was asked; asked again at the next sync.
        public bool NotAsked { get; set; }

        // Set when the playlist couldn't be read: its stored tracks are kept as they were.
        public string Error { get; set; }
    }
}
