using System.Text.RegularExpressions;
using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.ImportLists.Spotify;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Not Lidarr's Spotify validator: that one always wants the sign-in's tokens, and playlists given
    // by link don't need them (they are read with the user's own Spotify app).
    public class SpotifyPlaylistTracksSettingsValidator : AbstractValidator<SpotifyPlaylistTracksSettings>
    {
        public SpotifyPlaylistTracksSettingsValidator()
        {
            RuleFor(c => c.PlaylistIds)
                .Must((c, ids) => ids.Any() || c.PlaylistLinks.Any())
                .WithMessage("Pick a playlist (after Authenticate with Spotify) or paste a playlist link");

            RuleFor(c => c.RefreshToken).NotEmpty()
                .When(c => c.PlaylistIds.Any())
                .WithMessage("Authenticate with Spotify to sync the playlists picked above");

            RuleForEach(c => c.PlaylistLinks)
                .Must(l => SpotifyPlaylistTracksSettings.PlaylistId(l) != null)
                .WithMessage("Not a Spotify playlist link: {PropertyValue}");
            RuleFor(c => c.ClientIdOwn).NotEmpty()
                .When(c => c.PlaylistLinks.Any() && string.IsNullOrWhiteSpace(c.RefreshToken))
                .WithMessage("Playlist links are read with your own Spotify app: enter its Client ID and Secret");
            RuleFor(c => c.ClientSecret).NotEmpty()
                .When(c => !string.IsNullOrWhiteSpace(c.ClientIdOwn))
                .WithMessage("The app's Client Secret is needed too");
            RuleFor(c => c.ClientIdOwn).NotEmpty()
                .When(c => !string.IsNullOrWhiteSpace(c.ClientSecret))
                .WithMessage("The app's Client ID is needed too");

            RuleForEach(c => c.JellyfinPathMappings)
                .Must(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .WithMessage("Each mapping needs Lidarr's path and Jellyfin's path for the same folder");
        }
    }

    // Two ways to the playlists: Lidarr's Spotify sign-in (SpotifySettingsBase: tokens, the Authenticate
    // button, which goes through Lidarr's relay spotify.lidarr.audio) with the playlist picker, or links
    // to public playlists, read with the user's own Spotify app (no sign-in). Plus the Jellyfin user and
    // path mappings for the playlists in Jellyfin.
    public class SpotifyPlaylistTracksSettings : SpotifySettingsBase<SpotifyPlaylistTracksSettings>
    {
        private static readonly Regex Link = new Regex(
            @"^(?:https?://open\.spotify\.com/(?:[a-z-]+/)?playlist/|spotify:playlist:)?([A-Za-z0-9]{22})(?:[/?#].*)?$",
            RegexOptions.Compiled);

        protected override AbstractValidator<SpotifyPlaylistTracksSettings> Validator => new SpotifyPlaylistTracksSettingsValidator();

        public SpotifyPlaylistTracksSettings()
        {
            PlaylistIds = Array.Empty<string>();
            PlaylistLinks = Array.Empty<string>();
            JellyfinPathMappings = Array.Empty<KeyValuePair<string, string>>();
            DeleteRemovedSongs = true;
            CheckHours = 24;
        }

        public override string Scope => "playlist-read-private";

        [FieldDefinition(1, Label = "Playlists", Type = FieldType.Playlist,
            HelpText = "Your playlists, after Authenticate with Spotify (below). Synced track by track: the songs are added, not their whole albums.")]
        public IEnumerable<string> PlaylistIds { get; set; }

        [FieldDefinition(2, Label = "Playlist Links", Type = FieldType.Tag,
            HelpText = "Paste a playlist link (Share → Copy link to playlist), read with your own Spotify app below. Since 2026 Spotify only serves such apps while their owner has Premium, and only for playlists you own: prefer Playlists above.")]
        public IEnumerable<string> PlaylistLinks { get; set; }

        // Not "ClientId": SpotifySettingsBase.ClientId is Lidarr's own app, which the sign-in uses.
        [FieldDefinition(3, Label = "Spotify Client ID", Type = FieldType.Textbox,
            HelpText = "For playlist links: your own app from developer.spotify.com (Create app; any redirect URI, e.g. https://localhost/; Web API).")]
        public string ClientIdOwn { get; set; }

        [FieldDefinition(4, Label = "Spotify Client Secret", Type = FieldType.Password, Privacy = PrivacyLevel.ApiKey)]
        public string ClientSecret { get; set; }

        // Jellyfin's address and API key come from Lidarr's Emby / Jellyfin connection (Settings → Connect).
        [FieldDefinition(5, Label = "Jellyfin User", Type = FieldType.Textbox,
            HelpText = "Who owns the Jellyfin playlists (made through your Emby / Jellyfin connection under Settings → Connect; Jellyfin only, not Emby). Empty: the first administrator.")]
        public string JellyfinUser { get; set; }

        [FieldDefinition(6, Label = "Jellyfin Path Mappings", Type = FieldType.KeyValueList,
            HelpText = "When Jellyfin sees the music under another path: Lidarr's path (e.g. /music) and Jellyfin's (e.g. /media/music).")]
        public IEnumerable<KeyValuePair<string, string>> JellyfinPathMappings { get; set; }

        [FieldDefinition(7, Label = "Delete Removed Songs", Type = FieldType.Checkbox,
            HelpText = "When a song leaves the playlists, delete its file if Add brought it in (not when its album is monitored, another playlist has the song, or the file was in your library before), and remove the albums and artists Add brought in that no playlist needs any more (unless monitored or with files).")]
        public bool DeleteRemovedSongs { get; set; }

        [FieldDefinition(8, Label = "Check Spotify Every", Type = FieldType.Number, Unit = "hours",
            HelpText = "The playlists are saved locally; Spotify is asked for changes only this often (0: at every Import List Sync). Sync on the Playlists page asks right away.")]
        public int CheckHours { get; set; }

        // The playlist id in a link (open.spotify.com/playlist/<id>?si=…, spotify:playlist:<id>, or the id).
        public static string PlaylistId(string link)
        {
            var m = Link.Match((link ?? string.Empty).Trim());
            return m.Success ? m.Groups[1].Value : null;
        }
    }
}
