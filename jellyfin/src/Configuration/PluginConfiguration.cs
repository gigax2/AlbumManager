using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.HideTagged.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public string[] Tags { get; set; } = { "playlist-only" };

        public bool HideAlbums { get; set; } = true;

        public bool HideAlbumArtists { get; set; } = true;

        public bool HideArtists { get; set; } = true;

        public bool ArtistTagHides { get; set; }
    }
}
