using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using NLog;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Lidarr asks every IDecisionEngineSpecification about each search/RSS result. This one rejects
    // results whose number of audio files differs from the album's selected release (per the release
    // rules' "Download Track Count" setting), so the right edition gets downloaded. Only results that
    // list their files can be checked: Tubifarry's slskd indexer puts the folder's file list (JSON) into
    // ReleaseInfo.Source. Counted per song: copies of a track in another format (01.flac + 01.mp3) count
    // once, macOS "._" files not at all. Tubifarry returns one result per folder, so a multi-disc album
    // stored as CD1/CD2 subfolders comes as one result per disc: a disc folder matching one medium of
    // the release is accepted.
    public class ReleaseTrackCountSpecification : IDecisionEngineSpecification
    {
        private static readonly HashSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "flac", "mp3", "m4a", "aac", "alac", "ogg", "oga", "opus", "wav", "wma", "ape", "wv", "aif", "aiff", "dsf", "dff", "mpc"
        };

        private static readonly Regex DiscFolder = new Regex(@"^(cd|disc|disk|dvd)\s*[-_.]?\s*\d+\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly ConcurrentDictionary<int, (DateTime At, List<int> PerMedium)> MediumCounts =
            new ConcurrentDictionary<int, (DateTime At, List<int> PerMedium)>();

        private readonly IReleaseRulesService _rules;
        private readonly ITrackService _trackService;
        private readonly Logger _logger;

        public ReleaseTrackCountSpecification(IReleaseRulesService rules, ITrackService trackService, Logger logger)
        {
            _rules = rules;
            _trackService = trackService;
            _logger = logger;
        }

        public SpecificationPriority Priority => SpecificationPriority.Default;
        public RejectionType Type => RejectionType.Permanent;

        public Decision IsSatisfiedBy(RemoteAlbum subject, SearchCriteriaBase searchCriteria)
        {
            if (subject?.Albums == null || subject.Albums.Count != 1)
            {
                return Decision.Accept();
            }

            var list = AudioFiles(subject.Release?.Source);
            if (list == null || list.Songs <= 0)
            {
                return Decision.Accept();
            }

            // For the Interactive Search window: the files next to the selected release.
            if (searchCriteria != null)
            {
                SearchFiles.Record(subject.Albums[0].Id, subject.Release.Guid, list.Folder, list.Names, list.Formats, list.DiscFolder);
            }

            try
            {
                var release = _rules.RequiredDownloadRelease(subject.Albums[0], subject.Artist);
                if (release == null || release.TrackCount <= 0 || release.TrackCount == list.Songs)
                {
                    return Decision.Accept();
                }

                // One disc of a multi-disc release, in a disc folder.
                if (list.DiscFolder)
                {
                    var perMedium = TracksPerMedium(release.Id);
                    if (perMedium.Count > 1 && perMedium.Contains(list.Songs))
                    {
                        return Decision.Accept();
                    }
                }

                _logger.Debug("{0}: {1} audio files, selected release {2} has {3} tracks", subject.Release.Title, list.Songs, release, release.TrackCount);
                return Decision.Reject("{0} audio files, but the selected release has {1} tracks (AlbumManager Download Track Count)", list.Songs, release.TrackCount);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "AlbumManager track count check skipped for {0}", subject.Release?.Title);
            }

            return Decision.Accept();
        }

        // Tracks per disc of a release: asked for each disc-folder result of a search, so kept a minute.
        private List<int> TracksPerMedium(int releaseId)
        {
            if (MediumCounts.TryGetValue(releaseId, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1))
            {
                return known.PerMedium;
            }

            if (MediumCounts.Count > 500)
            {
                MediumCounts.Clear();
            }

            var perMedium = _trackService.GetTracksByRelease(releaseId).GroupBy(t => t.MediumNumber).Select(g => g.Count()).ToList();
            MediumCounts[releaseId] = (DateTime.UtcNow, perMedium);
            return perMedium;
        }

        private sealed class FileList
        {
            public int Songs;
            public bool DiscFolder;
            public string Folder;
            public List<string> Names;
            public List<string> Formats;
        }

        // Songs in a JSON file list ([{ "filename": ..., "extension": ... }, ...]); null when the
        // release doesn't carry one.
        private static FileList AudioFiles(string source)
        {
            if (string.IsNullOrWhiteSpace(source) || source[0] != '[')
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(source);
                var songs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var names = new List<string>();
                var formats = new List<string>();
                string folder = null;
                string path = null;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = item.TryGetProperty("filename", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? string.Empty : string.Empty;
                    var ext = item.TryGetProperty("extension", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (string.IsNullOrEmpty(ext))
                    {
                        ext = Path.GetExtension(name);
                    }

                    // Soulseek paths use backslashes.
                    var slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
                    var file = name.Substring(slash + 1);
                    if (string.IsNullOrEmpty(ext) || !AudioExtensions.Contains(ext.TrimStart('.')) || file.StartsWith("._", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var dot = file.LastIndexOf('.');
                    var song = dot > 0 ? file.Substring(0, dot) : file;
                    if (songs.Add(song))
                    {
                        names.Add(song);
                    }

                    var format = ext.TrimStart('.').ToLowerInvariant();
                    if (!formats.Contains(format))
                    {
                        formats.Add(format);
                    }

                    if (folder == null && slash > 0)
                    {
                        var dir = name.Substring(0, slash);
                        path = dir.Replace('\\', '/');
                        folder = dir.Substring(Math.Max(dir.LastIndexOf('\\'), dir.LastIndexOf('/')) + 1);
                    }
                }

                return new FileList
                {
                    Songs = songs.Count,
                    DiscFolder = folder != null && DiscFolder.IsMatch(folder.Trim()),
                    Folder = path,
                    Names = names,
                    Formats = formats
                };
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
