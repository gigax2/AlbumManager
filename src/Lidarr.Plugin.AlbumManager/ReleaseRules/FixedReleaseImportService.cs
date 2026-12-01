using System.Collections.Concurrent;
using NLog;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // An album with a fixed release (Automatically Switch Release off) only imports downloads that
    // Lidarr identifies as exactly that release (ReleaseWantedSpecification). Another edition with the
    // same tracks (e.g. the same album released in another country) is then rejected with "Album
    // release not requested" and stays in the queue as "Import failed". In that case this does what
    // the user would do in Manual Import: import the files into the fixed release, each file on the
    // track with its song. Only when the fixed release has every file's song (TrackMatch) and the
    // album has no files yet (Manual Import skips Lidarr's upgrade checks, so it must not replace
    // existing files).
    public class FixedReleaseImportService : IHandle<AlbumImportIncompleteEvent>
    {
        private const string NotRequested = "Album release not requested";

        // Once per download: a failed attempt is left to the user.
        private static readonly ConcurrentDictionary<string, byte> Handled = new ConcurrentDictionary<string, byte>();

        private readonly IReleaseRulesService _rules;
        private readonly IAlbumService _albumService;
        private readonly IReleaseService _releaseService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IManualImportService _manualImportService;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public FixedReleaseImportService(IReleaseRulesService rules,
                                         IAlbumService albumService,
                                         IReleaseService releaseService,
                                         ITrackService trackService,
                                         IMediaFileService mediaFileService,
                                         IManualImportService manualImportService,
                                         IManageCommandQueue commandQueue,
                                         Logger logger)
        {
            _rules = rules;
            _albumService = albumService;
            _releaseService = releaseService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
            _manualImportService = manualImportService;
            _commandQueue = commandQueue;
            _logger = logger;
        }

        public void Handle(AlbumImportIncompleteEvent message)
        {
            try
            {
                TryImport(message.TrackedDownload);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Fixed release: could not check the incomplete import of {0}", message.TrackedDownload?.DownloadItem?.Title);
            }
        }

        private void TryImport(TrackedDownload download)
        {
            var albums = download?.RemoteAlbum?.Albums;
            var item = download?.ImportItem ?? download?.DownloadItem;
            var downloadId = download?.DownloadItem?.DownloadId;
            if (albums == null || albums.Count != 1 || item == null || string.IsNullOrEmpty(downloadId) || _rules.ActiveRuleCount() == 0)
            {
                return;
            }

            var album = _albumService.GetAlbum(albums[0].Id);
            if (album.AnyReleaseOk)
            {
                return; // managed: Lidarr switches to the downloaded edition, the release rules switch back
            }

            if (!Handled.TryAdd(downloadId, 0))
            {
                return;
            }

            if (Handled.Count > 500)
            {
                Handled.Clear();
                Handled.TryAdd(downloadId, 0);
            }

            var title = item.Title;
            var fixedRelease = _releaseService.GetReleasesByAlbum(album.Id).FirstOrDefault(r => r.Monitored);
            if (fixedRelease == null)
            {
                return;
            }

            if (_mediaFileService.GetFilesByAlbum(album.Id).Count > 0)
            {
                _logger.Debug("Fixed release: {0} already has files; leaving the import of {1} to the user", album, title);
                return;
            }

            var artist = download.RemoteAlbum.Artist;
            var files = _manualImportService.GetMediaFiles(item.OutputPath.FullPath, downloadId, artist, FilterFilesType.None, false)
                .Where(f => !f.AdditionalFile)
                .ToList();
            if (files.Count == 0)
            {
                return;
            }

            // Every file identified as the same other release of this album, and rejected only for that.
            var other = files[0].Release;
            if (other == null || other.Id == fixedRelease.Id ||
                files.Any(f => f.Album?.Id != album.Id || f.Release?.Id != other.Id || f.Tracks == null || f.Tracks.Count == 0 ||
                               (f.Rejections != null && f.Rejections.Any(r => r.Reason != NotRequested))))
            {
                _logger.Debug("Fixed release: {0} wasn't rejected only for being another release of {1}; leaving it to the user", title, album);
                return;
            }

            if (other.TrackCount != fixedRelease.TrackCount)
            {
                _logger.Info("Fixed release: {0} is {1} ({2} tracks), not the fixed release {3} of {4} ({5} tracks); it can't be imported into it. Use Manual Import or remove it in Activity → Queue",
                    title, other, other.TrackCount, fixedRelease, album, fixedRelease.TrackCount);
                return;
            }

            var otherTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(other.Id));
            var fixedTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(fixedRelease.Id));
            if (otherTracks.Count != fixedTracks.Count || otherTracks.Count == 0)
            {
                return;
            }

            // Each file goes to the fixed release's track with the same song (same recording, same title,
            // or for titles in another script about the same length), so every file's song must be there.
            var map = TrackMatch.Map(otherTracks, fixedTracks);
            var missing = files.SelectMany(f => f.Tracks).Where(t => !map.ContainsKey(t.Id)).Select(t => t.Title).Distinct().ToList();
            if (missing.Count > 0)
            {
                _logger.Info("Fixed release: {0} is {1}, which has songs the fixed release {2} of {3} doesn't have ({4}); leaving it to the user (Manual Import)",
                    title, other, fixedRelease, album, string.Join(", ", missing.Take(5)));
                return;
            }

            var command = new ManualImportCommand
            {
                ImportMode = ImportMode.Auto,
                ReplaceExistingFiles = false,
                Files = files.Select(f => new ManualImportFile
                {
                    Path = f.Path,
                    ArtistId = artist.Id,
                    AlbumId = album.Id,
                    AlbumReleaseId = fixedRelease.Id,
                    TrackIds = f.Tracks.Select(t => map[t.Id]).Distinct().ToList(),
                    Quality = f.Quality,
                    ReleaseGroup = f.ReleaseGroup,
                    IndexerFlags = f.IndexerFlags,
                    DownloadId = downloadId,
                    DisableReleaseSwitching = true
                }).ToList()
            };

            _commandQueue.Push(command);
            _logger.Info("Fixed release: {0} was identified as {1}, another edition of {2} with the same {3} songs. Importing it into the fixed release {4} (each file on the track with its song)",
                title, other, album, other.TrackCount, fixedRelease);
        }
    }
}
