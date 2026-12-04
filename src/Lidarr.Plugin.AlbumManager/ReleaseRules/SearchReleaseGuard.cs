using System.Collections.Concurrent;
using NLog;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.ProgressMessaging;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // Makes every automatic search wait for the release rules: Lidarr publishes CommandUpdatedEvent
    // synchronously right before it executes a command (CommandExecutor: Start, broadcast, Execute),
    // so the albums a search command covers are switched to the rules' release before the search
    // runs. Covers Search Album / Search Monitored / Wanted searches, search on add and re-searches
    // after failed downloads, since all of them run as these commands. (Interactive search is a
    // plain API request; AlbumManagerStartupFilter handles that one.)
    public class SearchReleaseGuard : IHandle<CommandUpdatedEvent>
    {
        // CommandUpdatedEvent also fires for progress messages while a command runs; act once per command.
        private static readonly ConcurrentDictionary<int, byte> Handled = new ConcurrentDictionary<int, byte>();

        private readonly IReleaseRulesService _rules;
        private readonly IAlbumService _albumService;
        private readonly IAlbumCutoffService _cutoffService;
        private readonly Logger _logger;

        public SearchReleaseGuard(IReleaseRulesService rules, IAlbumService albumService, IAlbumCutoffService cutoffService, Logger logger)
        {
            _rules = rules;
            _albumService = albumService;
            _cutoffService = cutoffService;
            _logger = logger;
        }

        public void Handle(CommandUpdatedEvent message)
        {
            var model = message.Command;
            if (model?.Body == null || model.Status != CommandStatus.Started ||
                !(model.Body is AlbumSearchCommand || model.Body is ArtistSearchCommand ||
                  model.Body is MissingAlbumSearchCommand || model.Body is CutoffUnmetAlbumSearchCommand))
            {
                return;
            }

            // Before reading any albums: the progress updates of a running search come here too.
            if (!Handled.TryAdd(model.Id, 0))
            {
                return;
            }

            if (Handled.Count > 1000)
            {
                Handled.Clear();
                Handled.TryAdd(model.Id, 0);
            }

            try
            {
                if (_rules.ActiveRuleCount() == 0)
                {
                    return;
                }

                // The albums the command searches, read as Lidarr's AlbumSearchService does (Missing:
                // monitored albums with tracks missing; Cutoff Unmet: below the cutoff, in the whole
                // library even when the command names an artist), so a library-wide search doesn't go
                // through every complete album first.
                var albums = model.Body switch
                {
                    AlbumSearchCommand c => c.AlbumIds != null && c.AlbumIds.Any() ? _albumService.ExistingAlbums(c.AlbumIds) : null,
                    ArtistSearchCommand c => _albumService.GetAlbumsByArtist(c.ArtistId).Where(a => a.Monitored).ToList(),
                    MissingAlbumSearchCommand c => _albumService.AlbumsWithoutFiles(SearchSpec()).Records
                        .Where(a => !c.ArtistId.HasValue || a.ArtistId == c.ArtistId.Value).ToList(),
                    CutoffUnmetAlbumSearchCommand => _cutoffService.AlbumsWhereCutoffUnmet(SearchSpec()).Records,
                    _ => null
                };

                if (albums == null || albums.Count == 0)
                {
                    return;
                }

                var result = _rules.ApplyToAlbums(albums);
                if (result.Changed > 0 || result.SkippedWithFiles > 0)
                {
                    _logger.Info("Release rules before {0}: switched {1} of {2} album(s) to the rules' release{3}",
                        model.Name, result.Changed, result.Checked,
                        result.SkippedWithFiles > 0 ? $"; {result.SkippedWithFiles} kept their release (their files can't move to the rules' release: other track count or songs)" : string.Empty);
                }
            }
            catch (Exception ex)
            {
                // Never block the search itself.
                _logger.Error(ex, "Release rules: could not apply them before {0}", model.Name);
            }
        }

        // Monitored albums of monitored artists, all on one page (as Lidarr's own search reads them).
        private static PagingSpec<Album> SearchSpec()
        {
            var spec = new PagingSpec<Album>
            {
                Page = 1,
                PageSize = 100000,
                SortDirection = SortDirection.Ascending,
                SortKey = "Id"
            };
            spec.FilterExpressions.Add(v => v.Monitored == true && v.Artist.Value.Monitored == true);
            return spec;
        }
    }
}
