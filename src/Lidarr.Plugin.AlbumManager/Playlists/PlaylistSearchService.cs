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

        // Makes every command its own: Lidarr drops one equal to a queued or running one, and a running
        // search stays "running" while the same song may be asked for again.
        public string Request { get; set; } = Guid.NewGuid().ToString("N");

        public override bool SendUpdatesToClient => true;
    }

    // Each song on its own from slskd (the address and key of Lidarr's slskd download client): search
    // "artist title" (then wider, see Candidates), take the best file of the same song (title, about the same length, no remix or live
    // version the title doesn't name, a quality the artist's profile allows), download it and import it
    // into exactly that track (Manual Import). A failed download tries the next file. Songs slskd doesn't
    // have, or without an slskd client: Lidarr's search for the whole album (all indexers). When such an
    // album comes in and is playlist-only (added for playlists, not monitored), the files of the tracks
    // no playlist wants are deleted again (to Lidarr's recycle bin if set).
    // A download's file is kept with the song's state, so a run cut off by a restart is picked up again
    // at the next start (the file slskd may have finished meanwhile is imported, not fetched again).
    public interface IPlaylistSearchService
    {
        // Activity → Queue → Remove Selected: the songs (Spotify ids) leave the list; a download of
        // one that's under way is cancelled.
        void Remove(List<string> spotifyIds);
    }

    public class PlaylistSearchService : IPlaylistSearchService,
                                         IExecute<SearchPlaylistSongsCommand>,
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


        // The one search run (Soulseek bans clients that search too much at once). A command that comes
        // while it runs hands it its songs and ends: waiting instead would hold one of Lidarr's three
        // command threads each, with none left for the Manual Import the run waits on.
        private static readonly object Gate = new object();
        private static SearchRun _run;

        public static bool SearchRunning => Volatile.Read(ref _run) != null;

        private readonly IPlaylistStore _store;
        private readonly IDownloadClientRepository _downloadClients;
        private readonly IRemotePathMappingService _remotePathMappings;
        private readonly IArtistService _artistService;
        private readonly IAlbumService _albumService;
        private readonly ITrackService _trackService;
        private readonly IReleaseService _releaseService;
        private readonly IMediaFileService _mediaFileService;
        private readonly IDeleteMediaFiles _deleteMediaFiles;
        private readonly IQualityProfileService _qualityProfiles;
        private readonly IAudioTagService _audioTags;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public PlaylistSearchService(IPlaylistStore store,
                                     IDownloadClientRepository downloadClients,
                                     IRemotePathMappingService remotePathMappings,
                                     IArtistService artistService,
                                     IAlbumService albumService,
                                     ITrackService trackService,
                                     IReleaseService releaseService,
                                     IMediaFileService mediaFileService,
                                     IDeleteMediaFiles deleteMediaFiles,
                                     IQualityProfileService qualityProfiles,
                                     IAudioTagService audioTags,
                                     IManageCommandQueue commandQueue,
                                     Logger logger)
        {
            _store = store;
            _downloadClients = downloadClients;
            _remotePathMappings = remotePathMappings;
            _artistService = artistService;
            _albumService = albumService;
            _trackService = trackService;
            _releaseService = releaseService;
            _mediaFileService = mediaFileService;
            _deleteMediaFiles = deleteMediaFiles;
            _qualityProfiles = qualityProfiles;
            _audioTags = audioTags;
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
                    Album = t.Album,
                    AlbumArtist = t.AlbumArtist,
                    DurationMs = t.DurationMs,
                    ArtistId = t.ArtistId,
                    AlbumId = t.AlbumId,
                    TrackId = t.TrackId,
                    RecordingId = t.RecordingId,
                    Link = t.Link
                }).ToList());
            if (songs.Count == 0)
            {
                _logger.ProgressInfo("Playlists: no missing songs to search");
                return;
            }

            SearchRun run;
            lock (Gate)
            {
                if (_run != null)
                {
                    var added = Add(_run, songs);
                    _logger.ProgressInfo($"Playlists: {added} song{(added == 1 ? "" : "s")} added to the running search");
                    return;
                }

                run = new SearchRun();
                Add(run, songs);
                _run = run;
            }

            try
            {
                Run(run);
            }
            finally
            {
                lock (Gate)
                {
                    if (_run == run)
                    {
                        _run = null;
                    }
                }
            }
        }

        public void Remove(List<string> spotifyIds) => Remove(_store, spotifyIds);

        // Static for PlaylistService: it can't take this service (a DI cycle through the quality
        // profiles, which build the import lists).
        public static void Remove(IPlaylistStore store, List<string> spotifyIds)
        {
            var ids = (spotifyIds ?? new List<string>()).Where(i => i != null).ToHashSet();
            lock (Gate)
            {
                // Marked first: the run saves no state for a removed song any more.
                foreach (var job in _run?.Jobs.Where(j => ids.Contains(j.Song.SpotifyId)).ToList() ?? new List<Job>())
                {
                    job.Removed = true;
                    _run.Jobs.Remove(job);
                    _run.Tracks.Remove(job.Song.TrackId);
                }

                store.Update(d => (true, ids.Count(id => d.Searches.Remove(id)) > 0));
            }
        }

        // Queues the songs the run isn't already working on. Songs whose download was under way (a run cut
        // off by a restart): that file is followed first. The others wait for their search. Gate held.
        private int Add(SearchRun run, List<PlaylistEntry> songs)
        {
            return _store.Update(d =>
            {
                var added = 0;
                foreach (var song in songs)
                {
                    SongSearch s = null;
                    if (song.SpotifyId != null)
                    {
                        d.Searches.TryGetValue(song.SpotifyId, out s);
                    }

                    if (run.Tracks.Contains(song.TrackId) && s != null && UnderWay(s.State))
                    {
                        continue;
                    }

                    var job = new Job { Song = song };
                    if (s?.File != null && s.User != null && (s.State == SearchState.Downloading || s.State == SearchState.Importing))
                    {
                        job.Resume = new Candidate { Username = s.User, Filename = s.File, Size = s.Size };
                    }
                    else if (song.SpotifyId != null)
                    {
                        d.Searches[song.SpotifyId] = new SongSearch { State = SearchState.Queued, Text = "Waiting to be searched", At = DateTime.UtcNow };
                    }

                    run.Tracks.Add(song.TrackId);
                    run.Jobs.Add(job);
                    run.Queue.Enqueue(job);
                    run.Total++;
                    added++;
                }

                return (added, added > 0);
            });
        }

        private static bool UnderWay(string state) =>
            state == SearchState.Queued || state == SearchState.Searching || state == SearchState.Downloading || state == SearchState.Importing;

        // At start: the songs a run left under way (Lidarr stopped meanwhile) are taken up again.
        public void Handle(ApplicationStartedEvent message)
        {
            try
            {
                var since = DateTime.UtcNow - TimeSpan.FromDays(1);
                var ids = _store.Read(d => d.Playlists.SelectMany(p => p.Tracks)
                    .Where(t => CanSearch(t) && t.SpotifyId != null && d.Searches.TryGetValue(t.SpotifyId, out var s) && s.At > since && UnderWay(s.State))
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

        private void Run(SearchRun run)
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

            // Albums to search as a whole: not asked for yet, and asked for.
            var toSearch = new HashSet<int>();
            var searched = new HashSet<int>();
            var retryAlbums = new HashSet<int>();
            var done = 0;
            var saidWaiting = 0;
            while (true)
            {
                Job job;
                lock (Gate)
                {
                    run.Queue.TryDequeue(out job);
                }

                // The downloads so far are followed (and imported) between the searches, not only after the last.
                Poll(slskd, downloads, pending, retryAlbums);
                if (job?.Removed == true)
                {
                    continue;
                }

                if (job != null)
                {
                    _logger.ProgressInfo($"Playlists: searching {++done} of {run.Total}: {job.Song.Title}");
                    saidWaiting = 0;
                    SearchSong(slskd, job, pending, toSearch);
                    continue;
                }

                SearchAlbums(run, toSearch, searched);
                var waiting = pending.Count(p => p.Current != null && !p.Imported);
                if (waiting > 0)
                {
                    // Else the last song searched would stay as the command's progress, maybe for hours.
                    if (waiting != saidWaiting)
                    {
                        saidWaiting = waiting;
                        _logger.ProgressInfo($"Playlists: waiting for {waiting} download{(waiting == 1 ? "" : "s")} from slskd");
                    }

                    Thread.Sleep(5000);
                    continue;
                }

                retryAlbums.ExceptWith(searched);
                SearchAlbums(run, retryAlbums, searched);
                lock (Gate)
                {
                    // Songs handed over meanwhile; else the run ends here, so the next command starts one.
                    if (run.Queue.Count == 0)
                    {
                        _run = null;
                        break;
                    }
                }
            }

            var imported = pending.Count(p => p.Imported);
            _logger.ProgressInfo($"Playlists: {imported} of {run.Total} songs downloaded from slskd" +
                                 (searched.Count > 0 ? $"; whole-album search for {searched.Count} album{(searched.Count == 1 ? "" : "s")}" : ""));
        }

        // Lidarr's search for these albums; they move to `searched`.
        private void SearchAlbums(SearchRun run, HashSet<int> albums, HashSet<int> searched)
        {
            // Not the albums whose songs were all removed from the queue meanwhile.
            lock (Gate)
            {
                albums.IntersectWith(run.Jobs.Select(j => j.Song.AlbumId));
            }

            if (albums.Count == 0)
            {
                return;
            }

            // Manual: Lidarr searches an unmonitored album only when the user asks for it.
            _commandQueue.Push(new AlbumSearchCommand(albums.ToList()), CommandPriority.Normal, CommandTrigger.Manual);
            searched.UnionWith(albums);
            albums.Clear();
        }

        // One song: its file on slskd asked for (followed by Poll), else its album marked for a search.
        private void SearchSong(SlskdClient slskd, Job job, List<Download> pending, HashSet<int> toSearch)
        {
            var song = job.Song;
            Track track;
            try
            {
                track = _trackService.GetTrack(song.TrackId);
            }
            catch (Exception)
            {
                SetState(job, SearchState.Failed, "The track is no longer in Lidarr");
                return;
            }

            if (track.TrackFileId > 0)
            {
                SetState(job, SearchState.Imported, "Imported");
                return;
            }

            if (!PlaylistResolver.Matches(song, track))
            {
                SetState(job, SearchState.Failed, $"Lidarr's track \"{track.Title}\" isn't this song");
                return;
            }

            if (slskd != null && job.Resume != null)
            {
                // Already asked of slskd: followed from there; a search only if that file fails.
                var file = job.Resume;
                _logger.Info("Playlists: following the download of \"{0}\" from {1} again", song.Title, file.Username);
                pending.Add(new Download
                {
                    Job = job, Song = song, Track = track, Candidates = new List<Candidate> { file }, Next = 1, Current = file,
                    ProgressAt = DateTime.UtcNow, Percent = -1, SearchLater = true
                });
                return;
            }

            List<Candidate> candidates = null;
            if (slskd != null)
            {
                SetState(job, SearchState.Searching, "Searching slskd");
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
                toSearch.Add(song.AlbumId);
                SetState(job, SearchState.AlbumSearch,
                    slskd == null ? "No slskd download client: searching the whole album" : "Not on slskd: searching the whole album");
                return;
            }

            var download = new Download { Job = job, Song = song, Track = track, Candidates = candidates };
            if (Start(slskd, download))
            {
                pending.Add(download);
            }
            else
            {
                toSearch.Add(song.AlbumId);
            }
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

            // A track picked by hand may be titled otherwise than on Spotify.
            var title = Words(Bare(song.Link?.Picked == true ? track.Title : song.Title));
            var artistName = song.Artists?.FirstOrDefault() ?? song.AlbumArtist ?? artist.Name;
            var artistWords = Words(artistName);

            // Classical files name the composer by surname, and the piece in folder and file together.
            var composer = Classical.Is(song.Title, song.Album, song.Artists) ? song.Artists[0] : null;
            List<string> keys = null;
            if (composer != null)
            {
                keys = Classical.Keys(song.Title, composer);
                artistWords = new List<string> { Classical.Surname(composer) };
                title = keys;
            }
            var seconds = (track.Duration > 0 ? track.Duration : song.DurationMs) / 1000;
            if (title.Count == 0)
            {
                return new List<Candidate>();
            }

            // Soulseek answers some searches with nothing although the files are there ("jim yosef
            // eclipse" finds none, "jim yosef" finds them): without a usable file, wider searches.
            // A compilation's folders often don't name the song's artist, so its name is searched too.
            var album = TrackMatch.AllWords(song.Album);
            var compilation = string.Equals(song.AlbumArtist, "Various Artists", StringComparison.OrdinalIgnoreCase) && album.Count >= 3;
            var queries = new List<List<string>>
            {
                artistWords.Concat(title).ToList(),
                artistWords,
                compilation ? album : null,
                title
            };

            var versions = PlaylistResolver.VersionsOf(song.Title);
            var result = new List<Candidate>();
            foreach (var query in queries.Where(x => x != null && x.Count > 0).Select(x => string.Join(" ", x)).Distinct())
            {
                int files = 0, named = 0, wrongLength = 0, wrongQuality = 0;
                foreach (var response in slskd.Search(query, SearchSeconds))
                {
                    foreach (var file in response.Files ?? new List<SlskdFile>())
                    {
                        if (file.IsLocked || !AudioExtensions.Contains(Path.GetExtension(file.Filename) ?? string.Empty))
                        {
                            continue;
                        }

                        files++;
                        var parts = file.Filename.Replace('\\', '/').Split('/');
                        var name = Path.GetFileNameWithoutExtension(parts.Last());
                        var names = keys == null
                            ? FileTitle.Names(name, title, artistWords, TrackMatch.AllWords(song.Link?.Picked == true ? track.Title : song.Title))
                            : keys.All(TrackMatch.AllWords(file.Filename).Contains) && TrackMatch.AllWords(name).Contains(keys.Last());
                        // Another version or length: another form, taken when there is no better file.
                        var otherForm = !PlaylistResolver.VersionsOf(name).SetEquals(versions);
                        if (!names || otherForm && (keys != null || !OtherForm.SameKind(song.Title, name)))
                        {
                            continue;
                        }

                        // The artist somewhere in the path; or, with a known length, the compilation's folder.
                        var pathWords = TrackMatch.AllWords(file.Filename).ToHashSet();
                        var folders = TrackMatch.AllWords(string.Join("/", parts.SkipLast(1))).ToHashSet();
                        if (!artistWords.All(pathWords.Contains) && !(compilation && file.Length > 0 && seconds > 0 && album.All(folders.Contains)))
                        {
                            continue;
                        }

                        // "The Hollies - Words and Music by Bob Dylan" names Dylan, but is the Hollies.
                        if (!artistWords.All(TrackMatch.AllWords(name).Contains) && OthersPlaying(parts.SkipLast(1), artistWords))
                        {
                            continue;
                        }

                        named++;
                        if (file.Length > 0 && seconds > 0)
                        {
                            if (keys != null ? !Classical.SameLength(file.Length.Value, seconds) : !OtherForm.CloseEnough(file.Length.Value, seconds))
                            {
                                wrongLength++;
                                continue;
                            }

                            otherForm |= keys == null && Math.Abs(file.Length.Value - seconds) > MaxLengthDifferenceSeconds;
                        }

                        var quality = QualityParser.ParseQuality(file.Filename, null, file.BitRate ?? 0, file.BitDepth ?? 0);
                        var rank = allowed.IndexOf(quality.Quality.Id);
                        if (rank < 0)
                        {
                            wrongQuality++;
                            continue;
                        }

                        result.Add(new Candidate
                        {
                            Username = response.Username,
                            Filename = file.Filename,
                            Size = file.Size,
                            Rank = rank,
                            Own = ByArtist(parts, artistWords),
                            HasLength = file.Length > 0,
                            OtherForm = otherForm,
                            FreeSlot = response.HasFreeUploadSlot,
                            Queue = response.QueueLength,
                            Speed = response.UploadSpeed
                        });
                    }
                }

                _logger.Info("Playlists: slskd search \"{0}\" for \"{1}\": {2} audio files, {3} of the song, {4} usable ({5} of another length, {6} of a quality the profile doesn't allow)",
                    query, song.Title, files, named, result.Count, wrongLength, wrongQuality);
                if (result.Any(c => !c.OtherForm))
                {
                    break;
                }
            }

            // Files filed under the artist first, then the best quality the profile allows (its last items
            // are its best), known length, then the users who can send it now.
            // Other forms only without a file of the song as it is.
            if (result.Any(c => !c.OtherForm))
            {
                result.RemoveAll(c => c.OtherForm);
            }

            return result.OrderByDescending(c => c.Own)
                .ThenByDescending(c => c.Rank)
                .ThenByDescending(c => c.HasLength)
                .ThenByDescending(c => c.FreeSlot)
                .ThenBy(c => c.Queue)
                .ThenByDescending(c => c.Speed)
                .GroupBy(c => c.Username).Select(g => g.First()) // other users for the retries
                .Take(CandidatesPerSong)
                .ToList();
        }

        // A folder that says someone else plays the artist's songs (a tribute, a songbook, covers).
        private static bool OthersPlaying(IEnumerable<string> folders, List<string> artist)
        {
            var name = System.Text.RegularExpressions.Regex.Escape(string.Join(" ", artist.SkipWhile(w => w == "the")));
            if (name.Length == 0)
            {
                return false;
            }

            var others = $@"\b(tribute( to)?|music (by|of)|songs? (by|of)|plays|performs|sings|covers( of)?|salute to|songbook of) (the )?{name}\b|\b{name} (tribute|covers|songbook)\b";
            return folders.Any(f => System.Text.RegularExpressions.Regex.IsMatch(string.Join(" ", TrackMatch.AllWords(f)), others));
        }

        // Filed under the artist: the file name, or a folder (or a dash-separated part of one) that
        // starts with the artist's name.
        private static bool ByArtist(string[] path, List<string> artist)
        {
            var name = artist.SkipWhile(w => w == "the").ToList();
            return path.Reverse().SelectMany(p => System.Text.RegularExpressions.Regex.Split(p, @"\s[-–—]\s"))
                .Select(p => TrackMatch.Words(p).SkipWhile(w => w == "the" || w.All(char.IsDigit)).Take(name.Count))
                .Any(words => words.SequenceEqual(name));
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
                    SetState(download.Job, SearchState.Searching, "Searching slskd");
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
                    download.Shown = null;
                    SetState(download, SearchState.Downloading, $"Queued at {c.Username}");
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Playlists: {0} refused {1}", c.Username, c.Filename);
                }
            }

            download.Current = null;
            SetState(download.Job, SearchState.AlbumSearch, lastFailure != null
                ? $"{lastFailure}; no other file on slskd: searching the whole album"
                : "No slskd user could send it: searching the whole album");
            return false;
        }

        // One look at each running download (a finished one is imported, a failed or stalled one tries the next file): progress, import when done, the next file when it failed.
        private void Poll(SlskdClient slskd, string downloads, List<Download> pending, HashSet<int> retryAlbums)
        {
            foreach (var d in pending.Where(p => p.Current != null && !p.Imported).ToList())
            {
                if (d.Job.Removed)
                {
                    // An import already asked of Lidarr goes through; a download is cancelled.
                    if (d.ImportCommandId == 0)
                    {
                        Cancel(slskd, d);
                    }

                    d.Current = null;
                    continue;
                }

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
                    // One import per album at a time: an import may be followed by a release switch,
                    // which the next one has to see.
                    if (pending.Any(p => p != d && p.Current != null && p.ImportCommandId > 0 && p.Song.AlbumId == d.Song.AlbumId))
                    {
                        d.ProgressAt = DateTime.UtcNow;
                        continue;
                    }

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
                    // In steps of 5%, not at every percent. Kept in memory only: every save writes the whole
                    // store, and the download itself (user, file) is saved already.
                    var shown = transfer.State == "InProgress" ? $"InProgress {d.Percent / 5}" : transfer.State;
                    if (shown != d.Shown)
                    {
                        d.Shown = shown;
                        SetState(d.Job, SearchState.Downloading,
                            transfer.State == "InProgress" ? $"Downloading ({d.Percent}%)" : $"{transfer.State} at {d.Current.Username}",
                            d.Current, false);
                    }
                }

                if (failed || DateTime.UtcNow - d.ProgressAt > Stalled)
                {
                    _logger.Info("Playlists: download of \"{0}\" from {1} {2}; trying the next file", d.Song.Title, d.Current.Username,
                        failed ? transfer.State : "made no progress");
                    if (!failed)
                    {
                        // Else slskd would still fetch it later, next to the file taken instead.
                        Cancel(slskd, d);
                    }

                    if (!Start(slskd, d, failed ? $"The download from {d.Current.Username} failed" : $"The download from {d.Current.Username} made no progress"))
                    {
                        retryAlbums.Add(d.Song.AlbumId);
                    }
                }
            }
        }

        private void Cancel(SlskdClient slskd, Download d)
        {
            try
            {
                slskd.Cancel(d.Current.Username, d.Current.Filename);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: cancelling the download of \"{0}\" in slskd failed", d.Song.Title);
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
                SetState(d.Job, SearchState.Failed, $"Downloaded, but Lidarr can't see {local}: check the remote path mapping for slskd");
                return (ImportStart.Stop, null);
            }

            try
            {
                d.Track = OnSelectedRelease(d.Song, d.Track);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: importing {0} failed", local);
                return (ImportStart.Retry, "Import failed: " + ex.Message);
            }

            if (d.Track.TrackFileId > 0)
            {
                d.Imported = true;
                SetState(d.Job, SearchState.Imported, "Imported");
                return (ImportStart.Stop, null);
            }

            if (!PlaylistResolver.Matches(d.Song, d.Track))
            {
                SetState(d.Job, SearchState.Failed, $"Lidarr's track \"{d.Track.Title}\" isn't this song; not imported");
                return (ImportStart.Stop, null);
            }

            try
            {
                SetState(d, SearchState.Importing, "Importing");
                var album = _albumService.GetAlbum(d.Song.AlbumId);
                // From the tags alone: Manual Import's own look at the file would identify (and fingerprint)
                // it, which takes seconds and holds up the searches.
                var quality = _audioTags.ReadTags(local)?.Quality ?? QualityParser.ParseQuality(local, null, 0);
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

        // The song's track on the album's selected release, which may have changed since the song was
        // queued (the release rules switch it after an import). Importing into a track of another
        // release would switch the album back and drop the files imported meanwhile. The track as it is
        // when the selected release lacks the song.
        private Track OnSelectedRelease(PlaylistEntry song, Track track)
        {
            track = _trackService.GetTrack(track.Id);
            var releases = _releaseService.GetReleasesByAlbum(song.AlbumId);
            var selected = releases.FirstOrDefault(r => r.Monitored);
            if (selected == null || selected.Id == track.AlbumReleaseId)
            {
                return track;
            }

            var tracks = _trackService.GetTracksByReleases(new List<int> { track.AlbumReleaseId, selected.Id });
            var from = TrackMatch.Ordered(tracks.Where(t => t.AlbumReleaseId == track.AlbumReleaseId));
            var to = TrackMatch.Ordered(tracks.Where(t => t.AlbumReleaseId == selected.Id));
            return TrackMatch.Map(from, to).TryGetValue(track.Id, out var id)
                ? to.First(t => t.Id == id)
                : PlaylistResolver.TracksOf(song, to).FirstOrDefault() ?? track;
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

            // The release rules may switch the album's release right after an import, moving the file to
            // that release's track of the song.
            if (track == null || track.TrackFileId <= 0)
            {
                track = PlaylistResolver.TracksOf(d.Song, _trackService.GetTracksByAlbum(d.Song.AlbumId).Where(t => t.TrackFileId > 0).ToList())
                    .FirstOrDefault();
            }

            if (track != null && track.TrackFileId > 0)
            {
                d.Imported = true;
                SetState(d.Job, SearchState.Imported, $"Imported (from {d.Current.Username})");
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
        private void SetState(Download d, string state, string text) => SetState(d.Job, state, text, d.Current);

        // Nothing is saved for a song removed from the queue.
        private void SetState(Job job, string state, string text, Candidate file = null, bool save = true)
        {
            var id = job.Song.SpotifyId;
            if (id == null)
            {
                return;
            }

            _store.Update(d =>
            {
                if (job.Removed)
                {
                    return (false, false);
                }

                d.Searches[id] = new SongSearch
                {
                    State = state, Text = text, At = DateTime.UtcNow, User = file?.Username, File = file?.Filename, Size = file?.Size ?? 0
                };
                return (true, save);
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
                // Downloads only: files a rescan finds are the user's own.
                if (album == null || album.Monitored || !(message.NewDownload || message.DownloadId != null))
                {
                    return;
                }

                // Saved albums and followed artists' albums are wanted whole.
                var owner = message.Artist ?? _artistService.GetArtist(album.Artist.Value.Id);
                var songs = _store.Read(d => PlaylistOnly(d, album, owner)
                    ? d.Playlists.SelectMany(p => p.Tracks)
                        .Where(t => t.AlbumId == album.Id || string.Equals(t.AlbumMbid, album.ForeignAlbumId, StringComparison.OrdinalIgnoreCase))
                        .Select(t => t.ForMatching())
                        .ToList()
                    : null);
                if (songs == null || songs.Count == 0)
                {
                    return;
                }

                var keep = songs.Where(s => s.TrackId > 0).Select(s => s.TrackId).ToHashSet();
                var tracks = _trackService.GetTracksByAlbum(album.Id).Where(t => t.TrackFileId > 0).ToList();
                var theirs = songs.SelectMany(s => PlaylistResolver.TracksOf(s, tracks)).Select(t => t.Id).ToHashSet();
                var drop = tracks.Where(t => !keep.Contains(t.Id) && !theirs.Contains(t.Id))
                    .Select(t => t.TrackFileId).Distinct().ToList();

                // A file holding a wanted track too (one file for several tracks) stays.
                var wantedFiles = tracks.Where(t => keep.Contains(t.Id) || theirs.Contains(t.Id)).Select(t => t.TrackFileId).ToHashSet();
                drop.RemoveAll(wantedFiles.Contains);

                // Only files of this import.
                var imported = (message.ImportedTracks ?? new List<TrackFile>()).Select(f => f.Id).ToHashSet();
                drop.RemoveAll(id => !imported.Contains(id));
                if (drop.Count == 0)
                {
                    return;
                }

                if (wantedFiles.Count == 0)
                {
                    _logger.Warn("Playlists: \"{0}\" came in without a file recognized as one of its playlist songs; keeping all its files", album.Title);
                    return;
                }

                foreach (var file in _mediaFileService.ExistingFiles(drop))
                {
                    _deleteMediaFiles.DeleteTrackFile(owner, file);
                }

                _logger.Info("Playlists: \"{0}\" came in whole; kept its playlist songs, removed the other {1} files", album.Title, drop.Count);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Playlists: removing the non-playlist songs of an imported album failed");
            }
        }

        private static bool PlaylistOnly(PlaylistData data, Album album, Artist artist)
        {
            if (!data.AddedAlbums.Contains(album.ForeignAlbumId, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            var library = SpotifyLibrary.Of(data);
            return !library.Saved(album, artist) && !library.Followed(artist);
        }

        private sealed class SearchRun
        {
            public readonly Queue<Job> Queue = new Queue<Job>();

            // Track ids handed to the run, and how many songs.
            public readonly HashSet<int> Tracks = new HashSet<int>();
            public int Total;

            // The songs handed to the run, without the removed ones.
            public readonly List<Job> Jobs = new List<Job>();
        }

        private sealed class Job
        {
            public PlaylistEntry Song;

            // The file already asked of slskd, if any.
            public Candidate Resume;

            // Removed from Activity → Queue.
            public volatile bool Removed;
        }

        private sealed class Candidate
        {
            public string Username;
            public string Filename;
            public long Size;
            public int Rank;
            public bool Own;
            public bool HasLength;
            public bool OtherForm;
            public bool FreeSlot;
            public int Queue;
            public long Speed;
        }

        private sealed class Download
        {
            public Job Job;
            public PlaylistEntry Song;
            public Track Track;
            public List<Candidate> Candidates;
            public int Next;
            public Candidate Current;
            public int Percent;

            // The progress last saved (state, 5% step).
            public string Shown;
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
