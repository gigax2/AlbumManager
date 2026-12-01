using System.Reflection;
using NzbDrone.Core.Plugins;

namespace Lidarr.Plugin.AlbumManager
{
    // Picked up automatically by Lidarr's container; makes the plugin show in System -> Plugins.
    // Owner/Name come from the build (see PluginOwner/PluginRepo in the .csproj) so they match the
    // GitHub repository the release was published from.
    public class AlbumManagerPlugin : NzbDrone.Core.Plugins.Plugin
    {
        public override string Name => Metadata("PluginRepo", "AlbumManager");
        public override string Owner => Metadata("PluginOwner", "local");
        public override string GithubUrl => RepositoryUrl;

        // The GitHub repository this build was published from (also the release rules' info link).
        internal static string RepositoryUrl => $"https://github.com/{Metadata("PluginOwner", "local")}/{Metadata("PluginRepo", "AlbumManager")}";

        private static string Metadata(string key, string fallback) =>
            typeof(AlbumManagerPlugin).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == key)?.Value is { Length: > 0 } value ? value : fallback;
    }
}
