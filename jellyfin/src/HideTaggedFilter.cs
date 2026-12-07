using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HideTagged
{
    // Changes the answers to the requests behind the three pages. Requests made with an API key (other
    // programs, which need to see everything) are left alone, as are searches, favourites, requests for
    // particular items or for one artist's albums, and pages filtered by one of the tags.
    public sealed class HideTaggedFilter : IAsyncActionFilter
    {
        private readonly HiddenItems _hidden;
        private readonly ILibraryManager _library;
        private readonly IDtoService _dto;
        private readonly IUserManager _users;
        private readonly ILogger<HideTaggedFilter> _logger;

        public HideTaggedFilter(HiddenItems hidden, ILibraryManager library, IDtoService dto, IUserManager users, ILogger<HideTaggedFilter> logger)
        {
            _hidden = hidden;
            _library = library;
            _dto = dto;
            _users = users;
            _logger = logger;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var config = Plugin.Instance?.Configuration;
            if (config != null && !string.IsNullOrWhiteSpace(config.ThisIsTag) && !IsApiKey(context) &&
                context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Items" } listing &&
                listing.ActionName.StartsWith("GetItems", StringComparison.Ordinal) && ArtistAlbums(context.ActionArguments) is Guid artistId)
            {
                await AddPlaylist(context, next, config.ThisIsTag.Trim(), artistId);
                return;
            }

            var rules = config == null ? null : TagRules.Of(config);
            if (config == null || rules == null || rules.All.Length == 0 || context.ActionDescriptor is not ControllerActionDescriptor action ||
                IsApiKey(context) || !Browsing(context.ActionArguments, rules.All))
            {
                await next();
                return;
            }

            if (action.ControllerName == "Items" && action.ActionName.StartsWith("GetItems", StringComparison.Ordinal))
            {
                if (config.HideAlbums && AlbumList(context.ActionArguments))
                {
                    Exclude(context.ActionArguments, rules);
                }

                await next();
                return;
            }

            var albumArtists = action.ActionName == "GetAlbumArtists";
            if (action.ControllerName != "Artists" || (!albumArtists && action.ActionName != "GetArtists") ||
                !(albumArtists ? config.HideAlbumArtists : config.HideArtists))
            {
                await next();
                return;
            }

            await FilterArtists(context, next, rules, albumArtists);
        }

        // The list of one artist's albums, as an app asks for it (albums with this album artist).
        private static Guid? ArtistAlbums(IDictionary<string, object?> args) =>
            AlbumList(args) && args.TryGetValue("albumArtistIds", out var ids) && ids is Guid[] { Length: 1 } one &&
            !args.TryGetValue("searchTerm", out var term) | (term is null or "") ? one[0] : null;

        // The playlist "This Is <artist>" tagged by AlbumManager is added to the first page of that list.
        private async Task AddPlaylist(ActionExecutingContext context, ActionExecutionDelegate next, string tag, Guid artistId)
        {
            var args = context.ActionArguments;
            var done = await next();
            try
            {
                if (done.Result is not ObjectResult { Value: QueryResult<BaseItemDto> result } || (args.TryGetValue("startIndex", out var s) && s is int start && start > 0))
                {
                    return;
                }

                var artist = _library.GetItemById(artistId);
                if (artist == null)
                {
                    return;
                }

                var wanted = HiddenItems.Key("This Is " + artist.Name);
                var playlist = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Playlist }, Recursive = true })
                    .FirstOrDefault(p => p.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) && HiddenItems.Key(p.Name) == wanted);
                if (playlist == null || result.Items.Any(i => i.Id == playlist.Id))
                {
                    return;
                }

                var userId = args.TryGetValue("userId", out var u) && u is Guid given ? given
                    : Guid.TryParse(context.HttpContext.User.Claims.FirstOrDefault(c => c.Type == "Jellyfin-UserId")?.Value, out var claimed) ? claimed : Guid.Empty;
                var user = userId == Guid.Empty ? null : _users.GetUserById(userId);
                var dto = _dto.GetBaseItemDto(playlist, new DtoOptions(), user);
                result.Items = result.Items.Prepend(dto).ToArray();
                result.TotalRecordCount++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hide Tagged: could not add the playlist to the artist's albums");
            }
        }

        private static bool IsApiKey(ActionExecutingContext context) =>
            context.HttpContext.User.Claims.Any(c => c.Type == "Jellyfin-IsApiKey" && string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase));

        // A page of the library, as opposed to a lookup.
        private static bool Browsing(IDictionary<string, object?> args, string[] hidden)
        {
            bool Has(string name) => args.TryGetValue(name, out var v) && v switch
            {
                null => false,
                string s => s.Length > 0,
                ICollection c => c.Count > 0,
                _ => true
            };

            return !new[] { "searchTerm", "ids", "artistIds", "albumArtistIds", "contributingArtistIds", "albumIds", "person", "personIds" }.Any(Has) &&
                   !(args.TryGetValue("isFavorite", out var favorite) && favorite is true) &&
                   !(args.TryGetValue("filters", out var filters) && filters is IEnumerable f && f.Cast<object>().Any(x => x.ToString() == "IsFavorite")) &&
                   !(args.TryGetValue("tags", out var tags) && tags is IEnumerable<string> t && t.Intersect(hidden, StringComparer.OrdinalIgnoreCase).Any());
        }

        private static bool SortedRandomly(IDictionary<string, object?> args) =>
            args.TryGetValue("sortBy", out var sort) && sort is IEnumerable values && values.Cast<object>().Any(x => x.ToString() == "Random");

        private static bool AlbumList(IDictionary<string, object?> args) =>
            args.TryGetValue("includeItemTypes", out var types) && types is BaseItemKind[] kinds &&
            kinds.Length == 1 && kinds[0] == BaseItemKind.MusicAlbum;

        // Left out by the database query, so paging and counts stay right.
        private void Exclude(IDictionary<string, object?> args, TagRules rules)
        {
            var before = args.TryGetValue("excludeItemIds", out var v) && v is Guid[] ids ? ids : Array.Empty<Guid>();
            args["excludeItemIds"] = before.Concat(_hidden.For(rules).Albums).ToArray();
        }

        // The artist requests can't exclude items: the whole list is asked for, thinned out and paged here.
        private async Task FilterArtists(ActionExecutingContext context, ActionExecutionDelegate next, TagRules rules, bool albumArtists)
        {
            var args = context.ActionArguments;
            var start = args.TryGetValue("startIndex", out var s) ? s as int? : null;
            var limit = args.TryGetValue("limit", out var l) ? l as int? : null;
            args["startIndex"] = null;
            args["limit"] = null;

            var done = await next();
            if (done.Result is not ObjectResult { Value: QueryResult<BaseItemDto> result })
            {
                if (done.Exception == null)
                {
                    _logger.LogWarning("Hide Tagged: unexpected answer to an artist list, nothing hidden");
                }

                return;
            }

            var snapshot = _hidden.For(rules);
            var names = albumArtists ? snapshot.AlbumArtists : snapshot.Artists;
            // Sorted randomly, Jellyfin's whole list names artists several times: once each, shuffled again
            // so that those named more often don't come first.
            var shown = result.Items.Where(i => !names.Contains(HiddenItems.Key(i.Name))).DistinctBy(i => i.Id).ToArray();
            if (SortedRandomly(args))
            {
                Random.Shared.Shuffle(shown);
            }

            IEnumerable<BaseItemDto> page = shown.Skip(start ?? 0);
            if (limit > 0)
            {
                page = page.Take(limit.Value);
            }

            result.Items = page.ToArray();
            result.TotalRecordCount = shown.Length;
            result.StartIndex = start ?? 0;
        }
    }
}
