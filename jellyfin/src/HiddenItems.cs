using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.HideTagged
{
    // What the tags hide: an album that carries one of them or whose songs all do, and an artist whose songs and
    // albums are all hidden that way. An artist's own tag only counts for an artist with neither, unless
    // asked for: Jellyfin can give an artist the tags of its albums, even of one among many. Worked out
    // from the whole library and kept until the library changes.
    public sealed class HiddenItems
    {
        private readonly ILibraryManager _library;
        private readonly object _lock = new object();
        private Snapshot? _snapshot;
        private int _version;

        public HiddenItems(ILibraryManager library)
        {
            _library = library;
            _library.ItemAdded += Changed;
            _library.ItemUpdated += Changed;
            _library.ItemRemoved += Changed;
        }

        public Snapshot For(IReadOnlyCollection<string> tags, bool artistTagHides)
        {
            lock (_lock)
            {
                var version = Volatile.Read(ref _version);
                if (_snapshot == null || _snapshot.Version != version || _snapshot.ArtistTagHides != artistTagHides ||
                    !_snapshot.Tags.SequenceEqual(tags, StringComparer.OrdinalIgnoreCase))
                {
                    _snapshot = Build(tags.ToArray(), artistTagHides, version);
                }

                return _snapshot;
            }
        }

        private void Changed(object? sender, ItemChangeEventArgs e)
        {
            if (e.Item is Audio || e.Item is MusicAlbum || e.Item is MusicArtist)
            {
                Interlocked.Increment(ref _version);
            }
        }

        private Snapshot Build(string[] tags, bool artistTagHides, int version)
        {
            var wanted = new HashSet<string>(tags, StringComparer.OrdinalIgnoreCase);
            bool Tagged(BaseItem item) => item.Tags.Any(wanted.Contains);

            // Key -> true while every song seen so far carries one of the tags.
            var albums = new Dictionary<Guid, bool>();
            var artists = new Dictionary<string, bool>();
            var albumArtists = new Dictionary<string, bool>();
            static void See<T>(Dictionary<T, bool> all, T key, bool tagged)
                where T : notnull
                => all[key] = tagged && (!all.TryGetValue(key, out var before) || before);

            foreach (var song in Items(BaseItemKind.Audio).OfType<Audio>())
            {
                var tagged = Tagged(song);
                if (song.AlbumEntity is MusicAlbum album)
                {
                    See(albums, album.Id, tagged);
                }

                foreach (var name in song.Artists.Concat(song.AlbumArtists))
                {
                    See(artists, Key(name), tagged);
                }

                foreach (var name in song.AlbumArtists)
                {
                    See(albumArtists, Key(name), tagged);
                }
            }

            var albumItems = Items(BaseItemKind.MusicAlbum).OfType<MusicAlbum>().ToList();
            var hiddenAlbums = albums.Where(a => a.Value).Select(a => a.Key).ToHashSet();
            hiddenAlbums.UnionWith(albumItems.Where(Tagged).Select(a => a.Id));

            // An album may name album artists its songs don't: such an artist has what the album has.
            foreach (var album in albumItems)
            {
                var hidden = hiddenAlbums.Contains(album.Id);
                foreach (var name in album.Artists.Concat(album.AlbumArtists))
                {
                    See(artists, Key(name), hidden);
                }

                foreach (var name in album.AlbumArtists)
                {
                    See(albumArtists, Key(name), hidden);
                }
            }

            var taggedArtists = Items(BaseItemKind.MusicArtist).Where(Tagged).Select(a => Key(a.Name)).ToList();
            HashSet<string> Hidden(Dictionary<string, bool> content)
            {
                var hidden = content.Where(a => a.Value).Select(a => a.Key).ToHashSet();
                hidden.UnionWith(taggedArtists.Where(a => artistTagHides || !content.ContainsKey(a)));
                return hidden;
            }

            return new Snapshot(tags, artistTagHides, version, hiddenAlbums.ToArray(), Hidden(artists), Hidden(albumArtists));
        }

        private IReadOnlyList<BaseItem> Items(BaseItemKind kind) =>
            _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { kind }, Recursive = true });

        // An artist's name as songs and artist entries may spell it differently: letters and digits only,
        // without case and accents.
        public static string Key(string? name)
        {
            var text = (name ?? string.Empty).Normalize(NormalizationForm.FormD);
            var key = new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            return key.Length > 0 ? key : text.ToLower(CultureInfo.InvariantCulture);
        }

        public sealed record Snapshot(string[] Tags, bool ArtistTagHides, int Version, Guid[] Albums, HashSet<string> Artists, HashSet<string> AlbumArtists);
    }
}
