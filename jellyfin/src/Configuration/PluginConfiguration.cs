using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.HideTagged.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        // Songs and albums with this tag belong on the Albums page.
        public string AlbumTag { get; set; } = "spotify-album";

        // Songs and albums with this tag put their album artists on the artist pages.
        public string ArtistTag { get; set; } = "spotify-artist";

        // Tags that belong on none of these pages.
        public string[] OtherTags { get; set; } = { "spotify-playlist" };

        // Playlists with this tag (Spotify's "This Is <artist>", tagged by AlbumManager) are added to the
        // album list of the artist they are named after. Empty: not done.
        public string ThisIsTag { get; set; } = "spotify-this-is";

        public bool HideAlbums { get; set; } = true;

        public bool HideAlbumArtists { get; set; } = true;

        public bool HideArtists { get; set; } = true;
    }
}
