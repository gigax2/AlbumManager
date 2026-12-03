namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // What the plugin keeps about the synced playlists (PlaylistStore saves it as JSON in Lidarr's
    // app data folder). Lidarr itself only knows albums, so the playlists, their tracks and where each
    // track stands in the library live here.
    public class PlaylistData
    {
        public List<StoredPlaylist> Playlists { get; set; } = new List<StoredPlaylist>();

        // Spotify id (album or artist) -> MusicBrainz id from Lidarr's metadata server, so a sync only
        // asks for ids it hasn't seen. "0": the server has no match (asked again after a week).
        public Dictionary<string, SpotifyMapping> SpotifyMap { get; set; } = new Dictionary<string, SpotifyMapping>();

        // Jellyfin playlists of playlists no longer synced: deleted at the next Jellyfin update, and only
        // dropped from here once Jellyfin confirms (it may be down, or the connection gone for a while).
        public List<string> JellyfinDeletes { get; set; } = new List<string>();
    }

    public class SpotifyMapping
    {
        public string Mbid { get; set; }
        public DateTime At { get; set; }
    }

    public class StoredPlaylist
    {
        public string SpotifyId { get; set; }

        // The import list (Settings → Import Lists) the playlist comes from.
        public int ListId { get; set; }
        public string Name { get; set; }
        public string Owner { get; set; }
        public string Description { get; set; }
        public string ImageUrl { get; set; }
        public string SnapshotId { get; set; }
        public DateTime? SyncedAt { get; set; }
        public string SyncError { get; set; }
        public List<PlaylistEntry> Tracks { get; set; } = new List<PlaylistEntry>();

        public JellyfinState Jellyfin { get; set; } = new JellyfinState();
    }

    public class JellyfinState
    {
        public string PlaylistId { get; set; }

        // The item ids last sent, in order: unchanged lists aren't sent again.
        public List<string> ItemIds { get; set; } = new List<string>();
        public string Name { get; set; }
        public DateTime? SyncedAt { get; set; }
        public string Error { get; set; }

        // Files on disk that Jellyfin doesn't list yet (not scanned, or a wrong path mapping).
        public int NotFound { get; set; }
    }

    public static class EntryStatus
    {
        // A file in the library has this song (on the matched album or another one of the artist).
        public const string OnDisk = "onDisk";

        // The album is in Lidarr, the track has no file yet.
        public const string Missing = "missing";

        // The artist or the album isn't in Lidarr.
        public const string NotInLibrary = "notInLibrary";

        // Lidarr's metadata has no match for the Spotify album or artist.
        public const string Unmapped = "unmapped";

        // A local file or a track Spotify no longer offers: nothing to look for.
        public const string Unavailable = "unavailable";
    }

    public class PlaylistEntry
    {
        // From Spotify.
        public string SpotifyId { get; set; }
        public string Title { get; set; }
        public List<string> Artists { get; set; } = new List<string>();
        public string Album { get; set; }
        public string AlbumSpotifyId { get; set; }
        public string AlbumType { get; set; }
        public string AlbumArtist { get; set; }
        public string AlbumArtistSpotifyId { get; set; }
        public string Isrc { get; set; }
        public int DurationMs { get; set; }
        public int DiscNumber { get; set; }
        public int TrackNumber { get; set; }
        public DateTime? AddedAt { get; set; }
        public bool Local { get; set; }

        // MusicBrainz ids (Lidarr's metadata server).
        public string ArtistMbid { get; set; }
        public string AlbumMbid { get; set; }

        // Where it stands in Lidarr (PlaylistResolver).
        public string Status { get; set; }
        public int ArtistId { get; set; }
        public int AlbumId { get; set; }
        public int TrackId { get; set; }
        public int TrackFileId { get; set; }
        public string Path { get; set; }

        // The file is on another album than the one Spotify lists (another edition, a compilation...).
        public bool OtherAlbum { get; set; }
    }
}
