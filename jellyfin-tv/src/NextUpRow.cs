using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;

namespace Jellyfin.Plugin.TvHomeRows
{
    // Jellyfin continues a show after its furthest watched episode. Here, the first unwatched episode before
    // that one takes its place.
    public sealed class NextUpRow : ITVSeriesManager
    {
        private readonly ITVSeriesManager _jellyfin;
        private readonly ILibraryManager _library;
        private readonly IUserDataManager _userData;
        private readonly IDbContextFactory<JellyfinDbContext> _database;
        private readonly ILogger<NextUpRow> _logger;

        public NextUpRow(ITVSeriesManager jellyfin, ILibraryManager library, IUserDataManager userData, IDbContextFactory<JellyfinDbContext> database, ILogger<NextUpRow> logger)
        {
            _jellyfin = jellyfin;
            _library = library;
            _userData = userData;
            _database = database;
            _logger = logger;
        }

        // An episode file as the database has it. Reading only this is much faster than loading the episodes.
        private sealed record EpisodeRow(string Show, Guid Id, int? Season, int? Number, bool IsOtherVersion, bool Watched, DateTime? LastPlayed);

        public QueryResult<BaseItem> GetNextUp(NextUpQuery query, DtoOptions options) =>
            Change(query, q => _jellyfin.GetNextUp(q, options));

        public QueryResult<BaseItem> GetNextUp(NextUpQuery request, BaseItem[] parentsFolders, DtoOptions options) =>
            Change(request, q => _jellyfin.GetNextUp(q, parentsFolders, options));

        private QueryResult<BaseItem> Change(NextUpQuery query, Func<NextUpQuery, QueryResult<BaseItem>> jellyfin)
        {
            if (Plugin.Instance?.Configuration.MissedEpisodesFirst != true)
            {
                return jellyfin(query);
            }

            try
            {
                return WithMissed(query, jellyfin);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not look for missed episodes, showing Jellyfin's own Next Up");
                return jellyfin(query);
            }
        }

        private QueryResult<BaseItem> WithMissed(NextUpQuery query, Func<NextUpQuery, QueryResult<BaseItem>> jellyfin)
        {
            var user = query.User;

            // All shows, also those whose next episode is already started: their missed episode may not be.
            var all = jellyfin(new NextUpQuery
            {
                User = user,
                ParentId = query.ParentId,
                SeriesId = query.SeriesId,
                EnableImageTypes = query.EnableImageTypes,
                EnableTotalRecordCount = false,
                NextUpDateCutoff = query.NextUpDateCutoff,
                EnableResumable = true,
                EnableRewatching = query.EnableRewatching
            }).Items.OfType<Episode>().ToList();
            var shows = EpisodesOf(all.Select(e => e.SeriesPresentationUniqueKey), user);

            // Jellyfin sorts by when the furthest watched episode was watched. A show would then stay where it is
            // while its missed episodes are watched.
            var shown = all.OrderByDescending(e => shows[e.SeriesPresentationUniqueKey ?? string.Empty].Max(row => row.LastPlayed) ?? DateTime.MinValue)
                // With rewatching on, the list also has watched episodes. Those stay as they are.
                .Select(e => query.EnableRewatching && AnyVersion(e, user, d => d.Played) ? e : Missed(e, shows[e.SeriesPresentationUniqueKey ?? string.Empty], user) ?? e)
                .DistinctBy(e => e.Id);

            // Started episodes are in Continue Watching.
            if (!query.EnableResumable)
            {
                shown = shown.Where(e => !AnyVersion(e, user, d => d.PlaybackPositionTicks > 0));
            }

            var total = 0;
            if (query.EnableTotalRecordCount)
            {
                shown = shown.ToList();
                total = shown.Count();
            }

            shown = shown.Skip(query.StartIndex ?? 0);
            if (query.Limit > 0)
            {
                shown = shown.Take(query.Limit.Value);
            }

            return new QueryResult<BaseItem>(query.StartIndex, total, shown.ToArray());
        }

        private ILookup<string, EpisodeRow> EpisodesOf(IEnumerable<string?> shows, User user)
        {
            var keys = shows.OfType<string>().Distinct().ToArray();
            var type = typeof(Episode).FullName;
            using var database = _database.CreateDbContext();
            return database.BaseItems.AsNoTracking()
                .Where(e => e.Type == type && !e.IsVirtualItem && e.SeriesPresentationUniqueKey != null && keys.Contains(e.SeriesPresentationUniqueKey))
                .Select(e => new EpisodeRow(
                    e.SeriesPresentationUniqueKey!,
                    e.Id,
                    e.ParentIndexNumber,
                    e.IndexNumber,
                    e.PrimaryVersionId != null,
                    e.UserData!.Any(d => d.UserId == user.Id && d.Played),
                    e.UserData!.Where(d => d.UserId == user.Id).Max(d => d.LastPlayedDate)))
                .AsEnumerable()
                .ToLookup(row => row.Show);
        }

        private Episode? Missed(Episode next, IEnumerable<EpisodeRow> show, User user)
        {
            // Specials and files without a number have no place among the others.
            var episodes = show.Where(row => row.Season > 0 && row.Number != null)
                .OrderBy(row => row.Season).ThenBy(row => row.Number).ThenBy(row => row.IsOtherVersion).ToList();
            var watched = episodes.Where(row => row.Watched).ToList();
            return episodes
                .Where(row => !row.Watched)
                .TakeWhile(row => IsBefore(row, next))
                .Where(row => !IsWatched(row, watched))
                .Select(row => _library.GetItemById<Episode>(row.Id, user))
                .FirstOrDefault(episode => episode != null);
        }

        // Another file of the same episode was watched, or a double episode that contains it.
        private bool IsWatched(EpisodeRow row, List<EpisodeRow> watched)
        {
            var last = watched.LastOrDefault(w => w.Season == row.Season && w.Number <= row.Number);
            return last != null && (last.Number == row.Number || _library.GetItemById<Episode>(last.Id)?.IndexNumberEnd >= row.Number);
        }

        private bool IsBefore(EpisodeRow row, Episode next)
        {
            if (next.ParentIndexNumber != 0)
            {
                return row.Season < next.ParentIndexNumber || (row.Season == next.ParentIndexNumber && row.Number < next.IndexNumber);
            }

            // The next one is a special that airs between the episodes.
            return _library.GetItemById<Episode>(row.Id) is { } episode &&
                _library.Sort([next, episode], null, [(ItemSortBy.AiredEpisodeOrder, SortOrder.Ascending)]).First().Id == episode.Id;
        }

        private bool AnyVersion(Episode episode, User user, Func<UserItemData, bool> test) =>
            episode.GetAllVersions().Any(v => _userData.GetUserData(user, v) is { } data && test(data));
    }
}
