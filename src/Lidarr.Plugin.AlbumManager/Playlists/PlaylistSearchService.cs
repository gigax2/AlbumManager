using Lidarr.Plugin.AlbumManager.Rules;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Instrumentation.Extensions;
using NzbDrone.Core.Download;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Lifecycle;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Manual;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RemotePathMappings;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Playlists page → Search / Search Missing: downloads the songs that are Missing (album in Lidarr,
    // track without a file).
    public class SearchPlaylistSongsCommand : Command
    {
        // Empty: all playlists (Wanted → Playlist Songs).
        public string PlaylistId { get; set; }

        // Spotify ids of the songs; empty: every Missing song of the playlist.
        public List<string> TrackIds { get; set; } = new List<string>();

        public override bool SendUpdatesToClient => true;
    }

    // Each song on its own from slskd (the address and key of Lidarr's slskd download client): search
    // "artist title", take the best file of the same song (title, about the same length, no remix or live
    // version the title doesn't name, a quality the artist's profile allows), download it and import it
    // into exactly that track (Manual Import). A failed download tries the next file. Songs slskd doesn't
    // have, or without an slskd client: Lidarr's search for the whole album (all indexers). When such an
    // album comes in and is playlist-only (added for playlists, not monitored), the files of the tracks
    // no playlist wants are deleted again (to Lidarr's recycle bin if set).
    // A download's file is kept with the song's state, so a run cut off by a restart is picked up again
    // at the next start (the file slskd may have finished meanwhile is imported, not fetched again).
    public class PlaylistSearchService : IExecute<SearchPlaylistSongsCommand>,
                                         IHandle<AlbumImportedEvent>,
                                         IHandle<ApplicationStartedEvent>
    {
        private const int SearchSeconds = 15;
        private const int CandidatesPerSong = 3;
        private const int MaxLengthDifferenceSeconds = 10;

        // A download that makes no progress for this long is given up (the next file is tried).
        private static readonly TimeSpan Stalled = TimeSpan.FromMinutes(10);

        private static readonly HashSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".flac", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".wav", ".aiff", ".alac", ".wma", ".ape", ".wv"
        };


        private static readonly object Running = new object();

        // Search runs started and not finished (one runs, others wait for it).
        private static int _runs;

        public static bool SearchRunning => Volatile.Read(ref _runs) > 0;

        private readonly IPlaylistStore _store;
        private readonly IDownloadClientRepository _downloadClients;
        private readonly IRemotePathMappingService _remotePathMappings;
        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly ITrackService _trackService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IDeleteMediaFiles _deleteMediaFiles;
        private readonly IQualityProfileService _qualityProfiles;
        private readonly IManualImportService _manualImport;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public PlaylistSearchService(IPlaylistStore store,
                                     IDownloadClientRepository downloadClients,
                                     IRemotePathMappingService remotePathMappings,
                                     IArtistService artistService,
                                     IAlbumService albumService,
                                     ITrackService trackService,
                                     IMediaFileService mediaFileService,
                                     IDeleteMediaFiles deleteMediaFiles,
                                     IQualityProfileService qualityProfiles,
                                     IManualImportService manualImport,
                                     IManageCommandQueue commandQueue,
                                     Logger logger)
        {
            _store = store;
            _downloadClients = downloadClients;
            _remotePathMappings = remotePathMappings;
            _artistService = artistService;
            _albumService = albumService;
            _trackService = trackService;
            _mediaFileService = mediaFileService;
            _deleteMediaFiles = deleteMediaFiles;
            _qualityProfiles = qualityProfiles;
            _manualImport = manualImport;
            _commandQueue = commandQueue;
            _logger = logger;
        }

        public static bool CanSearch(PlaylistEntry t) => t.Status == EntryStatus.Missing && t.TrackId > 0;

        public void Execute(SearchPlaylistSongsCommand message)
        {
            var wanted = (message.TrackIds ?? new List<string>()).ToHashSet();
            var songs = _store.Read(d => d.Playlists.Where(p => string.IsNullOrEmpty(message.PlaylistId) || p.SpotifyId == message.PlaylistId).SelectMany(p => p.Tracks)
                .Where(t => CanSearch(t) && (wanted.Count == 0 || wanted.Contains(t.SpotifyId)))
                .GroupBy(t => t.TrackId).Select(g => g.First())
                .Select(t => new PlaylistEntry
                {
                    SpotifyId = t.SpotifyId,
                    Title = t.Title,
                    Artists = t.Artists,
                    AlbumArtist = t.AlbumArtist,
                    DurationMs = t.DurationMs,
                    ArtistId = t.ArtistId,
                    AlbumId = t.AlbumId,
                    TrackId = t.TrackId
                }).ToList());
            if (songs.Count == 0)
            {
                _logger.ProgressInfo("Playlists: no missing songs to search");
                return;
            }

            // Songs whose download was under way (a run cut off, or searched again): that file is followed
            // first. The others wait for their search.
            var ids = songs.Select(s => s.SpotifyId).Where(id => id != null).ToHashSet();
            var resume = _store.Update(d =>
            {
                var files = new Dictionary<string, Candidate>();
                foreach (var id in ids)
                {
                    if (d.Searches.TryGetValue(id, out var s) && s.File != null && s.User != null &&
                        (s.State == SearchState.Downloading || s.State == SearchState.Importing))
                    {
                        files[id] = new Candidate { Username = s.User, Filename = s.File, Size = s.Size };
                    }
                    else
                    {
                        d.Searches[id] = new SongSearch { State = SearchState.Queued, Text = "Waiting to be searched", At = DateTime.UtcNow };
                    }
                }

                return (files, true);
            });

            // One search run at a time: Soulseek bans clients that search too much at once.
            Interlocked.Increment(ref _runs);
            try
            {
                lock (Running)
                {
                    Run(songs, resume);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _runs);
            }
        }

        // At start: the songs a run left under way (Lidarr stopped meanwhile) are taken up again.
        public void Handle(ApplicationStartedEvent message)
        {
            try
            {
                var since = DateTime.UtcNow - TimeSpan.FromDays(1);
                var ids = _store.Read(d => d.Playlists.SelectMany(p => p.Tracks)
                    .Where(t => CanSearch(t) && t.SpotifyId != null && d.Searches.TryGetValue(t.SpotifyId, out var s) && s.At > since &&
                                (s.State == SearchState.Queued || s.State == SearchState.Searching ||
                                 s.State == SearchState.Downloading || s.State == SearchState.Importing))
                    .Select(t => t.SpotifyId).Distinct().ToList());
                if (ids.Count > 0)
                {
                    _logger.Info("Playlists: taking up the search of {0} songs left under way", ids.Count);
                    _commandQueue.Push(new SearchPlaylistSongsCommand { PlaylistId = string.Empty, TrackIds = ids });
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: taking up the songs left under way failed");
            }
        }

        private void Run(List<PlaylistEntry> songs, Dictionary<string, Candidate> resume)
        {
            var slskd = Slskd();
            string downloads = null;
            if (slskd != null)
            {
                try
                {
                    downloads = slskd.DownloadsDirectory();
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Playlists: slskd can't be reached; searching whole albums instead");
                    slskd = null;
                }
            }

            var pending = new List<Download>();
            var albumSearches = new HashSet<int>();
            var retryAlbums = new HashSet<int>();
            var done = 0;
            foreach (var song in songs)
            {
                // The downloads so far are followed (and imported) between the searches, not only after the last.
                Poll(slskd, downloads, pending, retryAlbums);
                _logger.ProgressInfo($"Playlists: searching {++done} of {songs.Count}: {song.Title}");
                Track track;
                try
                {
                    track = _trackService.GetTrack(song.TrackId);
                }
                catch (Exception)
                {
                    SetState(song.SpotifyId, SearchState.Failed, "The track is no longer in Lidarr");
                    continue;
                }

                if (track.TrackFileId > 0)
                {
                    SetState(song.SpotifyId, SearchState.Imported, "Imported");
                    continue;
                }

                if (!PlaylistResolver.SameSong(song, track))
                {
                    SetState(song.SpotifyId, SearchState.Failed, $"Lidarr's track \"{track.Title}\" isn't this song");
                    continue;
                }

                if (slskd != null && song.SpotifyId != null && resume.TryGetValue(song.SpotifyId, out var file))
                {
                    // Already asked of slskd: followed from there; a search only if that file fails.
                    _logger.Info("Playlists: following the download of \"{0}\" from {1} again", song.Title, file.Username);
                    pending.Add(new Download
                    {
                        Song = song, Track = track, Candidates = new List<Candidate> { file }, Next = 1, Current = file,
                        ProgressAt = DateTime.UtcNow, Percent = -1, SearchLater = true
                    });
                    continue;
                }

                List<Candidate> candidates = null;
                if (slskd != null)
                {
                    SetState(song.SpotifyId, SearchState.Searching, "Searching slskd");
                    try
                    {
                        candidates = Candidates(slskd, song, track);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn(ex, "Playlists: slskd search for \"{0}\" failed", song.Title);
                    }
                }

                if (candidates == null || candidates.Count == 0)
                {
                    albumSearches.Add(song.AlbumId);
                    SetState(song.SpotifyId, SearchState.AlbumSearch,
                        slskd == null ? "No slskd download client: searching the whole album" : "Not on slskd: searching the whole album");
                    continue;
                }

                var download = new Download { Song = song, Track = track, Candidates = candidates };
                if (Start(slskd, download))
                {
                    pending.Add(download);
                }
                else
                {
                    albumSearches.Add(song.AlbumId);
                }
            }

            if (albumSearches.Count > 0)
            {
                // Manual: Lidarr searches an unmonitored album only when the user asks for it.
                _commandQueue.Push(new AlbumSearchCommand(albumSearches.ToList()), CommandPriority.Normal, CommandTrigger.Manual);
            }

            Wait(slskd, downloads, pending, albumSearches, retryAlbums);

            var imported = pending.Count(p => p.Imported);
            _logger.ProgressInfo($"Playlists: {imported} of {songs.Count} songs downloaded from slskd" +
                                 (albumSearches.Count > 0 ? $"; whole-album search for {albumSearches.Count} album{(albumSearches.Count == 1 ? "" : "s")}" : ""));
        }

        // The slskd download client (Tubifarry) Lidarr has, as an API client.
        private SlskdClient Slskd()
        {
            foreach (var client in _downloadClients.All().Where(c => c.Enable && c.Implementation == "SlskdClient"))
            {
                var settings = client.Settings;
                var type = settings?.GetType();
                var baseUrl = type?.GetProperty("BaseUrl")?.GetValue(settings) as string;
                var apiKey = type?.GetProperty("ApiKey")?.GetValue(settings) as string;
                if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrWhiteSpace(apiKey))
                {
                    return new SlskdClient(baseUrl, apiKey);
                }
            }

            return null;
        }

        // ------------------------------------------------------------ choosing a file

        private List<Candidate> Candidates(SlskdClient slskd, PlaylistEntry song, Track track)
        {
            var artist = _artistService.GetArtist(song.ArtistId);
            var profile = _qualityProfiles.Get(artist.QualityProfileId);
            var allowed = Allowed(profile);

            var title = Words(Bare(song.Title));
            var artistName = song.Artists?.FirstOrDefault() ?? song.AlbumArtist ?? artist.Name;
            var artistWords = Words(artistName);
            var seconds = (track.Duration > 0 ? track.Duration : song.DurationMs) / 1000;
            var query = string.Join(" ", artistWords.Concat(title));
            var versions = PlaylistResolver.VersionsOf(song.Title);

            var result = new List<Candidate>();
            foreach (var response in slskd.Search(query, SearchSeconds))
            {
                foreach (var file in response.Files ?? new List<SlskdFile>())
                {
                    if (file.IsLocked || !AudioExtensions.Contains(Path.GetExtension(file.Filename) ?? string.Empty))
                    {
                        continue;
                    }

                    var name = Path.GetFileNameWithoutExtension(file.Filename.Replace('\\', '/').Split('/').Last());
                    var nameWords = TrackMatch.AllWords(name);
                    var pathWords = Words(file.Filename).ToHashSet();
                    if (!title.All(nameWords.Contains) || !artistWords.All(pathWords.Contains) ||
                        !PlaylistResolver.VersionsOf(name).SetEquals(versions))
                    {
                        continue;
                    }

                    if (file.Length > 0 && seconds > 0 && Math.Abs(file.Length.Value - seconds) > MaxLengthDifferenceSeconds)
                    {
                        continue;
                    }

                    var quality = QualityParser.ParseQuality(file.Filename, null, file.BitRate ?? 0, file.BitDepth ?? 0);
                    var rank = allowed.IndexOf(quality.Quality.Id);
                    if (rank < 0)
                    {
                        continue;
                    }

                    result.Add(new Candidate
                    {
                        Username = response.Username,
                        Filename = file.Filename,
                        Size = file.Size,
                        Rank = rank,
                        HasLength = file.Length > 0,
                        FreeSlot = response.HasFreeUploadSlot,
                        Queue = response.QueueLength,
                        Speed = response.UploadSpeed
                    });
                }
            }

            // The best quality the profile allows (its last items are its best), known length, then the
            // users who can send it now.
            return result.OrderByDescending(c => c.Rank)
                .ThenByDescending(c => c.HasLength)
                .ThenByDescending(c => c.FreeSlot)
                .ThenBy(c => c.Queue)
                .ThenByDescending(c => c.Speed)
                .GroupBy(c => c.Username).Select(g => g.First()) // other users for the retries
                .Take(CandidatesPerSong)
                .ToList();
        }

        // Quality ids the profile allows, worst first.
        private static List<int> Allowed(QualityProfile profile)
        {
            var ids = new List<int>();
            foreach (var item in profile.Items.Where(i => i.Allowed))
            {
                if (item.Quality != null)
                {
                    ids.Add(item.Quality.Id);
                }
                else
                {
                    ids.AddRange((item.Items ?? new List<QualityProfileQualityItem>()).Where(i => i.Quality != null).Select(i => i.Quality.Id));
                }
            }

            return ids;
        }

        // The title without what Spotify adds that file names rarely have: "(feat. …)", "- 2011 Remaster".
        private static string Bare(string title)
        {
            var t = System.Text.RegularExpressions.Regex.Replace(title ?? string.Empty, @"\s*[\(\[](feat|ft|with)\.?\s[^\)\]]*[\)\]]", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return System.Text.RegularExpressions.Regex.Replace(t, @"\s+-\s+(\d{4}\s+)?(remaster(ed)?|radio edit|single version|original mix).*$", string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static List<string> Words(string text) => TrackMatch.Words(text);

        // ------------------------------------------------------------ downloading

        // lastFailure: why the previous file didn't do, for the state when no file is left.
        private bool Start(SlskdClient slskd, Download download, string lastFailure = null)
        {
            while (download.Next < download.Candidates.Count || download.SearchLater)
            {
                if (download.Next >= download.Candidates.Count)
                {
                    // A download taken up after a restart failed: now the search it skipped.
                    download.SearchLater = false;
                    SetState(download.Song.SpotifyId, SearchState.Searching, "Searching slskd");
                    try
                    {
                        download.Candidates.AddRange(Candidates(slskd, download.Song, download.Track)
                            .Where(x => !download.Candidates.Any(y => y.Username == x.Username && y.Filename == x.Filename)));
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn(ex, "Playlists: slskd search for \"{0}\" failed", download.Song.Title);
                    }

                    continue;
                }

                var c = download.Candidates[download.Next++];
                try
                {
                    slskd.Enqueue(c.Username, c.Filename, c.Size);
                    download.Current = c;
                    download.ProgressAt = DateTime.UtcNow;
                    download.Percent = -1;
                    SetState(download, SearchState.Downloading, $"Queued at {c.Username}");
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: {0} refused {1}", c.Username, c.Filename);
                }
            }

            download.Current = null;
            SetState(download.Song.SpotifyId, SearchState.AlbumSearch, lastFailure != null
                ? $"{lastFailure}; no other file on slskd: searching the whole album"
                : "No slskd user could send it: searching the whole album");
            return false;
        }

        // Follows the downloads; each finished one is imported, a failed or stalled one tries the next file.
        private void Wait(SlskdClient slskd, string downloads, List<Download> pending, HashSet<int> albumSearches, HashSet<int> retryAlbums)
        {
            while (pending.Any(p => p.Current != null && !p.Imported))
            {
                Thread.Sleep(5000);
                Poll(slskd, downloads, pending, retryAlbums);
            }

            retryAlbums.ExceptWith(albumSearches);
            if (retryAlbums.Count > 0)
            {
                _commandQueue.Push(new AlbumSearchCommand(retryAlbums.ToList()), CommandPriority.Normal, CommandTrigger.Manual);
                albumSearches.UnionWith(retryAlbums);
            }
        }

        // One look at each running download: progress, import when done, the next file when it failed.
        private void Poll(SlskdClient slskd, string downloads, List<Download> pending, HashSet<int> retryAlbums)
        {
            foreach (var d in pending.Where(p => p.Current != null && !p.Imported).ToList())
            {
                if (d.ImportCommandId > 0)
                {
                    CheckImport(slskd, d, retryAlbums);
                    continue;
                }

                SlskdTransfer transfer = null;
                try
                {
                    transfer = slskd.Transfer(d.Current.Username, d.Current.Filename);
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: slskd transfer state");
                }

                if (transfer != null && transfer.Done && transfer.Succeeded)
                {
                    var (result, why) = Import(slskd, downloads, d);
                    if (result == ImportStart.Stop)
                    {
                        // Another file wouldn't help (Lidarr can't see slskd's downloads): the reason stays shown.
                        d.Current = null;
                    }
                    else if (result == ImportStart.Retry && !Start(slskd, d, why))
                    {
                        retryAlbums.Add(d.Song.AlbumId);
                    }

                    continue;
                }

                var failed = transfer != null && transfer.Done;
                if (transfer != null && (int)transfer.PercentComplete != d.Percent)
                {
                    d.Percent = (int)transfer.PercentComplete;
                    d.ProgressAt = DateTime.UtcNow;
                    SetState(d, SearchState.Downloading,
                        transfer.State == "InProgress" ? $"Downloading ({d.Percent}%)" : $"{transfer.State} at {d.Current.Username}");
                }

                if (failed || DateTime.UtcNow - d.ProgressAt > Stalled)
                {
                    _logger.Info("Playlists: download of \"{0}\" from {1} {2}; trying the next file", d.Song.Title, d.Current.Username,
                        failed ? transfer.State : "made no progress");
                    if (!Start(slskd, d, failed ? $"The download from {d.Current.Username} failed" : $"The download from {d.Current.Username} made no progress"))
                    {
                        retryAlbums.Add(d.Song.AlbumId);
                    }
                }
            }
        }

        // After a finished download: Queued (Lidarr's Manual Import was asked; CheckImport follows it),
        // Retry (another file may do), Stop (no file would: the song's state says why).
        private enum ImportStart
        {
            Queued,
            Retry,
            Stop
        }

        // A queued import that hasn't finished in this time counts as failed.
        private static readonly TimeSpan ImportTimeout = TimeSpan.FromMinutes(30);

        // slskd saves a download as <downloads>/<the remote file's folder>/<file name>.
        private (ImportStart Result, string Why) Import(SlskdClient slskd, string downloads, Download d)
        {
            var parts = d.Current.Filename.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var remote = downloads.TrimEnd('/') + "/" + (parts.Length > 1 ? parts[^2] + "/" : string.Empty) + parts[^1];
            var local = _remotePathMappings.RemapRemoteToLocal(slskd.Host, new OsPath(remote)).FullPath;
            for (var i = 0; i < 6 && !File.Exists(local); i++)
            {
                Thread.Sleep(2000);
            }

            if (!File.Exists(local))
            {
                _logger.Warn("Playlists: downloaded \"{0}\", but {1} isn't there (a remote path mapping for slskd's {2}?)", d.Song.Title, local, downloads);
                SetState(d.Song.SpotifyId, SearchState.Failed, $"Downloaded, but Lidarr can't see {local}: check the remote path mapping for slskd");
                return (ImportStart.Stop, null);
            }

            if (!PlaylistResolver.SameSong(d.Song, d.Track))
            {
                SetState(d.Song.SpotifyId, SearchState.Failed, $"Lidarr's track \"{d.Track.Title}\" isn't this song; not imported");
                return (ImportStart.Stop, null);
            }

            try
            {
                SetState(d, SearchState.Importing, "Importing");
                var album = _albumService.GetAlbum(d.Song.AlbumId);
                var quality = _manualImport.GetMediaFiles(local, null, null, FilterFilesType.None, false).FirstOrDefault()?.Quality
                              ?? QualityParser.ParseQuality(local, null, 0);
                var command = _commandQueue.Push(new ManualImportCommand
                {
                    ImportMode = ImportMode.Move,
                    ReplaceExistingFiles = false,
                    Files = new List<ManualImportFile>
                    {
                        new ManualImportFile
                        {
                            Path = local,
                            ArtistId = d.Song.ArtistId,
                            AlbumId = album.Id,
                            AlbumReleaseId = d.Track.AlbumReleaseId,
                            TrackIds = new List<int> { d.Track.Id },
                            Quality = quality,
                            DisableReleaseSwitching = !album.AnyReleaseOk
                        }
                    }
                });
                _logger.Info("Playlists: \"{0}\" downloaded from {1}, importing {2}", d.Song.Title, d.Current.Username, local);
                SetState(d, SearchState.Importing, $"Importing (from {d.Current.Username})");
                d.ImportCommandId = command.Id;
                d.ImportPath = local;
                d.ImportAt = DateTime.UtcNow;
                return (ImportStart.Queued, null);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: importing {0} failed", local);
                return (ImportStart.Retry, "Import failed: " + ex.Message);
            }
        }

        // A queued Manual Import: done when the track has a file. Lidarr may reject the file (logged,
        // the command still completes) or fail: then the next file is tried.
        private void CheckImport(SlskdClient slskd, Download d, HashSet<int> retryAlbums)
        {
            CommandModel command = null;
            try
            {
                command = _commandQueue.Get(d.ImportCommandId);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "Playlists: import command {0}", d.ImportCommandId);
            }

            var running = command != null && (command.Status == CommandStatus.Queued || command.Status == CommandStatus.Started);
            var late = DateTime.UtcNow - d.ImportAt > ImportTimeout;
            if (running && !late)
            {
                return;
            }

            d.ImportCommandId = 0;
            Track track = null;
            try
            {
                track = _trackService.GetTrack(d.Track.Id);
            }
            catch (Exception)
            {
                // Gone from Lidarr: not imported.
            }

            if (track != null && track.TrackFileId > 0)
            {
                d.Imported = true;
                SetState(d.Song.SpotifyId, SearchState.Imported, $"Imported (from {d.Current.Username})");
                return;
            }

            var why = running ? "Lidarr's import didn't finish in time"
                : command?.Status == CommandStatus.Failed ? "Lidarr's import failed: " + (command.Message ?? command.Exception ?? "see System → Logs")
                : "Lidarr didn't import the file (System → Logs says why)";
            _logger.Warn("Playlists: \"{0}\" from {1} wasn't imported ({2}); trying the next file. The download stays at {3}",
                d.Song.Title, d.Current.Username, why, d.ImportPath);
            if (!Start(slskd, d, why))
            {
                retryAlbums.Add(d.Song.AlbumId);
            }
        }

        // The state of a song being downloaded, with its file (taken up again after a restart).
        private void SetState(Download d, string state, string text)
        {
            if (d.Song.SpotifyId == null)
            {
                return;
            }

            var c = d.Current;
            _store.Update(data =>
            {
                data.Searches[d.Song.SpotifyId] = new SongSearch
                {
                    State = state, Text = text, At = DateTime.UtcNow, User = c?.Username, File = c?.Filename, Size = c?.Size ?? 0
                };
                return (true, true);
            });
        }

        private void SetState(string spotifyId, string state, string text)
        {
            if (spotifyId == null)
            {
                return;
            }

            _store.Update(d =>
            {
                d.Searches[spotifyId] = new SongSearch { State = state, Text = text, At = DateTime.UtcNow };
                return (true, true);
            });
        }

        // ------------------------------------------------------------ whole-album downloads

        // A playlist-only album (added for playlists, not monitored) that came in whole: only its
        // playlist songs stay.
        public void Handle(AlbumImportedEvent message)
        {
            try
            {
                var album = message.Album;
                if (album == null || album.Monitored)
                {
                    return;
                }

                var songs = _store.Read(d => d.AddedAlbums.Contains(album.ForeignAlbumId, StringComparer.OrdinalIgnoreCase)
                    ? d.Playlists.SelectMany(p => p.Tracks)
                        .Where(t => t.AlbumId == album.Id || string.Equals(t.AlbumMbid, album.ForeignAlbumId, StringComparison.OrdinalIgnoreCase))
                        .Select(t => new PlaylistEntry { Title = t.Title, DurationMs = t.DurationMs, TrackId = t.TrackId })
                        .ToList()
                    : null);
                if (songs == null || songs.Count == 0)
                {
                    return;
                }

                var keep = songs.Where(s => s.TrackId > 0).Select(s => s.TrackId).ToHashSet();
                var tracks = _trackService.GetTracksByAlbum(album.Id).Where(t => t.TrackFileId > 0).ToList();
                var drop = tracks.Where(t => !keep.Contains(t.Id) && !songs.Any(s => PlaylistResolver.SameSong(s, t)))
                    .Select(t => t.TrackFileId).Distinct().ToList();

                // A file holding a wanted track too (one file for several tracks) stays.
                var wantedFiles = tracks.Where(t => keep.Contains(t.Id) || songs.Any(s => PlaylistResolver.SameSong(s, t))).Select(t => t.TrackFileId).ToHashSet();
                drop.RemoveAll(wantedFiles.Contains);
                if (drop.Count == 0)
                {
                    return;
                }

                var artist = message.Artist ?? _artistService.GetArtist(album.Artist.Value.Id);
                foreach (var file in _mediaFileService.Get(drop))
                {
                    _deleteMediaFiles.DeleteTrackFile(artist, file);
                }

                _logger.Info("Playlists: \"{0}\" came in whole; kept its playlist songs, removed the other {1} files", album.Title, drop.Count);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: removing the non-playlist songs of an imported album failed");
            }
        }

        private sealed class Candidate
        {
            public string Username;
            public string Filename;
            public long Size;
            public int Rank;
            public bool HasLength;
            public bool FreeSlot;
            public int Queue;
            public long Speed;
        }

        private sealed class Download
        {
            public PlaylistEntry Song;
            public Track Track;
            public List<Candidate> Candidates;
            public int Next;
            public Candidate Current;
            public int Percent;
            public DateTime ProgressAt;
            public bool Imported;

            // Taken up after a restart without a search: slskd is searched once that file fails.
            public bool SearchLater;

            // The Manual Import queued for the downloaded file (0: none), its path and when.
            public int ImportCommandId;
            public string ImportPath;
            public DateTime ImportAt;
        }
    }
}
