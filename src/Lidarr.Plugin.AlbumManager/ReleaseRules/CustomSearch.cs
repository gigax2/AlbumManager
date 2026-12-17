using System.Reflection;
using System.Text.Json;
using Lidarr.Api.V1.Indexers;
using Microsoft.Extensions.DependencyInjection;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Interactive Search with the user's own search words: Lidarr's album search (ReleaseSearchService)
    // with the artist and album text the indexers are asked for replaced, and the results answered like
    // GET /api/v1/release?albumId= (ReleaseController): same decisions, order, weights, and the same
    // cache, so Lidarr's own grab (POST /api/v1/release) finds them.
    internal static class CustomSearch
    {
        private static readonly JsonSerializerOptions Json = CreateJson();
        private static readonly MethodInfo Clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);

        private static JsonSerializerOptions CreateJson()
        {
            var options = STJson.GetSerializerSettings();
            options.WriteIndented = false;
            return options;
        }

        // Album only: no artist words. Lidarr's indexers all send an artist, each in its own way, so
        // each gets the stand-in it treats as none (by implementation; see ArtistWordsFor).
        public static async Task<byte[]> Run(IServiceProvider services, int albumId, string artistText, string albumText, bool albumOnly = false)
        {
            artistText = albumOnly ? string.Empty : (artistText ?? string.Empty).Trim();
            albumText = (albumText ?? string.Empty).Trim();
            if (albumText.Length == 0 || (!albumOnly && artistText.Length == 0))
            {
                throw new ArgumentException(albumOnly ? "Enter an album to search for." : "Enter both an artist and an album to search for.");
            }

            var album = services.GetRequiredService<IAlbumService>().GetAlbum(albumId);
            var artist = services.GetRequiredService<IArtistService>().GetArtist(album.ArtistId);

            // Only the words sent change: the copy keeps the artist's id and clean name, which match the
            // results to the album. Its metadata is copied too, since Name lives there.
            AlbumSearchCriteria CriteriaFor(string artistWords, out Artist copy)
            {
                copy = (Artist)Clone.Invoke(artist, null);
                var metadata = (ArtistMetadata)Clone.Invoke(artist.Metadata.Value, null);
                metadata.Name = artistWords;
                if (albumOnly)
                {
                    // Tubifarry's Soulseek search also tries the artist's other names.
                    metadata.Aliases = new List<string>();
                }

                copy.Metadata = metadata;
                return new AlbumSearchCriteria
                {
                    Artist = copy,
                    Albums = new List<Album> { album },
                    UserInvokedSearch = true,
                    InteractiveSearch = true,
                    AlbumTitle = albumText,
                    AlbumYear = album.ReleaseDate?.Year ?? 0
                };
            }

            // The results are checked against the artist as in the library (album only) or with the words
            // used: Lidarr matches them to the album by the artist's clean name, which the copies keep.
            var criteria = CriteriaFor(albumOnly ? artist.Name : artistText, out var searched);
            var searchedCopies = new List<Artist> { searched };

            var logger = NLog.LogManager.GetCurrentClassLogger();
            var indexers = services.GetRequiredService<IIndexerFactory>().InteractiveSearchEnabled()
                .Where(i => i.Definition.Tags.Empty() || i.Definition.Tags.Intersect(artist.Tags).Any())
                .ToList();
            logger.Info("Searching {0} indexers for album {1} with \"{2}\" / \"{3}\"", indexers.Count, album.Id, albumOnly ? "(album only)" : artistText, albumText);

            Func<IIndexer, Task<IList<ReleaseInfo>>> fetch = async indexer =>
            {
                try
                {
                    if (!albumOnly)
                    {
                        return await indexer.Fetch(criteria);
                    }

                    var own = CriteriaFor(ArtistWordsFor(indexer.Definition.Implementation), out var ownCopy);
                    lock (searchedCopies)
                    {
                        searchedCopies.Add(ownCopy);
                    }

                    return await indexer.Fetch(own);
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "Error while searching {0} for {1}", indexer.Definition.Name, criteria);
                    return Array.Empty<ReleaseInfo>();
                }
            };
            var batch = await Task.WhenAll(indexers.Select(fetch));
            var reports = batch.SelectMany(x => x).ToList();

            var decisions = services.GetRequiredService<IMakeDownloadDecision>().GetSearchDecision(reports, criteria).ToList();

            // Grabs and history get the real artist, not the copy with the search words.
            foreach (var d in decisions)
            {
                if (d.RemoteAlbum != null && searchedCopies.Any(c => ReferenceEquals(d.RemoteAlbum.Artist, c)))
                {
                    d.RemoteAlbum.Artist = artist;
                }
            }

            // As Lidarr's search: the same result reported twice (by guid) is listed once.
            decisions = decisions
                .GroupBy(d => d.RemoteAlbum.Release.Guid)
                .Select(g => g.OrderBy(d => d.Rejections.Count())
                    .ThenBy(d => d.RemoteAlbum?.Release?.IndexerPriority ?? IndexerDefinition.DefaultPriority).First())
                .ToList();
            decisions = services.GetRequiredService<IPrioritizeDownloadDecision>().PrioritizeDecisions(decisions);

            var profile = services.GetRequiredService<IQualityProfileService>().GetDefaultProfile(string.Empty);
            var cache = services.GetRequiredService<ICacheManager>().GetCache<RemoteAlbum>(typeof(ReleaseController), "remoteAlbums");
            var result = new List<ReleaseResource>();
            foreach (var decision in decisions)
            {
                var release = decision.ToResource();
                release.ReleaseWeight = result.Count;
                release.QualityWeight = profile.GetIndex(release.Quality.Quality).Index * 100 +
                                        release.Quality.Revision.Real * 10 + release.Quality.Revision.Version;
                cache.Set(string.Concat(release.IndexerId, "_", release.Guid), decision.RemoteAlbum, TimeSpan.FromMinutes(30));
                result.Add(release);
            }

            logger.Info("{0} results for album {1} with \"{2}\" / \"{3}\"", result.Count, album.Id, albumOnly ? "(album only)" : artistText, albumText);
            return JsonSerializer.SerializeToUtf8Bytes(result, Json);
        }

        // The artist "name" that makes an indexer search by the album alone:
        // - Tubifarry's Soulseek: "VA" (a Various Artists album: searched without an artist);
        // - Tubifarry's YouTube: empty (it searches album + artist, else the album);
        // - Newznab/Torznab and others: "+", which Lidarr sends as a blank (artist=%20, q=" album"),
        //   since an empty name fails Lidarr's query cleaning.
        private static string ArtistWordsFor(string implementation)
        {
            switch (implementation)
            {
                case "SlskdIndexer":
                    return "VA";
                case "YouTubeIndexer":
                    return string.Empty;
                default:
                    return "+";
            }
        }
    }
}
