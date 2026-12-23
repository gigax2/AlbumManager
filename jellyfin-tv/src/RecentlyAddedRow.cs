using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;
using Episode = MediaBrowser.Controller.Entities.TV.Episode;
using Season = MediaBrowser.Controller.Entities.TV.Season;
using Series = MediaBrowser.Controller.Entities.TV.Series;

namespace Jellyfin.Plugin.TvHomeRows
{
    // Jellyfin shows an episode, a season or the show, depending on how much of it was added. Here it is always the show.
    public sealed class RecentlyAddedRow : IUserViewManager
    {
        private readonly IUserViewManager _jellyfin;
        private readonly ILibraryManager _library;
        private readonly ILogger<RecentlyAddedRow> _logger;

        public RecentlyAddedRow(IUserViewManager jellyfin, ILibraryManager library, ILogger<RecentlyAddedRow> logger)
        {
            _jellyfin = jellyfin;
            _library = library;
            _logger = logger;
        }

        public Folder[] GetUserViews(UserViewQuery query) => _jellyfin.GetUserViews(query);

        public UserView GetUserSubView(Guid parentId, CollectionType? type, string localizationKey, string sortName) =>
            _jellyfin.GetUserSubView(parentId, type, localizationKey, sortName);

        public List<Tuple<BaseItem, List<BaseItem>>> GetLatestItems(LatestItemsQuery request, DtoOptions options)
        {
            if (Plugin.Instance?.Configuration.WholeShowsOnly != true)
            {
                return _jellyfin.GetLatestItems(request, options);
            }

            try
            {
                return WholeShows(request, options);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not find the shows, showing Jellyfin's own Recently Added");
                return _jellyfin.GetLatestItems(request, options);
            }
        }

        private List<Tuple<BaseItem, List<BaseItem>>> WholeShows(LatestItemsQuery request, DtoOptions options)
        {
            // An app that asks for single episodes would get as many episodes as it wants shows, and so fewer shows.
            if (!request.GroupItems && request.ParentId != Guid.Empty && _library.GetItemById(request.ParentId) is IHasCollectionType { CollectionType: CollectionType.tvshows })
            {
                request = new LatestItemsQuery
                {
                    User = request.User,
                    ParentId = request.ParentId,
                    StartIndex = request.StartIndex,
                    Limit = request.Limit,
                    Fields = request.Fields,
                    IncludeItemTypes = request.IncludeItemTypes,
                    IsPlayed = request.IsPlayed,
                    GroupItems = true,
                    EnableImages = request.EnableImages,
                    ImageTypeLimit = request.ImageTypeLimit,
                    EnableImageTypes = request.EnableImageTypes
                };
            }

            var shown = new HashSet<string>();
            var row = new List<Tuple<BaseItem, List<BaseItem>>>();
            foreach (var entry in _jellyfin.GetLatestItems(request, options))
            {
                var show = entry.Item2[0] switch
                {
                    Episode episode => episode.Series,
                    Season season => season.Series,
                    Series series => series,
                    _ => null
                };

                // A user may be allowed to see an episode but not its show, because of an age rating for example.
                if (show == null || !show.IsVisible(request.User))
                {
                    row.Add(entry);
                }
                else if (shown.Add(show.GetPresentationUniqueKey()))
                {
                    row.Add(new Tuple<BaseItem, List<BaseItem>>(null!, [show]));
                }
            }

            return row;
        }
    }
}
