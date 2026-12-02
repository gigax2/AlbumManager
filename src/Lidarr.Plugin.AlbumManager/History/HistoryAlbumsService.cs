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

        private readonly IHistoryService _historyService;
        private readonly IAlbumService _albumService;
        private readonly IArtistService _artistService;
        private readonly ITrackService _trackService;

        // The groups of the last request: paging through them doesn't read the whole history again
        // until it changes (newest record or record count) or the filter does.
        private readonly object _lock = new object();
        private string _cacheKey;
        private List<List<EntityHistory>> _cache;

        public HistoryAlbumsService(IHistoryService historyService, IAlbumService albumService, IArtistService artistService, ITrackService trackService)
        {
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
            var all = _historyService.Since(DateTime.MinValue, eventType);
            var key = $"{eventType}|{all.Count}|{(all.Count > 0 ? all.Max(h => h.Id) : 0)}";
            lock (_lock)
            {
                if (key == _cacheKey)
                {
                    return _cache;
                }
            }

            var groups = new List<List<EntityHistory>>();
            List<EntityHistory> cur = null;
            foreach (var h in all.OrderByDescending(h => h.Date).ThenByDescending(h => h.Id))
            {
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

            lock (_lock)
            {
                _cacheKey = key;
                _cache = groups;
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
