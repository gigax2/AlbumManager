using Lidarr.Plugin.AlbumManager.Playlists;
using NLog;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.ArtistStats;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // POST /api/v1/command {"name":"ApplyReleaseRules","albumIds":[..]} (or artistIds; neither = whole library)
    // force: also switch albums whose downloaded files can't move to the rules pick; their files are
    // removed (Lidarr's recycle bin when set) and the album is searched for the new release.
    public class ApplyReleaseRulesCommand : Command
    {
        public List<int> AlbumIds { get; set; } = new List<int>();
        public List<int> ArtistIds { get; set; } = new List<int>();
        public bool Force { get; set; }

        public override bool SendUpdatesToClient => true;
    }

    public class ReleaseRulesResult
    {
        public List<string> SkippedTitles { get; set; } = new List<string>();

        public int Checked { get; set; }
        public int Changed { get; set; }
        public int SkippedWithFiles { get; set; }
        public int Remapped { get; set; }
        public int NoMatch { get; set; }

        // Forced: switched after removing their files, to be searched for the new release.
        public List<int> ReplacedIds { get; set; } = new List<int>();
        public int Failed { get; set; }

        // Albums with Automatically Switch Release off: the plugin leaves their release alone.
        public int Unmanaged { get; set; }
    }

    // What turning "the rules manage this album" (Automatically Switch Release) on or off did.
    public class SetManagedResult
    {
        // Albums switched to the rules' pick (turning it on); KeptTitles: those whose files can't move.
        public int Switched { get; set; }
        public List<string> KeptTitles { get; set; } = new List<string>();
    }

    // A downloaded album whose selected release isn't the one the rules would pick.
    public class ReleaseMismatch
    {
        public int AlbumId { get; set; }
        public int CurrentReleaseId { get; set; }

        public int PreferredReleaseId { get; set; }

        // "excluded": the current release fails Must Contain / Must Not Contain.
        // "preferred": it passes, but another release ranks higher.
        // "noMatch": no release passes the filters and it isn't the fallback pick.
        public string Reason { get; set; }

        // The album's files can move to the preferred release: same track count, and it has every file's
        // song (TrackMatch). Only then do the rules switch the album.
        public bool FilesCanMove { get; set; }

        // Same track count, but this many files have no song in the preferred release: choosing it by
        // hand moves the others and leaves these unmapped.
        public int FilesUnmatched { get; set; }
    }

    public class AlbumRuleVerdict
    {
        // The release the rules would pick (a fallback pick when none passes the filters).
        public int PreferredReleaseId { get; set; }

        // Releases that fail Must Contain / Must Not Contain.
        public List<int> FailingReleaseIds { get; set; }

        // Track count of the release the album's files are on (0 without files). Releases with this
        // many tracks win ties, since the files may be able to move to them.
        public int FilesTrackCount { get; set; }

        // Set when no release passes the filters: "mustContain" (ranked the releases passing
        // Must Not Contain) or "all" (ranked every release).
        public string Fallback { get; set; }
    }

    // What SetRelease did, for the UI's feedback. Mode: "unchanged" (already selected), "noFiles",
    // "remapped" (files moved to the new release's tracks, no rescan) or "rescan" (Lidarr unlinked
    // the files and rescans them; it may switch back to the release they match).
    public class SetReleaseResult
    {
        // Also "filesRemoved": the album's files were deleted (Lidarr's recycle bin if set) so the
        // album can switch to a release they don't fit.
        public string Mode { get; set; }
        public int Removed { get; set; }
        public int Files { get; set; }

        // Automatically Switch Release after the change (false: the release is fixed by hand).
        public bool Managed { get; set; }

        // "rescan" because the new release has the same number of tracks but none of the files' songs.
        public bool TracklistDiffers { get; set; }

        // "remapped", but the new release lacks these songs: their files are now unmapped (Unmapped Files).
        public List<string> Unmapped { get; set; } = new List<string>();
    }

    public class ReleaseCheckResult
    {
        public int Rules { get; set; }

        // Lidarr's recycle bin folder (empty: deleted files are gone for good).
        public string RecycleBin { get; set; }
        public List<ReleaseMismatch> Mismatches { get; set; } = new List<ReleaseMismatch>();
        public Dictionary<int, AlbumRuleVerdict> Albums { get; set; } = new Dictionary<int, AlbumRuleVerdict>();
    }

    public interface IReleaseRulesService
    {
        ReleaseRulesResult Apply(Artist artist, IEnumerable<Album> albums, bool force = false);
        ReleaseRulesResult ApplyToAlbums(IEnumerable<Album> albums, bool force = false, Action<int, int> progress = null);
        int ActiveRuleCount();
        ReleaseCheckResult Check();

        // The same with the library already loaded (the album list endpoint reads it anyway).
        ReleaseCheckResult Check(IEnumerable<Album> albums, IEnumerable<Artist> artists, ILookup<int, AlbumRelease> releasesByAlbum, IReadOnlyDictionary<int, int> trackFiles);
        SetReleaseResult SetRelease(int albumId, int releaseId, bool removeFiles = false);
        SetManagedResult SetManaged(List<int> albumIds, bool managed);
        AlbumRelease RequiredDownloadRelease(Album album, Artist artist = null);
        AlbumRelease RulesPick(Album album);
    }

    // Which albums the plugin manages is Lidarr's own per-album "Automatically Switch Release" flag
    // (Album.AnyReleaseOk). On: the release rules pick the release and keep the album on it (for new
    // albums, before searches, after imports). Off: the selected release is fixed; the plugin leaves it
    // alone, and Lidarr itself only imports that release. Choosing a release by hand (the plugin's
    // dropdowns, Lidarr's Edit Album, Manual Import's release picker) turns the flag off unless it's
    // the rules' pick.
    public class ReleaseRulesService : IReleaseRulesService,
                                       IHandle<AlbumInfoRefreshedEvent>,
                                       IHandle<AlbumImportedEvent>,
                                       IHandle<AlbumEditedEvent>,
                                       IExecute<ApplyReleaseRulesCommand>
    {
        // The connections list is read from the database on every call; rules are needed per artist
        // and per search result, so keep it (parsed, tagged rules first) for a few seconds.
        private static readonly object DefinitionsLock = new object();
        private static List<(Rule Rule, HashSet<int> Tags)> _rules;
        private static DateTime _definitionsAt;

        private readonly INotificationFactory _notificationFactory;
        private readonly IReleaseService _releaseService;
        private readonly IAlbumService _albumService;
        private readonly IArtistService _artistService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IEventAggregator _eventAggregator;
        private readonly ITrackService _trackService;
        private readonly IArtistStatisticsService _statistics;
        private readonly IDeleteMediaFiles _deleteMediaFiles;
        private readonly IConfigService _configService;
        private readonly IManageCommandQueue _commandQueue;
        private readonly IPlaylistStore _playlists;
        private readonly Logger _logger;

        public ReleaseRulesService(INotificationFactory notificationFactory,
                                   IReleaseService releaseService,
                                   IAlbumService albumService,
                                   IArtistService artistService,
                                   IMediaFileService mediaFileService,
                                   ITrackService trackService,
                                   IArtistStatisticsService statistics,
                                   IDeleteMediaFiles deleteMediaFiles,
                                   IConfigService configService,
                                   IManageCommandQueue commandQueue,
                                   IEventAggregator eventAggregator,
                                   IPlaylistStore playlists,
                                   Logger logger)
        {
            _commandQueue = commandQueue;
            _playlists = playlists;
            _statistics = statistics;
            _deleteMediaFiles = deleteMediaFiles;
            _configService = configService;
            _trackService = trackService;
            _notificationFactory = notificationFactory;
            _releaseService = releaseService;
            _albumService = albumService;
            _artistService = artistService;
            _mediaFileService = mediaFileService;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        // New albums found while refreshing an artist (including a freshly added artist).
        // Runs before Lidarr's post-refresh scan and "search on add", so searches use the rule's release.
        public void Handle(AlbumInfoRefreshedEvent message)
        {
            if (message.Added == null || message.Added.Count == 0)
            {
                return;
            }

            try
            {
                var result = Apply(message.Artist, message.Added);
                if (result.Changed > 0)
                {
                    _logger.Info("Release rules: selected a different release for {0} of {1} new album(s) by {2}",
                        result.Changed, result.Checked, message.Artist);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Release rules: failed for new albums of {0}", message.Artist);
            }
        }

        // After an import Lidarr selects the release the imported files were identified as
        // (ImportApprovedTracks), which may not be the rules' pick. Put the album back on the pick when
        // the pick has every file's song (the files move along, see SwitchKeepingFiles). Manual Import
        // with a release picked by hand turns Automatically Switch Release off before importing, so
        // that choice stays (Apply skips unmanaged albums).
        public void Handle(AlbumImportedEvent message)
        {
            if (message.Album == null)
            {
                return;
            }

            try
            {
                var result = ApplyToAlbums(new List<Album> { message.Album });
                if (result.Changed > 0)
                {
                    _logger.Info("Release rules: after importing {0}, switched it back to the rules' release", message.Album);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Release rules: failed after importing {0}", message.Album);
            }
        }

        // Lidarr's Edit Album (PUT /api/v1/album) changed the selected release. Unless the user also
        // changed Automatically Switch Release in the same save, a release other than the rules' pick
        // turns it off (otherwise the rules would switch the album back before the next search), and
        // the rules' pick turns it on. Lidarr's import publishes this event with the same album as old
        // and new, and our own switches (SwitchRelease) are skipped: SetRelease sets the flag itself.
        // Runs before Lidarr saves the releases, but after it saved the album: update just the flag.
        // Handlers run synchronously on the publishing thread, hence the thread-static marker.
        [ThreadStatic]
        private static bool _ownSwitch;

        public void Handle(AlbumEditedEvent message)
        {
            try
            {
                var album = message.Album;
                var old = message.OldAlbum;
                if (_ownSwitch || album == null || old == null || ReferenceEquals(album, old) || album.AnyReleaseOk != old.AnyReleaseOk ||
                    album.AlbumReleases == null || old.AlbumReleases == null || !album.AlbumReleases.IsLoaded || !old.AlbumReleases.IsLoaded)
                {
                    return;
                }

                var now = album.AlbumReleases.Value.Where(r => r.Monitored).ToList();
                var before = old.AlbumReleases.Value.Where(r => r.Monitored).ToList();
                if (now.Count != 1 || (before.Count == 1 && before[0].Id == now[0].Id))
                {
                    return;
                }

                var managed = IsRulesPick(album, album.AlbumReleases.Value, now[0], before.Count == 1 ? before[0] : null);
                if (managed == null || managed.Value == album.AnyReleaseOk)
                {
                    return;
                }

                album.AnyReleaseOk = managed.Value;
                _albumService.UpdateMany(new List<Album> { album });
                _logger.Info(managed.Value
                    ? "Release of {0} set to the rules' pick in Edit Album: the release rules manage it again (Automatically Switch Release on)"
                    : "Release of {0} chosen by hand in Edit Album: Automatically Switch Release turned off, so the release rules leave it on this release", album);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Release rules: could not handle the release change of {0}", message.Album);
            }
        }

        // Is `selected` the release the rules pick for the album? null when no rules apply to it.
        private bool? IsRulesPick(Album album, List<AlbumRelease> releases, AlbumRelease selected, AlbumRelease filesRelease)
        {
            var artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
            var rules = artist == null ? new List<Rule>() : RulesFor(artist);
            if (rules.Count == 0 || releases.Count < 2)
            {
                return null;
            }

            var keep = filesRelease != null && _mediaFileService.GetFilesByAlbum(album.Id).Count > 0 ? filesRelease.TrackCount : 0;
            return Choose(rules, ForPlaylists(album, artist, releases), out _, keep)?.Id == selected.Id;
        }

        public void Execute(ApplyReleaseRulesCommand message)
        {
            List<Album> albums;
            if (message.AlbumIds != null && message.AlbumIds.Any())
            {
                albums = _albumService.ExistingAlbums(message.AlbumIds);
            }
            else if (message.ArtistIds != null && message.ArtistIds.Any())
            {
                albums = message.ArtistIds.SelectMany(id => _albumService.GetAlbumsByArtist(id)).ToList();
            }
            else
            {
                albums = _albumService.GetAllAlbums();
            }

            // Progress for Lidarr's task toast and the Albums view (it polls the command's message).
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var total = ApplyToAlbums(albums, message.Force, (done, count) =>
            {
                if (done < count && clock.ElapsedMilliseconds >= 1000)
                {
                    clock.Restart();
                    _logger.ProgressInfo($"Applying release rules: {done} of {count} albums");
                }
            });
            var msg = $"Release rules: changed {total.Changed} of {total.Checked} album(s)";
            var how = new List<string>();
            if (total.Remapped > 0)
            {
                how.Add($"{total.Remapped} with downloaded files, remapped to the new release");
            }

            if (total.ReplacedIds.Count > 0)
            {
                how.Add($"{total.ReplacedIds.Count} with files that don't fit the new release, removed " +
                    (string.IsNullOrWhiteSpace(_configService.RecycleBin) ? "permanently" : "to the recycle bin") + " and searched again");
                _commandQueue.Push(new NzbDrone.Core.IndexerSearch.AlbumSearchCommand { AlbumIds = total.ReplacedIds });
            }

            if (how.Count > 0)
            {
                msg += $" ({string.Join("; ", how)})";
            }

            if (total.Failed > 0)
            {
                msg += $", failed to switch {total.Failed} (see the log)";
            }

            if (total.SkippedWithFiles > 0)
            {
                var names = string.Join(", ", total.SkippedTitles.Take(5)) + (total.SkippedTitles.Count > 5 ? $" and {total.SkippedTitles.Count - 5} more" : "");
                msg += $", kept {total.SkippedWithFiles} on their current release ({names}): their downloaded files can't move to the better release, which has a different track count or other songs (Force Rules replaces the files)";
            }

            if (total.NoMatch > 0)
            {
                msg += $", {total.NoMatch} had no release matching the rules (ranked the remaining releases instead)";
            }

            if (total.Unmanaged > 0)
            {
                msg += $", left {total.Unmanaged} alone (Automatically Switch Release is off, so their release is fixed)";
            }

            _logger.ProgressInfo(msg);
        }

        // Albums of any artists: each artist's albums go through Apply with that artist's rules. Read
        // again first, so the Automatically Switch Release flag is current (e.g. Manual Import turns it
        // off just before importing).
        // progress(done, count): called after each artist's albums.
        public ReleaseRulesResult ApplyToAlbums(IEnumerable<Album> albums, bool force = false, Action<int, int> progress = null)
        {
            var total = new ReleaseRulesResult();
            if (ActiveRuleCount() == 0)
            {
                return total;
            }

            var ids = albums.Select(a => a.Id).Distinct().ToList();
            var fresh = _albumService.ExistingAlbums(ids);
            var done = 0;
            foreach (var group in fresh.GroupBy(a => a.ArtistMetadataId))
            {
                done += group.Count();
                var artist = _artistService.GetArtistByMetadataId(group.Key);
                if (artist == null)
                {
                    progress?.Invoke(done, fresh.Count);
                    continue;
                }

                var r = Apply(artist, group, force);
                total.Checked += r.Checked;
                total.Unmanaged += r.Unmanaged;
                total.Changed += r.Changed;
                total.SkippedWithFiles += r.SkippedWithFiles;
                total.SkippedTitles.AddRange(r.SkippedTitles);
                total.Remapped += r.Remapped;
                total.NoMatch += r.NoMatch;
                total.ReplacedIds.AddRange(r.ReplacedIds);
                total.Failed += r.Failed;
                progress?.Invoke(done, fresh.Count);
            }

            return total;
        }

        public ReleaseRulesResult Apply(Artist artist, IEnumerable<Album> albums, bool force = false)
        {
            var result = new ReleaseRulesResult();
            var rules = RulesFor(artist);
            if (rules.Count == 0)
            {
                return result;
            }

            var list = albums.ToList();
            var releasesOf = list.Where(a => a.AnyReleaseOk).GroupBy(a => a.Id)
                .ToDictionary(g => g.Key, g => _releaseService.GetReleasesByAlbum(g.Key));
            var limits = PlaylistReleases.Limits(_playlists, _trackService,
                list.Where(a => a.AnyReleaseOk).Select(a => (a, artist, releasesOf[a.Id])));
            foreach (var album in list)
            {
                result.Checked++;

                // Automatically Switch Release off: the user fixed this album's release.
                if (!album.AnyReleaseOk)
                {
                    result.Unmanaged++;
                    continue;
                }

                var releases = releasesOf[album.Id];
                if (releases.Count < 2)
                {
                    continue;
                }

                var downloaded = _mediaFileService.GetFilesByAlbum(album.Id).Count;
                var selected = releases.FirstOrDefault(r => r.Monitored);
                var choice = Choose(rules, limits.Within(album.Id, releases), out var fallback, downloaded > 0 && selected != null ? selected.TrackCount : 0);
                if (fallback != null)
                {
                    result.NoMatch++;
                    _logger.Debug("Release rules: no release of {0} passes the filters, falling back ({1})", album, fallback);
                }

                if (choice.Monitored)
                {
                    continue;
                }

                // Albums with files switch only when the files can follow: the new release has every
                // file's song, so they move to its tracks (SwitchKeepingFiles). Otherwise switching would
                // leave files unmapped or on the wrong songs, so they stay.
                if (downloaded > 0)
                {
                    if (selected == null || !SwitchKeepingFiles(album, selected, choice, false, out _))
                    {
                        // Forced: the files go (recycle bin when set) and the album waits for a download
                        // of the new release (Execute searches it).
                        if (force)
                        {
                            try
                            {
                                var set = SwitchRelease(album.Id, choice.Id, true);
                                if (set != null && set.Mode == "filesRemoved")
                                {
                                    result.Changed++;
                                    result.ReplacedIds.Add(album.Id);
                                    continue;
                                }

                                if (set != null && set.Mode != "unchanged")
                                {
                                    result.Changed++;
                                    continue;
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.Error(ex, "Release rules: could not replace the files of {0} to switch to {1}", album, choice);
                                result.Failed++;
                                continue;
                            }
                        }

                        result.SkippedWithFiles++;
                        result.SkippedTitles.Add(album.Title);
                        _logger.Debug("Release rules: the files of {0} can't move to {1} (other track count or songs); not switching", album, choice);
                        continue;
                    }

                    result.Changed++;
                    result.Remapped++;
                    continue;
                }

                _logger.Debug("Release rules: {0} -> {1}", album, choice);
                _releaseService.SetMonitored(choice);
                result.Changed++;
                _eventAggregator.PublishEvent(new AlbumUpdatedEvent(_albumService.GetAlbum(album.Id)));
            }

            return result;
        }

        // Select an album's release the way Lidarr's PUT /api/v1/album does (UpdateAlbum publishes
        // AlbumEditedEvent with the new releases, which unlinks/remaps files and rescans; then the
        // releases are saved). Idempotent, so the frontend can safely resend after a reload.
        // The user's choice (release dropdowns, "Use rules pick"): let the rules manage the album when it's
        // their pick, or fix the release (Automatically Switch Release off) when not, then switch.
        public SetReleaseResult SetRelease(int albumId, int releaseId, bool removeFiles = false)
        {
            // Checked first: GetAlbum throws for a deleted album, and a 500 would make the frontend
            // keep resending the change.
            var releases = _releaseService.GetReleasesByAlbum(albumId);
            var target = releases.FirstOrDefault(r => r.Id == releaseId);
            if (target == null)
            {
                return null;
            }

            // Automatically Switch Release before the switch: when Lidarr rescans the files afterwards,
            // it identifies them by this flag (off: only the fixed release is accepted).
            var album = _albumService.GetAlbum(albumId);
            releases.ForEach(r => r.Monitored = r.Id == releaseId); // as selected after the switch (Choose's tie-break)
            var managed = IsRulesPick(album, releases, target, target);
            var flagChanged = managed.HasValue && managed.Value != album.AnyReleaseOk;
            if (flagChanged)
            {
                album.AnyReleaseOk = managed.Value;
                _albumService.UpdateMany(new List<Album> { album });
            }

            SetReleaseResult result;
            try
            {
                result = SwitchRelease(albumId, releaseId, removeFiles);
            }
            catch
            {
                if (flagChanged)
                {
                    album.AnyReleaseOk = !album.AnyReleaseOk;
                    _albumService.UpdateMany(new List<Album> { album });
                }

                throw;
            }

            if (flagChanged)
            {
                _eventAggregator.PublishEvent(new AlbumUpdatedEvent(_albumService.GetAlbum(albumId)));
                _logger.Info(album.AnyReleaseOk
                    ? "Release of {0} set to the rules' pick: the release rules manage it again (Automatically Switch Release on)"
                    : "Release of {0} chosen by hand: Automatically Switch Release turned off, so the release rules leave it on this release", album);
            }

            if (result != null)
            {
                result.Managed = album.AnyReleaseOk;
            }

            return result;
        }

        // The album list's "Auto Release" checkboxes: Lidarr's Automatically Switch Release flag, saved
        // without Lidarr's album update (which, when the flag is turned on, unlinks the album's files and
        // rescans the artist folder). Turning it on applies the rules right away.
        public SetManagedResult SetManaged(List<int> albumIds, bool managed)
        {
            var result = new SetManagedResult();
            var albums = _albumService.ExistingAlbums(albumIds).Where(a => a.AnyReleaseOk != managed).ToList();
            if (albums.Count == 0)
            {
                return result;
            }

            albums.ForEach(a => a.AnyReleaseOk = managed);
            _albumService.UpdateMany(albums);
            _logger.Info("Automatically Switch Release turned {0} for {1} album(s){2}", managed ? "on" : "off", albums.Count,
                managed ? ": the release rules manage them" : ": their release stays as it is");

            if (managed)
            {
                var applied = ApplyToAlbums(albums);
                result.Switched = applied.Changed;
                result.KeptTitles = applied.SkippedTitles;
            }

            foreach (var album in albums)
            {
                _eventAggregator.PublishEvent(new AlbumUpdatedEvent(_albumService.GetAlbum(album.Id)));
            }

            return result;
        }

        private SetReleaseResult SwitchRelease(int albumId, int releaseId, bool removeFiles)
        {
            // Check the releases first: GetAlbum throws for a deleted album, and a 500 would make the
            // frontend keep resending the change.
            var releases = _releaseService.GetReleasesByAlbum(albumId);
            if (!releases.Any(r => r.Id == releaseId))
            {
                return null;
            }

            var album = _albumService.GetAlbum(albumId);
            var current = releases.Where(r => r.Monitored).ToList();
            var target = releases.Single(r => r.Id == releaseId);
            var result = new SetReleaseResult { Files = _mediaFileService.GetFilesByAlbum(albumId).Count };

            if (current.Count == 1 && current[0].Id == releaseId)
            {
                result.Mode = "unchanged";
                return result;
            }

            // The new release has every file's song: the files move to its tracks.
            var unmatched = new List<string>();
            if (current.Count == 1 && SwitchKeepingFiles(album, current[0], target, false, out unmatched))
            {
                result.Mode = "remapped";
                return result;
            }

            // The files don't fit the new release (other track count or songs): Lidarr would identify them
            // as the old one again and switch back. On the user's confirmation, delete them (Lidarr's own
            // deletion: recycle bin when configured) and select the release, so a search can get the right one.
            if (removeFiles && result.Files > 0)
            {
                var artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
                foreach (var file in _mediaFileService.GetFilesByAlbum(albumId))
                {
                    _deleteMediaFiles.DeleteTrackFile(artist, file);
                    result.Removed++;
                }

                _releaseService.SetMonitored(target);
                _eventAggregator.PublishEvent(new AlbumUpdatedEvent(_albumService.GetAlbum(albumId)));
                _logger.Info("Release of {0} set to {1}; removed its {2} file(s) ({3}) so the release can be searched",
                    album, target, result.Removed, string.IsNullOrWhiteSpace(_configService.RecycleBin) ? "deleted" : "moved to the recycle bin");
                result.Mode = "filesRemoved";
                return result;
            }

            // Chosen by hand, same track count, some songs missing from it: the files of the other songs
            // move to its tracks, the rest become unmapped (Unmapped Files). Better than Lidarr's rescan,
            // which identifies the folder as the old release and, for a fixed release, unmaps every file.
            if (current.Count == 1 && unmatched.Count > 0 && SwitchKeepingFiles(album, current[0], target, true, out unmatched))
            {
                result.Mode = "remapped";
                result.Unmapped = unmatched;
                return result;
            }

            // Lidarr unlinks the files and rescans them, matching them to the new release by their tags.
            result.TracklistDiffers = unmatched.Count > 0;
            releases.ForEach(r => r.Monitored = r.Id == releaseId);
            album.AlbumReleases = releases;
            _ownSwitch = true;
            try
            {
                _albumService.UpdateAlbum(album);
            }
            finally
            {
                _ownSwitch = false;
            }

            _releaseService.UpdateMany(releases);
            _logger.Info("Release of {0} set to {1}", album, releases.Single(r => r.Monitored));
            result.Mode = result.Files > 0 ? "rescan" : "noFiles";
            return result;
        }

        // Album with files, new release with the same number of tracks: move each file to the track with
        // its song (TrackMatch) and select the release directly. Going through UpdateAlbum would make
        // Lidarr (AlbumEditedService) unlink the files and rescan, which is not needed here and, in an
        // artist scan, drops every file that lies outside the artist's folder.
        // unmatched: titles of the songs with a file that the new release doesn't have. Without
        // allowUnmatched nothing moves then; with it (the user's own choice) the others move, and those
        // files become unmapped. Nothing moves either when no file's song is there.
        private bool SwitchKeepingFiles(Album album, AlbumRelease current, AlbumRelease target, bool allowUnmatched, out List<string> unmatched)
        {
            unmatched = new List<string>();
            var oldTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(current.Id));
            var withFiles = oldTracks.Where(t => t.TrackFileId > 0).ToList();
            if (withFiles.Count == 0)
            {
                return false;
            }

            var newTracks = TrackMatch.Ordered(_trackService.GetTracksByRelease(target.Id));
            if (newTracks.Count != oldTracks.Count)
            {
                return false;
            }

            var map = TrackMatch.Map(oldTracks, newTracks);
            var missing = withFiles.Where(t => !map.ContainsKey(t.Id)).ToList();
            unmatched = missing.Select(t => t.Title).ToList();
            if (missing.Count == withFiles.Count || (missing.Count > 0 && !allowUnmatched))
            {
                _logger.Debug("Release of {0}: {1} lacks the songs of {2} of the {3} file(s) on {4}; the files can't all move to it",
                    album, target, missing.Count, withFiles.Count, current);
                return false;
            }

            var byId = newTracks.ToDictionary(t => t.Id);
            newTracks.ForEach(t => t.TrackFileId = 0);
            withFiles.Where(t => map.ContainsKey(t.Id)).ToList().ForEach(t => byId[map[t.Id]].TrackFileId = t.TrackFileId);
            var linked = new HashSet<int>(newTracks.Select(t => t.TrackFileId).Where(id => id > 0));
            var orphans = new HashSet<int>(missing.Select(t => t.TrackFileId).Where(id => !linked.Contains(id)));

            oldTracks.ForEach(t => t.TrackFileId = 0);
            _trackService.SetFileIds(oldTracks.Concat(newTracks).ToList());

            // Files whose song the new release doesn't have: unmapped, so they show in Unmapped Files.
            if (orphans.Count > 0)
            {
                var files = _mediaFileService.GetFilesByAlbum(album.Id).Where(f => orphans.Contains(f.Id)).ToList();
                files.ForEach(f => f.AlbumId = 0);
                _mediaFileService.Update(files);
            }

            _releaseService.SetMonitored(target);
            _eventAggregator.PublishEvent(new AlbumUpdatedEvent(_albumService.GetAlbum(album.Id)));

            _logger.Info("Release of {0} set to {1}; {2} file(s) moved to its tracks with the same songs (no rescan){3}",
                album, target, linked.Count,
                missing.Count > 0 ? $"; it lacks {string.Join(", ", unmatched)}, so {orphans.Count} file(s) are now unmapped (Unmapped Files)" : string.Empty);
            return true;
        }

        // The release whose track count a download for this album must match, or null when the
        // "Download Track Count" setting (most specific rule) is off. That's the selected release in
        // both cases: for managed albums the rules' pick (SearchReleaseGuard selects it before the
        // search), for albums with Automatically Switch Release off the fixed release, the only one
        // Lidarr imports for them.
        // artist: the album's artist when the caller has it (a search result does), else it is read.
        public AlbumRelease RequiredDownloadRelease(Album album, Artist artist = null)
        {
            if (ActiveRuleCount() == 0)
            {
                return null;
            }

            if (artist == null || artist.ArtistMetadataId != album.ArtistMetadataId)
            {
                artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
            }

            var rules = artist == null ? new List<Rule>() : RulesFor(artist);
            if (rules.Count == 0 || rules[0].DownloadTrackCount == DownloadTrackCountMode.Off)
            {
                return null;
            }

            return _releaseService.GetReleasesByAlbum(album.Id).FirstOrDefault(r => r.Monitored);
        }

        // The release the rules pick for an album without files; null when no rules apply to it.
        public AlbumRelease RulesPick(Album album)
        {
            var artist = _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
            var rules = artist == null ? new List<Rule>() : RulesFor(artist);
            var releases = rules.Count == 0 ? new List<AlbumRelease>() : _releaseService.GetReleasesByAlbum(album.Id);
            return releases.Count == 0 ? null : Choose(rules, ForPlaylists(album, artist, releases), out _, 0);
        }

        // The releases of one album the rules choose among (PlaylistReleases).
        private List<AlbumRelease> ForPlaylists(Album album, Artist artist, List<AlbumRelease> releases) =>
            PlaylistReleases.Limits(_playlists, _trackService, new[] { (album, artist, releases) }).Within(album.Id, releases);

        public int ActiveRuleCount()
        {
            return AllRules().Count;
        }

        // Enabled "Release Rules (AlbumManager)" connections, parsed (cached for a few seconds, see above).
        private List<(Rule Rule, HashSet<int> Tags)> AllRules()
        {
            lock (DefinitionsLock)
            {
                if (_rules == null || DateTime.UtcNow - _definitionsAt > TimeSpan.FromSeconds(5))
                {
                    _rules = _notificationFactory.All()
                        .Where(d => d.Implementation == nameof(ReleaseRules) && d.OnArtistAdd && d.Settings is ReleaseRulesSettings)
                        .Select(d => (Rule: Parse(d, (ReleaseRulesSettings)d.Settings), Tags: d.Tags ?? new HashSet<int>()))
                        .OrderByDescending(x => x.Rule.Tagged)
                        .ThenBy(x => x.Rule.Id)
                        .ToList();
                    _definitionsAt = DateTime.UtcNow;
                }

                return _rules;
            }
        }

        // Rule verdicts for every album the rules apply to (for the release dropdown), plus the
        // downloaded albums whose selected release disagrees with the rules: the rules switch an album
        // with files only when its files can move (FilesCanMove), so the UI flags these.
        public ReleaseCheckResult Check()
        {
            if (ActiveRuleCount() == 0)
            {
                return new ReleaseCheckResult { RecycleBin = _configService.RecycleBin ?? string.Empty };
            }

            return Check(_albumService.GetAllAlbums(), _artistService.GetAllArtists(), _releaseService.GetAllReleases().ToLookup(r => r.AlbumId),
                TrackFileCounts(_statistics.ArtistStatistics()));
        }

        // Track files per album, from Lidarr's statistics (one query for the whole library).
        public static Dictionary<int, int> TrackFileCounts(IEnumerable<ArtistStatistics> statistics)
        {
            return statistics
                .SelectMany(a => a.AlbumStatistics ?? new List<AlbumStatistics>())
                .GroupBy(a => a.AlbumId)
                .ToDictionary(g => g.Key, g => g.Sum(a => a.TrackFileCount));
        }

        public ReleaseCheckResult Check(IEnumerable<Album> albums, IEnumerable<Artist> artists, ILookup<int, AlbumRelease> releasesByAlbum, IReadOnlyDictionary<int, int> fileCounts)
        {
            var result = new ReleaseCheckResult { Rules = ActiveRuleCount(), RecycleBin = _configService.RecycleBin ?? string.Empty };
            if (result.Rules == 0)
            {
                return result;
            }

            var albumsByMetadata = albums.ToLookup(a => a.ArtistMetadataId);

            // Mismatches whose files might move to the pick (same track count): how many files lack
            // their song there is worked out at the end, with one read of the tracks for all of them.
            var sameCount = new List<(ReleaseMismatch Mismatch, AlbumRelease From, AlbumRelease To)>();
            var ruled = artists.Where(a => RulesFor(a).Count > 0).ToList();
            var limits = PlaylistReleases.Limits(_playlists, _trackService,
                ruled.SelectMany(a => albumsByMetadata[a.ArtistMetadataId].Select(album => (album, a, releasesByAlbum[album.Id].ToList()))));
            foreach (var artist in ruled)
            {
                var rules = RulesFor(artist);
                foreach (var album in albumsByMetadata[artist.ArtistMetadataId])
                {
                    var releases = releasesByAlbum[album.Id].ToList();
                    if (releases.Count == 0)
                    {
                        continue;
                    }

                    fileCounts.TryGetValue(album.Id, out var downloaded);
                    var current = releases.FirstOrDefault(r => r.Monitored);
                    var keep = downloaded > 0 && current != null ? current.TrackCount : 0;

                    // Each release's filters once, for the pick and for the verdict.
                    var candidates = Evaluate(rules, releases);
                    var among = limits.Within(album.Id, releases).Select(r => r.Id).ToHashSet();
                    var best = Choose(rules, candidates.Where(c => among.Contains(c.Release.Id)).ToList(), out var fallback, keep);
                    var passing = candidates.Where(c => c.Required && c.Ignored).Select(c => c.Release.Id).ToHashSet();
                    result.Albums[album.Id] = new AlbumRuleVerdict
                    {
                        PreferredReleaseId = best?.Id ?? 0,
                        FailingReleaseIds = releases.Where(r => !passing.Contains(r.Id)).Select(r => r.Id).ToList(),
                        FilesTrackCount = keep,
                        Fallback = fallback
                    };

                    // Only managed albums with files can be "wrong": a fixed release (Automatically
                    // Switch Release off) is what the user wants.
                    if (current == null || downloaded == 0 || !album.AnyReleaseOk)
                    {
                        continue;
                    }

                    // With no matching release, the fallback pick is what the rules want;
                    // only flag the album when it was downloaded as a different release.
                    string reason = null;
                    if (fallback != null)
                    {
                        reason = best.Id != current.Id ? "noMatch" : null;
                    }
                    else if (!passing.Contains(current.Id))
                    {
                        reason = "excluded";
                    }
                    else if (best.Id != current.Id)
                    {
                        reason = "preferred";
                    }

                    if (reason != null)
                    {
                        // Files can't move to a release with another track count (nor without a pick).
                        var mismatch = new ReleaseMismatch
                        {
                            AlbumId = album.Id,
                            CurrentReleaseId = current.Id,
                            PreferredReleaseId = best?.Id ?? 0,
                            Reason = reason,
                            FilesCanMove = best != null && best.Id == current.Id
                        };
                        result.Mismatches.Add(mismatch);
                        if (best != null && best.Id != current.Id && best.TrackCount == current.TrackCount)
                        {
                            sameCount.Add((mismatch, current, best));
                        }
                    }
                }
            }

            CountFilesWithoutSong(sameCount);
            return result;
        }

        // For each mismatch: how many of the files on `From` have no song in `To` (none: they can all
        // move there, see SwitchKeepingFiles). Left as "can't move" when the releases' tracks differ in number.
        private void CountFilesWithoutSong(List<(ReleaseMismatch Mismatch, AlbumRelease From, AlbumRelease To)> mismatches)
        {
            if (mismatches.Count == 0)
            {
                return;
            }

            var ids = mismatches.SelectMany(m => new[] { m.From.Id, m.To.Id }).Distinct().ToList();
            var byRelease = new Dictionary<int, List<Track>>();
            foreach (var chunk in ids.Chunk(500))
            {
                foreach (var t in _trackService.GetTracksByReleases(chunk.ToList()))
                {
                    if (!byRelease.TryGetValue(t.AlbumReleaseId, out var list))
                    {
                        byRelease[t.AlbumReleaseId] = list = new List<Track>();
                    }

                    list.Add(t);
                }
            }

            foreach (var (mismatch, from, to) in mismatches)
            {
                var fromTracks = TrackMatch.Ordered(byRelease.GetValueOrDefault(from.Id) ?? new List<Track>());
                var toTracks = TrackMatch.Ordered(byRelease.GetValueOrDefault(to.Id) ?? new List<Track>());
                if (fromTracks.Count != toTracks.Count)
                {
                    continue;
                }

                var map = TrackMatch.Map(fromTracks, toTracks);
                var unmatched = fromTracks.Count(t => t.TrackFileId > 0 && !map.ContainsKey(t.Id));
                mismatch.FilesCanMove = unmatched == 0;
                mismatch.FilesUnmatched = unmatched;
            }
        }

        // ------------------------------------------------------------------ rule evaluation

        private static bool PassesRequired(List<Rule> rules, List<string> fields)
        {
            return rules.All(rule => rule.Required.Count == 0 || rule.Required.Any(t => Matches(t, fields)));
        }

        private static bool PassesIgnored(List<Rule> rules, List<string> fields)
        {
            return !rules.Any(rule => rule.Ignored.Any(t => Matches(t, fields)));
        }

        private class Rule
        {
            public int Id;
            public bool Tagged;
            public List<string> Required;
            public List<string> Ignored;
            public List<KeyValuePair<string, int>> Preferred;
            public TrackCountPreference TrackCount;
            public int TrackCountScore;
            public bool PreferLatin;
            public int LatinScore;
            public DownloadTrackCountMode DownloadTrackCount;
        }

        // Rules apply like Lidarr's release profiles: untagged rules apply to every artist,
        // tagged ones to artists sharing a tag; all applicable rules are combined (tagged first).
        private List<Rule> RulesFor(Artist artist)
        {
            var tags = artist.Tags ?? new HashSet<int>();
            return AllRules().Where(x => x.Tags.Count == 0 || x.Tags.Overlaps(tags)).Select(x => x.Rule).ToList();
        }

        private static Rule Parse(NotificationDefinition d, ReleaseRulesSettings s)
        {
            return new Rule
            {
                Id = d.Id,
                Tagged = d.Tags != null && d.Tags.Count > 0,
                Required = Clean(s.Required),
                Ignored = Clean(s.Ignored),
                Preferred = (s.Preferred ?? Enumerable.Empty<KeyValuePair<string, string>>())
                    .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && int.TryParse(kv.Value, out _))
                    .Select(kv => new KeyValuePair<string, int>(kv.Key.Trim(), int.Parse(kv.Value)))
                    .ToList(),
                TrackCount = (TrackCountPreference)s.TrackCount,
                TrackCountScore = s.TrackCountScore,
                PreferLatin = s.PreferLatin,
                LatinScore = s.LatinScore,
                DownloadTrackCount = (DownloadTrackCountMode)s.DownloadTrackCount
            };
        }

        private static List<string> Clean(IEnumerable<string> terms)
        {
            return (terms ?? Enumerable.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();
        }

        // How a release is picked. One ladder, used with and without a filter match:
        //  1. Filters. Releases passing Must Contain and Must Not Contain. If none pass, the releases
        //     passing Must Not Contain only (fallback "mustContain"); if none, all of them ("all").
        //     In a fallback, Track Count counts as Most common (the standard edition).
        //  2. Score: Preferred terms + Track Count Score + Latin Score, summed over all rules.
        //  3. Downloaded files: if the album has files, releases with as many tracks as the release
        //     they're on (the files can move to those when the songs match, see TrackMatch).
        //  4. Latin-script title, if any rule has Prefer Latin Script.
        //  5. Track Count preference of the most specific rule (tagged before untagged).
        //  6. Official status.
        //  7. The currently selected release (no change without a reason), then the earliest
        //     release date (usually the original edition), then the lowest id.
        private static AlbumRelease Choose(List<Rule> rules, List<AlbumRelease> releases, out string fallback, int filesTrackCount)
        {
            return Choose(rules, Evaluate(rules, releases), out fallback, filesTrackCount);
        }

        // Each release with its fields and whether it passes Must Contain / Must Not Contain.
        private static List<Candidate> Evaluate(List<Rule> rules, List<AlbumRelease> releases)
        {
            return releases.Select(r =>
            {
                var fields = Fields(r);
                return new Candidate
                {
                    Release = r,
                    Fields = fields,
                    Required = PassesRequired(rules, fields),
                    Ignored = PassesIgnored(rules, fields),
                    Latin = TrackMatch.IsLatin(r.Title)
                };
            }).ToList();
        }

        private static AlbumRelease Choose(List<Rule> rules, List<Candidate> all, out string fallback, int filesTrackCount)
        {
            fallback = null;
            if (all.Count == 0)
            {
                return null;
            }

            var releases = all.Select(c => c.Release).ToList();
            var pool = all.Where(c => c.Required && c.Ignored).ToList();
            if (pool.Count == 0)
            {
                pool = all.Where(c => c.Ignored).ToList();
                fallback = pool.Count > 0 ? "mustContain" : "all";
                if (pool.Count == 0)
                {
                    pool = all;
                }
            }

            var inFallback = fallback != null;
            TrackCountPreference PrefOf(Rule rule) => inFallback ? TrackCountPreference.MostCommon : rule.TrackCount;

            // The track count each preference stands for among the candidates. "Most common" is
            // taken over all of the album's releases (filters shouldn't redefine the standard
            // edition); if no candidate has it, the closest count wins.
            var common = MostCommonTrackCount(releases);
            var counts = pool.Select(c => c.Release.TrackCount).Distinct().ToList();
            var target = new Dictionary<TrackCountPreference, int>
            {
                [TrackCountPreference.MostTracks] = counts.Max(),
                [TrackCountPreference.FewestTracks] = counts.Min(),
                [TrackCountPreference.MostCommon] = counts.OrderBy(n => Math.Abs(n - common)).ThenBy(n => n).First()
            };

            foreach (var c in pool)
            {
                c.Score = rules.Sum(rule =>
                    rule.Preferred.Where(p => Matches(p.Key, c.Fields)).Sum(p => p.Value) +
                    (c.Release.TrackCount == target[PrefOf(rule)] ? rule.TrackCountScore : 0) +
                    (rule.PreferLatin && c.Latin ? rule.LatinScore : 0));
            }

            var preferLatin = rules.Any(rule => rule.PreferLatin);
            var countTarget = target[PrefOf(rules[0])];

            return pool
                .OrderByDescending(c => c.Score)
                .ThenByDescending(c => filesTrackCount > 0 && c.Release.TrackCount == filesTrackCount)
                .ThenByDescending(c => preferLatin && c.Latin)
                .ThenBy(c => Math.Abs(c.Release.TrackCount - countTarget))
                .ThenByDescending(c => string.Equals(c.Release.Status, "Official", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(c => c.Release.Monitored)
                .ThenBy(c => c.Release.ReleaseDate ?? DateTime.MaxValue)
                .ThenBy(c => c.Release.Id)
                .First().Release;
        }

        // The track count most of the album's releases share; when several counts are shared by
        // equally many releases, the fewest tracks (a deluxe edition usually adds tracks).
        private static int MostCommonTrackCount(List<AlbumRelease> releases)
        {
            return releases.GroupBy(r => r.TrackCount)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .First().Key;
        }

        private class Candidate
        {
            public AlbumRelease Release;
            public List<string> Fields;
            public bool Required;
            public bool Ignored;
            public bool Latin;
            public int Score;
        }

        private static List<string> Fields(AlbumRelease r)
        {
            var fields = new List<string>();
            void Add(string s)
            {
                if (!string.IsNullOrWhiteSpace(s))
                {
                    fields.Add(s);
                }
            }

            Add(r.Title);
            Add(r.Disambiguation);
            Add(r.Status);
            (r.Country ?? new List<string>()).ForEach(Add);
            (r.Label ?? new List<string>()).ForEach(Add);

            var media = r.Media ?? new List<Medium>();
            media.ForEach(m => Add(m.Format));
            Add(string.Join(", ", media.OrderBy(m => m.Number).GroupBy(m => m.Format)
                .Select(g => g.Count() > 1 ? g.Count() + "x" + g.Key : g.Key)));

            return fields;
        }

        private static bool Matches(string term, List<string> fields)
        {
            return RuleTerm.Matches(term, fields);
        }
    }
}
