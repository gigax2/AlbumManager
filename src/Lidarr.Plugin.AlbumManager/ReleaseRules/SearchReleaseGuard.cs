using System.Collections.Concurrent;
using NLog;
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
        private readonly Logger _logger;

        public SearchReleaseGuard(IReleaseRulesService rules, IAlbumService albumService, Logger logger)
        {
            _rules = rules;
            _albumService = albumService;
            _logger = logger;
        }

        public void Handle(CommandUpdatedEvent message)
        {
            var model = message.Command;
            if (model?.Body == null || model.Status != CommandStatus.Started)
            {
                return;
            }

            List<Album> albums;
            switch (model.Body)
            {
                case AlbumSearchCommand c:
                    albums = c.AlbumIds != null && c.AlbumIds.Any() ? _albumService.GetAlbums(c.AlbumIds) : null;
                    break;
                case ArtistSearchCommand c:
                    albums = Monitored(_albumService.GetAlbumsByArtist(c.ArtistId));
                    break;
                case MissingAlbumSearchCommand c:
                    albums = Monitored(c.ArtistId.HasValue ? _albumService.GetAlbumsByArtist(c.ArtistId.Value) : _albumService.GetAllAlbums());
                    break;
                case CutoffUnmetAlbumSearchCommand c:
                    albums = Monitored(c.ArtistId.HasValue ? _albumService.GetAlbumsByArtist(c.ArtistId.Value) : _albumService.GetAllAlbums());
                    break;
                default:
                    return;
            }

            if (!Handled.TryAdd(model.Id, 0))
            {
                return;
            }

            if (Handled.Count > 1000)
            {
                Handled.Clear();
                Handled.TryAdd(model.Id, 0);
            }

            if (albums == null || albums.Count == 0)
            {
                return;
            }

            try
            {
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

        private static List<Album> Monitored(List<Album> albums)
        {
            return albums.Where(a => a.Monitored).ToList();
        }
    }
}
