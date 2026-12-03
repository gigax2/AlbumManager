using System.Collections.Concurrent;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Interactive Search: the files of each search result next to the album's selected release. The
    // file lists come from results that carry one (Tubifarry's slskd indexer), recorded while Lidarr
    // checks the results (ReleaseTrackCountSpecification); the Interactive Search window asks for them
    // by album and shows them per result (by guid).
    internal static class SearchFiles
    {
        private const int MaxEntries = 20000;
        private const int MaxListed = 40;
        private static readonly TimeSpan Keep = TimeSpan.FromHours(6);

        private static readonly ConcurrentDictionary<string, Entry> Entries = new ConcurrentDictionary<string, Entry>();

        private sealed class Entry
        {
            public int AlbumId;
            public string Folder;
            public List<string> Songs;
            public List<string> Formats;
            public bool DiscFolder;
            public DateTime At;
        }

        public static void Record(int albumId, string guid, string folder, List<string> songs, List<string> formats, bool discFolder)
        {
            if (string.IsNullOrEmpty(guid) || songs == null || songs.Count == 0)
            {
                return;
            }

            if (Entries.Count >= MaxEntries)
            {
                var old = DateTime.UtcNow - TimeSpan.FromMinutes(30);
                foreach (var e in Entries.Where(e => e.Value.At < old).ToList())
                {
                    Entries.TryRemove(e.Key, out _);
                }

                if (Entries.Count >= MaxEntries)
                {
                    Entries.Clear();
                }
            }

            Entries[albumId + "|" + guid] = new Entry
            {
                AlbumId = albumId,
                Folder = folder ?? string.Empty,
                Songs = songs,
                Formats = formats ?? new List<string>(),
                DiscFolder = discFolder,
                At = DateTime.UtcNow
            };
        }

        public static SearchFilesResult Get(int albumId, IReleaseService releaseService, ITrackService trackService)
        {
            var result = new SearchFilesResult();
            var release = releaseService.GetReleasesByAlbum(albumId).FirstOrDefault(r => r.Monitored);
            if (release == null)
            {
                return result;
            }

            var tracks = TrackMatch.Ordered(trackService.GetTracksByRelease(release.Id));
            result.ReleaseId = release.Id;
            result.TrackCount = tracks.Count;
            result.Media = tracks.GroupBy(t => t.MediumNumber).OrderBy(g => g.Key).Select(g => g.Count()).ToList();

            var since = DateTime.UtcNow - Keep;
            var prefix = albumId + "|";
            foreach (var pair in Entries)
            {
                var e = pair.Value;
                if (e.AlbumId != albumId || e.At < since || !pair.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                result.Results[pair.Key.Substring(prefix.Length)] = Compare(e, tracks);
            }

            return result;
        }

        // The files against the release's tracks (or, for a disc folder of a multi-disc release, against
        // the disc with as many tracks that fits best): a track counts as found when its title's words
        // appear in a file name. Each file is used once, longer titles first ("Song (Live)" before "Song").
        private static SearchFilesItem Compare(Entry e, List<Track> tracks)
        {
            var item = new SearchFilesItem
            {
                Folder = e.Folder,
                Files = e.Songs.Count,
                Formats = e.Formats
            };

            // A disc folder with as many files as one disc of a multi-disc release: compared with those discs.
            var candidates = new List<(int Disc, List<Track> Tracks)>();
            if (e.DiscFolder && e.Songs.Count != tracks.Count)
            {
                var discs = tracks.GroupBy(t => t.MediumNumber).ToList();
                if (discs.Count > 1)
                {
                    candidates.AddRange(discs.Where(g => g.Count() == e.Songs.Count).Select(g => (g.Key, g.ToList())));
                }
            }

            if (candidates.Count == 0)
            {
                candidates.Add((0, tracks));
            }

            var files = e.Songs.Select(TrackMatch.Words).ToList();
            List<string> bestMissing = null;
            HashSet<int> bestUsed = null;
            foreach (var (disc, list) in candidates)
            {
                var used = new HashSet<int>();
                var missing = new HashSet<int>();
                foreach (var t in list.OrderByDescending(t => TrackMatch.Words(t.Title).Count))
                {
                    var words = TrackMatch.Words(t.Title);
                    var file = words.Count == 0 ? -1 : Enumerable.Range(0, files.Count).FirstOrDefault(i => !used.Contains(i) && Contains(files[i], words), -1);
                    if (file < 0)
                    {
                        missing.Add(t.Id);
                    }
                    else
                    {
                        used.Add(file);
                    }
                }

                if (bestMissing == null || list.Count - missing.Count > item.Matched)
                {
                    item.Disc = disc;
                    item.DiscTracks = list.Count;
                    item.Matched = list.Count - missing.Count;
                    bestMissing = list.Where(t => missing.Contains(t.Id)).Select(t => Label(t, tracks)).ToList();
                    bestUsed = used;
                }
            }

            item.Missing = bestMissing.Take(MaxListed).ToList();
            item.Extra = e.Songs.Where((_, i) => !bestUsed.Contains(i)).Take(MaxListed).ToList();
            return item;
        }

        private static string Label(Track t, List<Track> all)
        {
            var multi = all.Select(x => x.MediumNumber).Distinct().Count() > 1;
            return (multi ? t.MediumNumber + "-" : string.Empty) + t.AbsoluteTrackNumber.ToString("00") + " " + t.Title;
        }

        // The words of `part` appear one after another in `words`.
        private static bool Contains(List<string> words, List<string> part)
        {
            for (var i = 0; i + part.Count <= words.Count; i++)
            {
                var j = 0;
                while (j < part.Count && words[i + j] == part[j])
                {
                    j++;
                }

                if (j == part.Count)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public class SearchFilesResult
    {
        public int ReleaseId { get; set; }
        public int TrackCount { get; set; }
        public List<int> Media { get; set; } = new List<int>();
        public Dictionary<string, SearchFilesItem> Results { get; set; } = new Dictionary<string, SearchFilesItem>();
    }

    public class SearchFilesItem
    {
        public string Folder { get; set; }
        public int Files { get; set; }
        public List<string> Formats { get; set; }

        // 0: compared with the whole release; else the disc this folder holds.
        public int Disc { get; set; }
        public int DiscTracks { get; set; }
        public int Matched { get; set; }
        public List<string> Missing { get; set; }
        public List<string> Extra { get; set; }
    }
}
