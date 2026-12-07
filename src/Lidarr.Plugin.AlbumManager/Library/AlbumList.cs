using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lidarr.Api.V1.Albums;
using Lidarr.Api.V1.Artist;
using Lidarr.Plugin.AlbumManager.Rules;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.ArtistStats;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Library
{
    // The album list the frontend works with, and the release rules' verdicts on it, in one request:
    // Lidarr's GET /api/v1/album reads the same albums, releases and statistics as the release check,
    // and sends what the frontend doesn't use (every album's artist with its links, images and
    // members, the selected release's media, links, genres; indented). Built with Lidarr's own
    // mappers, so what is sent is exactly what Lidarr sends, less those.
    public static class AlbumList
    {
        private static readonly HashSet<string> AlbumDropped = new HashSet<string> { "links", "genres", "ratings", "media", "overview" };
        private static readonly HashSet<string> ReleaseDropped = new HashSet<string> { "media" };
        private static readonly HashSet<string> ArtistDropped = new HashSet<string>
        {
            "links", "images", "members", "genres", "ratings", "overview", "nextAlbum", "lastAlbum", "statistics", "remotePoster", "addOptions"
        };

        private static readonly JsonSerializerOptions Json = CreateJson();

        private static JsonSerializerOptions CreateJson()
        {
            var options = STJson.GetSerializerSettings();
            options.WriteIndented = false;
            options.TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    info =>
                    {
                        var dropped = info.Type == typeof(AlbumResource) ? AlbumDropped
                            : info.Type == typeof(AlbumReleaseResource) ? ReleaseDropped
                            : info.Type == typeof(ArtistResource) ? ArtistDropped
                            : null;
                        if (dropped == null)
                        {
                            return;
                        }

                        for (var i = info.Properties.Count - 1; i >= 0; i--)
                        {
                            if (dropped.Contains(info.Properties[i].Name))
                            {
                                info.Properties.RemoveAt(i);
                            }
                        }
                    }
                }
            };
            return options;
        }

        // {"albums":[…],"check":{…}}: the albums as JSON written with Lidarr's settings, the check with
        // the plugin's (as the release-check endpoint sends it).
        public static byte[] Get(IServiceProvider services, JsonSerializerOptions checkJson)
        {
            var albumService = Resolve<IAlbumService>(services);
            var artistService = Resolve<IArtistService>(services);
            var releaseService = Resolve<IReleaseService>(services);
            var statisticsService = Resolve<IArtistStatisticsService>(services);
            var coverMapper = Resolve<IMapCoversToLocal>(services);
            var rules = Resolve<IReleaseRulesService>(services);

            var albums = albumService.GetAllAlbums();
            var artists = artistService.GetAllArtists();
            var releases = releaseService.GetAllReleases();
            var statistics = statisticsService.ArtistStatistics();

            var artistByMetadata = new Dictionary<int, Artist>();
            foreach (var artist in artists)
            {
                artistByMetadata[artist.ArtistMetadataId] = artist;
            }

            var releasesByAlbum = releases.ToLookup(r => r.AlbumId);
            var albumStatistics = new Dictionary<int, AlbumStatistics>();
            foreach (var s in statistics.SelectMany(a => a.AlbumStatistics ?? new List<AlbumStatistics>()))
            {
                albumStatistics.TryAdd(s.AlbumId, s);
            }

            var resources = new List<AlbumResource>(albums.Count);
            foreach (var album in albums)
            {
                // As Lidarr's list: albums whose artist is gone are left out.
                if (!artistByMetadata.TryGetValue(album.ArtistMetadataId, out var artist))
                {
                    continue;
                }

                album.Artist = artist;
                album.AlbumReleases = releasesByAlbum[album.Id].ToList();
                var resource = album.ToResource();
                resource.Statistics = albumStatistics.TryGetValue(album.Id, out var st) ? st.ToResource() : null;

                // Only the cover is shown (and sent); Lidarr looks at the disk for each image it maps.
                var covers = (resource.Images ?? new List<MediaCover>()).Where(i => i.CoverType == MediaCoverTypes.Cover).ToList();
                if (covers.Count > 0)
                {
                    coverMapper.ConvertToLocalUrls(resource.Id, MediaCoverEntity.Album, covers);
                }

                resource.Images = covers;
                resources.Add(resource);
            }

            var check = rules.Check(albums, artists, releasesByAlbum, ReleaseRulesService.TrackFileCounts(statistics));
            var playlistOnly = Resolve<Playlists.IPlaylistService>(services).PlaylistOnlyAlbums(albums, artistByMetadata,
                id => albumStatistics.TryGetValue(id, out var stat) ? stat.TrackFileCount : 0);

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("albums");
                JsonSerializer.Serialize(writer, resources, Json);
                writer.WritePropertyName("check");
                JsonSerializer.Serialize(writer, check, checkJson);
                writer.WritePropertyName("playlistOnly");
                JsonSerializer.Serialize(writer, playlistOnly.OrderBy(id => id).ToList());
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        private static T Resolve<T>(IServiceProvider services)
        {
            return (T)(services.GetService(typeof(T)) ?? throw new InvalidOperationException(typeof(T).Name + " is not available"));
        }
    }
}
