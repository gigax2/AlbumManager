using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Manual Import: which files don't match. Each file against the track Lidarr put it on (its tags'
    // title and length), and, for files on another release, against the target release (the fixed
    // release or the rules pick): the track there with the same song, in the same version. The same
    // rules as moving files between releases (TrackMatch) and importing bigger editions.
    internal static class ImportFit
    {
        public static List<ImportFitResult> Check(ITrackService trackService, ImportFitRequest request)
        {
            var results = new List<ImportFitResult>();
            var files = (request?.Files ?? new List<ImportFitFile>()).Where(f => f?.TrackIds != null && f.TrackIds.Count > 0).ToList();
            if (files.Count == 0)
            {
                return results;
            }

            var matched = trackService.GetTracks(files.SelectMany(f => f.TrackIds).Distinct().ToList()).ToDictionary(t => t.Id);
            var target = request.TargetReleaseId > 0
                ? TrackMatch.Ordered(trackService.GetTracksByRelease(request.TargetReleaseId))
                : new List<Track>();
            var targetById = target.ToDictionary(t => t.Id);

            // Tracks of other releases, mapped to the target as an import into it would.
            var others = TrackMatch.Ordered(matched.Values.Where(t => !targetById.ContainsKey(t.Id)));
            var map = target.Count > 0 && others.Count > 0 ? TrackMatch.Map(others, target) : new Dictionary<int, int>();

            foreach (var f in files)
            {
                var own = f.TrackIds.Where(matched.ContainsKey).Select(id => matched[id]).ToList();

                // The file's own song and length; lengths only for a file on a single track.
                var file = new Track
                {
                    Title = f.Title,
                    ForeignRecordingId = f.RecordingId,
                    Duration = own.Count == 1 ? Math.Max(0, f.Ms) : 0
                };
                var result = new ImportFitResult { Id = f.Id };

                if (own.Count == 1 && !SameRecording(file, own[0]))
                {
                    if (!string.IsNullOrWhiteSpace(file.Title) && !TrackMatch.SameSong(file, own[0]))
                    {
                        result.Issues.Add(Issue("song", "track", own[0]));
                    }
                    else if (!TrackMatch.SameVersion(file, own[0]))
                    {
                        result.Issues.Add(Issue("version", "track", own[0]));
                    }
                }

                // Only for a file on the right track: otherwise that track's counterpart says nothing.
                if (target.Count > 0 && result.Issues.Count == 0)
                {
                    foreach (var track in own.Where(t => !targetById.ContainsKey(t.Id)))
                    {
                        if (!map.TryGetValue(track.Id, out var targetId))
                        {
                            result.Issues.Add(new ImportFitIssue { Kind = "missing", Scope = "target" });
                            continue;
                        }

                        var other = targetById[targetId];
                        if (!TrackMatch.SameVersion(file.Duration > 0 ? file : track, other))
                        {
                            result.Issues.Add(Issue("version", "target", other));
                        }
                    }
                }

                if (result.Issues.Count > 0)
                {
                    results.Add(result);
                }
            }

            return results;
        }

        private static bool SameRecording(Track a, Track b) =>
            !string.IsNullOrEmpty(a.ForeignRecordingId) &&
            string.Equals(a.ForeignRecordingId, b.ForeignRecordingId, StringComparison.OrdinalIgnoreCase);

        private static ImportFitIssue Issue(string kind, string scope, Track t) => new ImportFitIssue
        {
            Kind = kind,
            Scope = scope,
            Title = t.Title,
            Medium = t.MediumNumber,
            Number = string.IsNullOrEmpty(t.TrackNumber) ? t.AbsoluteTrackNumber.ToString() : t.TrackNumber,
            Ms = t.Duration
        };
    }

    internal sealed class ImportFitRequest
    {
        // 0: no target, only each file against its own track.
        public int TargetReleaseId { get; set; }
        public List<ImportFitFile> Files { get; set; }
    }

    internal sealed class ImportFitFile
    {
        // The Manual Import item id.
        public int Id { get; set; }
        public List<int> TrackIds { get; set; }

        // From the file's tags.
        public string Title { get; set; }
        public string RecordingId { get; set; }
        public int Ms { get; set; }
    }

    internal sealed class ImportFitResult
    {
        public int Id { get; set; }
        public List<ImportFitIssue> Issues { get; set; } = new List<ImportFitIssue>();
    }

    internal sealed class ImportFitIssue
    {
        // song: another song than the track; version: another version (length); missing: the target has no track with this song.
        public string Kind { get; set; }

        // track: the track Lidarr put the file on; target: the fixed release or rules pick.
        public string Scope { get; set; }
        public string Title { get; set; }
        public int Medium { get; set; }
        public string Number { get; set; }
        public int Ms { get; set; }
    }
}
