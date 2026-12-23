using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TvHomeRows.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public bool MissedEpisodesFirst { get; set; } = true;

        public bool WholeShowsOnly { get; set; } = true;
    }
}
