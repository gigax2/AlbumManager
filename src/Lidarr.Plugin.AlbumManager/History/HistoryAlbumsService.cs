using NzbDrone.Core.History;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.History
{
    // Activity → History by album: Lidarr's history (one record per track) grouped into one row per
    // album and event, then paged. A group is a run of records (in date order) for the same album, the
    // same kind of event (a download's album and track imports count as one) and the same download,
    // each less than 30 minutes from the previous one.
    public class HistoryAlbumsPage
    {
        public int Page { get; set; }
        public int PageSize { get; set; }
        public int TotalRecords { get; set; }
        public int TotalPages { get; set; }
        public List<HistoryAlbumGroup> Records { get; set; } = new List<HistoryAlbumGroup>();
    }

    public class HistoryAlbumGroup
    {
        public int Id { get; set; }
        public string EventType { get; set; }
        public DateTime Date { get; set; }
        public string SourceTitle { get; set; }
        public int TrackCount { get; set; }
        public List<string> Qualities { get; set; } = new List<string>();
        public HistoryAlbumRef Album { get; set; }
        public HistoryArtistRef Artist { get; set; }
        public List<HistoryAlbumItem> Items { get; set; } = new List<HistoryAlbumItem>();
    }

    public class HistoryAlbumRef
    {
        public int Id { get; set; }
        public string Title { get; set; }
        public string ForeignAlbumId { get; set; }
    }

    public class HistoryArtistRef
    {
        public int Id { get; set; }
        public string ArtistName { get; set; }
        public string ForeignArtistId { get; set; }
    }

    public class HistoryAlbumItem
    {
        public int Id { get; set; }
        public string EventType { get; set; }
        public DateTime Date { get; set; }
        public string TrackTitle { get; set; }
        public string Quality { get; set; }
        public string SourceTitle { get; set; }
    }

    public interface IHistoryAlbumsService
    {
        HistoryAlbumsPage Get(int page, int pageSize, bool ascending, EntityHistoryEventType? eventType);
    }

    public class HistoryAlbumsService : IHistoryAlbumsService
    {
        private static readonly TimeSpan Gap = TimeSpan.FromMinutes(30);

        // Records changed in place (no new ones, none deleted) show after this at the latest.
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(15);

        private readonly IHistoryRepository _historyRepository;
        private readonly IHistoryService _historyService;
        private readonly IAlbumService _albumService;
        private readonly IArtistService _artistService;
        private readonly ITrackService _trackService;

        // The whole history (oldest first) and its groups per event filter, so a page doesn't read the
        // whole history again: each request counts the records and reads only the new ones.
        private readonly object _lock = new object();
        private List<EntityHistory> _records;
        private int _maxId;
        private DateTime _loaded;
        private readonly Dictionary<string, List<List<EntityHistory>>> _groups = new Dictionary<string, List<List<EntityHistory>>>();

        public HistoryAlbumsService(IHistoryRepository historyRepository, IHistoryService historyService, IAlbumService albumService, IArtistService artistService, ITrackService trackService)
        {
            _historyRepository = historyRepository;
            _historyService = historyService;
            _albumService = albumService;
            _artistService = artistService;
            _trackService = trackService;
        }

        public HistoryAlbumsPage Get(int page, int pageSize, bool ascending, EntityHistoryEventType? eventType)
        {
            pageSize = Math.Clamp(pageSize, 1, 250);
            var groups = Groups(eventType);
            var total = groups.Count;
            var totalPages = Math.Max(1, (total + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 1, totalPages);

            // Groups are built newest first; ascending shows the oldest first.
            var slice = (ascending ? Enumerable.Reverse(groups) : groups).Skip((page - 1) * pageSize).Take(pageSize).ToList();

            var albums = _albumService.GetAlbums(slice.Select(g => g[0].AlbumId).Distinct()).ToDictionary(a => a.Id);
            var artists = _artistService.GetArtists(slice.Select(g => g[0].ArtistId).Distinct()).ToDictionary(a => a.Id);
            var trackIds = slice.SelectMany(g => g).Where(h => h.TrackId > 0).Select(h => h.TrackId).Distinct().ToList();
            var tracks = trackIds.Count > 0 ? _trackService.GetTracks(trackIds).ToDictionary(t => t.Id) : new Dictionary<int, Track>();

            var result = new HistoryAlbumsPage { Page = page, PageSize = pageSize, TotalRecords = total, TotalPages = totalPages };
            foreach (var g in slice)
            {
                // The album-level record names the event (download imported, incomplete) when there is one.
                var main = g.FirstOrDefault(h => h.TrackId == 0) ?? g[0];
                albums.TryGetValue(main.AlbumId, out var album);
                artists.TryGetValue(main.ArtistId, out var artist);
                result.Records.Add(new HistoryAlbumGroup
                {
                    Id = g[0].Id,
                    EventType = Name(main.EventType),
                    Date = g[0].Date,
                    SourceTitle = main.SourceTitle,
                    TrackCount = g.Count(h => h.TrackId > 0),
                    Qualities = g.Select(QualityName).Where(q => q != null).Distinct().ToList(),
                    Album = album == null ? null : new HistoryAlbumRef { Id = album.Id, Title = album.Title, ForeignAlbumId = album.ForeignAlbumId },
                    Artist = artist == null ? null : new HistoryArtistRef { Id = artist.Id, ArtistName = artist.Name, ForeignArtistId = artist.ForeignArtistId },
                    Items = g.Select(h => new HistoryAlbumItem
                    {
                        Id = h.Id,
                        EventType = Name(h.EventType),
                        Date = h.Date,
                        TrackTitle = h.TrackId > 0 && tracks.TryGetValue(h.TrackId, out var t) ? t.Title : null,
                        Quality = QualityName(h),
                        SourceTitle = h.SourceTitle
                    }).ToList()
                });
            }

            return result;
        }

        private List<List<EntityHistory>> Groups(EntityHistoryEventType? eventType)
        {
            lock (_lock)
            {
                Refresh();
                var key = eventType?.ToString() ?? string.Empty;
                if (!_groups.TryGetValue(key, out var groups))
                {
                    groups = Build(eventType.HasValue ? _records.Where(h => h.EventType == eventType.Value).ToList() : _records);
                    _groups[key] = groups;
                }

                return groups;
            }
        }

        // The History table alone (Lidarr's Since() also reads every record's artist, album and track):
        // all of it the first time, after records were deleted and after MaxAge; otherwise only the
        // records since the newest one.
        private void Refresh()
        {
            var count = _historyRepository.Count();
            if (_records != null && DateTime.UtcNow - _loaded < MaxAge)
            {
                if (count == _records.Count)
                {
                    return;
                }

                if (count > _records.Count)
                {
                    var newest = _records.Count > 0 ? _records[_records.Count - 1].Date : DateTime.MinValue;
                    var added = _historyService.Since(newest, null).Where(h => h.Id > _maxId).OrderBy(h => h.Date).ThenBy(h => h.Id).ToList();
                    if (_records.Count + added.Count == count)
                    {
                        foreach (var h in added)
                        {
                            h.Artist = null;
                            h.Album = null;
                            h.Track = null;
                        }

                        _records.AddRange(added);
                        _maxId = _records.Count > 0 ? _records.Max(h => h.Id) : 0;
                        _groups.Clear();
                        return;
                    }
                }
            }

            _records = _historyRepository.All().OrderBy(h => h.Date).ThenBy(h => h.Id).ToList();
            _maxId = _records.Count > 0 ? _records.Max(h => h.Id) : 0;
            _loaded = DateTime.UtcNow;
            _groups.Clear();
        }

        // Newest first.
        private static List<List<EntityHistory>> Build(List<EntityHistory> records)
        {
            var groups = new List<List<EntityHistory>>();
            List<EntityHistory> cur = null;
            for (var i = records.Count - 1; i >= 0; i--)
            {
                var h = records[i];
                var last = cur?[cur.Count - 1];
                if (last != null && last.AlbumId == h.AlbumId && Family(last.EventType) == Family(h.EventType) &&
                    (last.DownloadId ?? string.Empty) == (h.DownloadId ?? string.Empty) && last.Date - h.Date < Gap)
                {
                    cur.Add(h);
                    continue;
                }

                cur = new List<EntityHistory> { h };
                groups.Add(cur);
            }

            return groups;
        }

        private static string Family(EntityHistoryEventType type)
        {
            return type == EntityHistoryEventType.TrackFileImported || type == EntityHistoryEventType.DownloadImported ||
                   type == EntityHistoryEventType.AlbumImportIncomplete
                ? "imported"
                : type.ToString();
        }

        // As Lidarr's API names them (camelCase).
        private static string Name(EntityHistoryEventType type)
        {
            var s = type.ToString();
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        private static string QualityName(EntityHistory h)
        {
            return h.Quality?.Quality?.Name;
        }
    }
}
