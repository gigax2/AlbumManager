using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.ImportLists.Spotify;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // Not Lidarr's Spotify validator: its messages and the Jellyfin mappings differ.
    public class SpotifyPlaylistTracksSettingsValidator : AbstractValidator<SpotifyPlaylistTracksSettings>
    {
        public SpotifyPlaylistTracksSettingsValidator()
        {
            RuleFor(c => c.RefreshToken).NotEmpty()
                .WithMessage("Authenticate with Spotify, then pick the playlists");
            RuleFor(c => c.PlaylistIds).NotEmpty()
                .When(c => !string.IsNullOrWhiteSpace(c.RefreshToken))
                .WithMessage("Pick a playlist");

            RuleForEach(c => c.JellyfinPathMappings)
                .Must(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                .WithMessage("Each mapping needs Lidarr's path and Jellyfin's path for the same folder");
        }
    }

    // Lidarr's Spotify sign-in (SpotifySettingsBase: tokens, the Authenticate button, which goes
    // through Lidarr's relay spotify.lidarr.audio) with the playlist picker, plus the Jellyfin user and
    // path mappings for the playlists in Jellyfin.
    public class SpotifyPlaylistTracksSettings : SpotifySettingsBase<SpotifyPlaylistTracksSettings>
    {
        protected override AbstractValidator<SpotifyPlaylistTracksSettings> Validator => new SpotifyPlaylistTracksSettingsValidator();

        public SpotifyPlaylistTracksSettings()
        {
            PlaylistIds = Array.Empty<string>();
            JellyfinPathMappings = Array.Empty<KeyValuePair<string, string>>();
            DeleteRemovedSongs = true;
            CheckHours = 24;
        }

        public override string Scope => "playlist-read-private";

        [FieldDefinition(1, Label = "Playlists", Type = FieldType.Playlist,
            HelpText = "Your playlists, after Authenticate with Spotify (below). Synced track by track: the songs are added, not their whole albums.")]
        public IEnumerable<string> PlaylistIds { get; set; }

        // Jellyfin's address and API key come from Lidarr's Emby / Jellyfin connection (Settings → Connect).
        [FieldDefinition(2, Label = "Jellyfin User", Type = FieldType.Textbox,
            HelpText = "Who owns the Jellyfin playlists (made through your Emby / Jellyfin connection under Settings → Connect; Jellyfin only, not Emby). Empty: the first administrator.")]
        public string JellyfinUser { get; set; }

        [FieldDefinition(3, Label = "Jellyfin Path Mappings", Type = FieldType.KeyValueList,
            HelpText = "When Jellyfin sees the music under another path: Lidarr's path (e.g. /music) and Jellyfin's (e.g. /media/music).")]
        public IEnumerable<KeyValuePair<string, string>> JellyfinPathMappings { get; set; }

        [FieldDefinition(4, Label = "Delete Removed Songs", Type = FieldType.Checkbox,
            HelpText = "When a song leaves the playlists, delete its file if a playlist search brought it in (not when its album is monitored, another playlist has the song, or the file was in your library before), and remove the albums and artists added for playlist songs that no playlist needs any more (unless monitored or with files).")]
        public bool DeleteRemovedSongs { get; set; }

        [FieldDefinition(5, Label = "Check Spotify Every", Type = FieldType.Number, Unit = "hours",
            HelpText = "The playlists are saved locally; Spotify is asked for changes only this often (0: at every Import List Sync). Sync on the Playlists page asks right away.")]
        public int CheckHours { get; set; }
    }
}
