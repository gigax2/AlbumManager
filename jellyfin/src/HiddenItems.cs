using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.HideTagged.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.HideTagged
{
    // The tags in force. A song or album with none of them is "untagged" and shown everywhere.
    public sealed record TagRules(string Album, string Artist, string[] All)
    {
        public static TagRules Of(PluginConfiguration config)
        {
            var album = (config.AlbumTag ?? string.Empty).Trim();
            var artist = (config.ArtistTag ?? string.Empty).Trim();
            var all = (config.OtherTags ?? Array.Empty<string>()).Select(t => t.Trim()).Append(album).Append(artist)
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return new TagRules(album, artist, all);
        }

        public string Key => string.Join("\n", All.Prepend(Artist).Prepend(Album));
    }

    // What the tags hide. The Albums page shows an album that has a song with the album tag or an untagged
    // song. The artist pages show an artist who has an untagged song or album, or who has the artist tag and
    // is the album artist of a song or album with it. An artist's own tag alone hides or shows only an
    // artist without songs or albums: Jellyfin can give an artist the tags of its albums. Worked out from
    // the whole library and kept until the library changes.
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

        public Snapshot For(TagRules rules)
        {
            lock (_lock)
            {
                var version = Volatile.Read(ref _version);
                if (_snapshot == null || _snapshot.Version != version || _snapshot.Rules != rules.Key)
                {
                    _snapshot = Build(rules, version);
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

        private Snapshot Build(TagRules rules, int version)
        {
            var all = new HashSet<string>(rules.All, StringComparer.OrdinalIgnoreCase);
            bool Untagged(BaseItem item) => !item.Tags.Any(all.Contains);
            static bool Has(BaseItem item, string tag) => item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase);

            // Key -> whether something seen so far puts it on its page.
            var albums = new Dictionary<Guid, bool>();
            var artists = new Dictionary<string, bool>();
            var albumArtists = new Dictionary<string, bool>();
            static void See<T>(Dictionary<T, bool> seen, T key, bool shown)
                where T : notnull
                => seen[key] = shown || (seen.TryGetValue(key, out var before) && before);

            // Artists whose own entry has the artist tag. Others named as album artist of such music (a
            // followed artist's soundtrack filed under "Various Artists") don't come with it.
            var entries = Items(BaseItemKind.MusicArtist);
            var tagged = entries.Where(a => Has(a, rules.Artist)).Select(a => Key(a.Name)).ToHashSet();

            // Per album, from its songs: whether one is untagged, one has the artist tag, and whom they name.
            var songsOf = new Dictionary<Guid, AlbumSongs>();

            foreach (var song in Items(BaseItemKind.Audio).OfType<Audio>())
            {
                var untagged = Untagged(song);
                var followed = Has(song, rules.Artist);
                var names = song.Artists.Select(Key).ToList();
                var albumNames = song.AlbumArtists.Select(Key).ToList();
                if (song.AlbumEntity is MusicAlbum album)
                {
                    See(albums, album.Id, untagged || Has(song, rules.Album));
                    if (!songsOf.TryGetValue(album.Id, out var of))
                    {
                        songsOf[album.Id] = of = new AlbumSongs();
                    }

                    of.Untagged |= untagged;
                    of.Followed |= followed;
                    of.Artists.UnionWith(names.Concat(albumNames));
                    of.AlbumArtists.UnionWith(albumNames);
                }

                foreach (var name in names)
                {
                    See(artists, name, untagged);
                }

                foreach (var name in albumNames)
                {
                    See(artists, name, untagged || (followed && tagged.Contains(name)));
                    See(albumArtists, name, untagged || (followed && tagged.Contains(name)));
                }
            }

            foreach (var album in Items(BaseItemKind.MusicAlbum).OfType<MusicAlbum>())
            {
                var hasSongs = songsOf.TryGetValue(album.Id, out var of);
                of ??= new AlbumSongs { Untagged = Untagged(album), Followed = Has(album, rules.Artist) };
                See(albums, album.Id, Has(album, rules.Album) || (!hasSongs && of.Untagged));

                // An album may name artists its songs don't: such an artist has what the album has.
                var albumNames = album.AlbumArtists.Select(Key).ToList();
                foreach (var name in albumNames.Where(n => !of.AlbumArtists.Contains(n)))
                {
                    See(artists, name, of.Untagged || (of.Followed && tagged.Contains(name)));
                    See(albumArtists, name, of.Untagged || (of.Followed && tagged.Contains(name)));
                }

                foreach (var name in album.Artists.Select(Key).Where(n => !of.Artists.Contains(n) && !albumNames.Contains(n)))
                {
                    See(artists, name, of.Untagged);
                }
            }

            var alone = entries.Where(a => !Untagged(a) && !Has(a, rules.Artist)).Select(a => Key(a.Name)).ToList();
            HashSet<string> Hidden(Dictionary<string, bool> content)
            {
                var hidden = content.Where(a => !a.Value).Select(a => a.Key).ToHashSet();
                hidden.UnionWith(alone.Where(a => !content.ContainsKey(a)));
                return hidden;
            }

            return new Snapshot(rules.Key, version, albums.Where(a => !a.Value).Select(a => a.Key).ToArray(), Hidden(artists), Hidden(albumArtists));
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

        public sealed record Snapshot(string Rules, int Version, Guid[] Albums, HashSet<string> Artists, HashSet<string> AlbumArtists);

        private sealed class AlbumSongs
        {
            public bool Untagged;
            public bool Followed;
            public readonly HashSet<string> Artists = new HashSet<string>();
            public readonly HashSet<string> AlbumArtists = new HashSet<string>();
        }
    }
}
