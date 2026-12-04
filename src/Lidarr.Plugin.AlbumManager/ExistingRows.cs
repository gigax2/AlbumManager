using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager
{
    // Lidarr's lookups by a list of ids throw when any row is gone (deleted meanwhile, or tracks replaced
    // by a refresh): these return the rows that are still there.
    internal static class ExistingRows
    {
        public static List<Album> ExistingAlbums(this IAlbumService service, IEnumerable<int> ids) =>
            Get(ids, x => service.GetAlbums(x), service.GetAlbum);

        public static List<Artist> ExistingArtists(this IArtistService service, IEnumerable<int> ids) =>
            Get(ids, x => service.GetArtists(x), service.GetArtist);

        public static List<Track> ExistingTracks(this ITrackService service, IEnumerable<int> ids) =>
            Get(ids, x => service.GetTracks(x), service.GetTrack);

        public static List<TrackFile> ExistingFiles(this IMediaFileService service, IEnumerable<int> ids) =>
            Get(ids, x => service.Get(x), service.Get);

        private static List<T> Get<T>(IEnumerable<int> ids, Func<List<int>, IEnumerable<T>> all, Func<int, T> one)
        {
            var list = ids.Distinct().ToList();
            if (list.Count == 0)
            {
                return new List<T>();
            }

            try
            {
                return all(list).ToList();
            }
            catch (ApplicationException)
            {
                // At least one is gone: one by one.
                var found = new List<T>();
                foreach (var id in list)
                {
                    try
                    {
                        found.Add(one(id));
                    }
                    catch (ModelNotFoundException)
                    {
                    }
                }

                return found;
            }
        }
    }
}
