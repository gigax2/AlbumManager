using FluentValidation.Results;
using NzbDrone.Core.Notifications;

namespace Lidarr.Plugin.AlbumManager.Rules
{
    // A "Connect" provider used only as a settings holder: each entry is one release rule,
    // scoped to artists by Lidarr's standard Tags field. It never sends anything.
    // The "On Artist Add" trigger doubles as the rule's on/off switch.
    public class ReleaseRules : NotificationBase<ReleaseRulesSettings>
    {
        public override string Name => "Release Rules (AlbumManager)";

        // The README's release rules section. Lidarr's UI doesn't use this (its "More Info" links point to
        // its wiki, built from the implementation name); albummanager.js rewrites those links to this one.
        public override string Link => AlbumManagerPlugin.RepositoryUrl + "#release-rules";

        public override ValidationResult Test()
        {
            return new ValidationResult();
        }

        public override void OnArtistAdd(ArtistAddMessage message)
        {
        }
    }
}
