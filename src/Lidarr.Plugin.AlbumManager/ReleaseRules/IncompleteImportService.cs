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
    // A download Lidarr identified as another release of the album than the one it should go to, and
    // rejected only for that, stays in the queue as "Import failed". This then does what the user would
    // do in Manual Import: import the files into the release the album should have, each file on the
    // track with its song.
    // - Fixed release (Automatically Switch Release off): Lidarr only imports exactly that release
    //   (ReleaseWantedSpecification). Another edition with the same tracks (e.g. the same album
    //   released in another country) is rejected with "Album release not requested".
    // - Managed (on): Lidarr imports the release the files fit best, and the release rules switch the
    //   album back afterwards. But when the files' tags name a bigger edition (disc 1 of a deluxe box
    //   set), Lidarr identifies them as that and rejects them with "Has missing tracks". They go into
    //   the rules pick when they are exactly its songs.
    // Only when the album has no files yet: Manual Import skips Lidarr's upgrade checks, so it must not
    // replace existing files.
    public class IncompleteImportService : IHandle<AlbumImportIncompleteEvent>
    {
        private const string NotRequested = "Album release not requested";
        private const string MissingTracks = "Has missing tracks";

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

        public IncompleteImportService(IReleaseRulesService rules,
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
                _logger.Error(ex, "Release rules: could not check the incomplete import of {0}", message.TrackedDownload?.DownloadItem?.Title);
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

            if (!Handled.TryAdd(downloadId, 0))
            {
                return;
            }

            if (Handled.Count > 500)
            {
                Handled.Clear();
                Handled.TryAdd(downloadId, 0);
            }

            var album = _albumService.GetAlbum(albums[0].Id);
            var managed = album.AnyReleaseOk;
            var log = managed ? "Release rules" : "Fixed release";
            var title = item.Title;
            var target = managed
                ? _rules.RulesPick(album)
                : _releaseService.GetReleasesByAlbum(album.Id).FirstOrDefault(r => r.Monitored);
            if (target == null)
            {
                return;
            }

            if (_mediaFileService.GetFilesByAlbum(album.Id).Count > 0)
            {
                _logger.Debug("{0}: {1} already has files; leaving the import of {2} to the user", log, album, title);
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
            var reason = managed ? MissingTracks : NotRequested;
            if (other == null || other.Id == target.Id ||
                files.Any(f => f.Album?.Id != album.Id || f.Release?.Id != other.Id || f.Tracks == null || f.Tracks.Count == 0 ||
                               (f.Rejections != null && f.Rejections.Any(r => r.Reason != reason))))
            {
                _logger.Debug("{0}: {1} wasn't rejected only for being another release of {2}; leaving it to the user", log, title, album);
                return;
            }

            var targetTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(target.Id));
            var fileTracks = TrackMatch.Ordered(files.SelectMany(f => f.Tracks).GroupBy(t => t.Id).Select(g => g.First()));
            Dictionary<int, int> map;
            if (managed)
            {
                // All of the pick's songs and nothing else: Lidarr doesn't import incomplete downloads
                // automatically either.
                if (fileTracks.Count != targetTracks.Count)
                {
                    _logger.Info("Release rules: {0} is {1} of the {2} tracks of {3}, not the {4} of the rules pick {5} of {6}; it can't be imported into it. Use Manual Import or remove it in Activity → Queue",
                        title, fileTracks.Count, other.TrackCount, other, targetTracks.Count, target, album);
                    return;
                }

                map = TrackMatch.Map(fileTracks, targetTracks);
            }
            else
            {
                if (other.TrackCount != target.TrackCount)
                {
                    _logger.Info("Fixed release: {0} is {1} ({2} tracks), not the fixed release {3} of {4} ({5} tracks); it can't be imported into it. Use Manual Import or remove it in Activity → Queue",
                        title, other, other.TrackCount, target, album, target.TrackCount);
                    return;
                }

                var otherTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(other.Id));
                if (otherTracks.Count != targetTracks.Count || otherTracks.Count == 0)
                {
                    return;
                }

                map = TrackMatch.Map(otherTracks, targetTracks);
            }

            // Each file goes to the target's track with the same song (same recording, same title, or for
            // titles in another script about the same length), so every file's song must be there. A big
            // edition may also hold other versions of the songs (live, demo); those differ in length.
            // Told apart in the message: songs the target lacks, and songs it has in another version.
            var targetById = targetTracks.ToDictionary(t => t.Id);
            var absent = fileTracks.Where(t => !map.ContainsKey(t.Id)).Select(t => t.Title).Distinct().ToList();
            var otherVersion = fileTracks.Where(t => managed && map.ContainsKey(t.Id) && !TrackMatch.SameVersion(t, targetById[map[t.Id]]))
                .Select(t => t.Title).Distinct().ToList();
            if (absent.Count + otherVersion.Count > 0)
            {
                static string Names(List<string> titles) => string.Join(", ", titles.Take(5)) + (titles.Count > 5 ? ", …" : string.Empty);
                var pick = $"{(managed ? "rules pick" : "fixed release")} {target} of {album}";
                var what = absent.Count == 0
                    ? $"whose versions of some songs differ in length from the {pick} ({Names(otherVersion)})"
                    : $"which has songs the {pick} doesn't have ({Names(absent)})" +
                      (otherVersion.Count > 0 ? $" and other versions of some ({Names(otherVersion)})" : string.Empty);
                _logger.Info("{0}: {1} is {2}, {3}; leaving it to the user (Manual Import)", log, title, other, what);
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
                    AlbumReleaseId = target.Id,
                    TrackIds = f.Tracks.Select(t => map[t.Id]).Distinct().ToList(),
                    Quality = f.Quality,
                    ReleaseGroup = f.ReleaseGroup,
                    IndexerFlags = f.IndexerFlags,
                    DownloadId = downloadId,

                    // Lidarr turns Automatically Switch Release off for this; a managed album keeps it.
                    DisableReleaseSwitching = !managed
                }).ToList()
            };

            _commandQueue.Push(command);
            if (managed)
            {
                _logger.Info("Release rules: {0} was identified as {1} ({2} tracks) but holds just the {3} songs of the rules pick {4} of {5}. Importing it into the rules pick (each file on the track with its song)",
                    title, other, other.TrackCount, target.TrackCount, target, album);
            }
            else
            {
                _logger.Info("Fixed release: {0} was identified as {1}, another edition of {2} with the same {3} songs. Importing it into the fixed release {4} (each file on the track with its song)",
                    title, other, album, other.TrackCount, target);
            }
        }
    }
}
