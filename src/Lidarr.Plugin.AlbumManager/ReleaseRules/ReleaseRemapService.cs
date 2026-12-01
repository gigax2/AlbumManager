using NLog;
using NzbDrone.Core.Messaging;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // When an album's selected release changes, Lidarr (AlbumEditedService) unlinks every track file
    // and rescans; files whose tags don't fit the new release then end up unmapped. If the new
    // release has the same number of tracks and every file's song (see TrackMatch), we link each file
    // to the track with its song before that happens. Lidarr only unlinks the old release's tracks,
    // and its rescan skips files that are already linked, so the mapping sticks. Otherwise Lidarr's
    // rescan matches the files by their tags, as without the plugin.
    public class ReleaseRemapService : IHandle<AlbumEditedEvent>
    {
        private readonly ITrackService _trackService;
        private readonly Logger _logger;

        public ReleaseRemapService(ITrackService trackService, Logger logger)
        {
            _trackService = trackService;
            _logger = logger;
        }

        [EventHandleOrder(EventHandleOrder.First)]
        public void Handle(AlbumEditedEvent message)
        {
            try
            {
                Remap(message);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Release change: could not remap the files of {0}", message.Album);
            }
        }

        private void Remap(AlbumEditedEvent message)
        {
            if (message.Album?.AlbumReleases == null || message.OldAlbum?.AlbumReleases == null ||
                !message.Album.AlbumReleases.IsLoaded || !message.OldAlbum.AlbumReleases.IsLoaded)
            {
                return;
            }

            var oldRelease = message.OldAlbum.AlbumReleases.Value.Where(r => r.Monitored).ToList();
            var newRelease = message.Album.AlbumReleases.Value.Where(r => r.Monitored).ToList();
            if (oldRelease.Count != 1 || newRelease.Count != 1 || oldRelease[0].Id == newRelease[0].Id)
            {
                return;
            }

            var oldTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(oldRelease[0].Id));
            var withFiles = oldTracks.Where(t => t.TrackFileId > 0).ToList();
            if (withFiles.Count == 0)
            {
                return;
            }

            var newTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(newRelease[0].Id));
            if (newTracks.Count != oldTracks.Count)
            {
                _logger.Info("Release change: {0} has {1} tracks, the new release {2}; not remapping files automatically",
                    message.Album, oldTracks.Count, newTracks.Count);
                return;
            }

            var map = TrackMatch.Map(oldTracks, newTracks);
            var unmatched = withFiles.Count(t => !map.ContainsKey(t.Id));
            if (unmatched > 0)
            {
                _logger.Info("Release change: the new release of {0} lacks the songs of {1} of its {2} file(s); Lidarr's rescan matches the files by their tags",
                    message.Album, unmatched, withFiles.Count);
                return;
            }

            var byId = newTracks.ToDictionary(t => t.Id);
            newTracks.ForEach(t => t.TrackFileId = 0);
            withFiles.ForEach(t => byId[map[t.Id]].TrackFileId = t.TrackFileId);

            _trackService.SetFileIds(newTracks);
            _logger.Info("Release change: remapped {0} file(s) of {1} to the new release's tracks with the same songs",
                withFiles.Count, message.Album);
        }
    }
}
