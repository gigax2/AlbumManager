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

        // Albums and artists added to Lidarr for playlist songs (MusicBrainz ids). While such an album
        // isn't monitored it is "playlist-only" (the Hide filter), as are the file-less albums of such
        // an artist. Only the plugin's own additions: an artist or album already in Lidarr isn't listed.
        public List<string> AddedAlbums { get; set; } = new List<string>();
        public List<string> AddedArtists { get; set; } = new List<string>();

        // Spotify track id -> when Add was asked: the page shows "Adding…" until the library has the
        // song or AddingFor has passed (Lidarr's refresh of a new artist takes a while).
        public Dictionary<string, DateTime> Adding { get; set; } = new Dictionary<string, DateTime>();

        public static readonly TimeSpan AddingFor = TimeSpan.FromMinutes(10);

        // Spotify track id -> the last Search for the song (PlaylistSearchService), shown on the page.
        public Dictionary<string, SongSearch> Searches { get; set; } = new Dictionary<string, SongSearch>();
    }

    public class SongSearch
    {
        // One of SearchState; Text: what the page shows ("Downloading (40%)", the reason it failed…).
        public string State { get; set; }
        public string Text { get; set; }
        public DateTime At { get; set; }

        // While downloading or importing: the slskd user and file (a run cut off by a restart goes on with it).
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string User { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string File { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public long Size { get; set; }
    }

    public static class SearchState
    {
        public const string Queued = "queued";
        public const string Searching = "searching";
        public const string Downloading = "downloading";
        public const string Importing = "importing";

        // The track has the downloaded file (checked after Lidarr's import).
        public const string Imported = "imported";

        // Not on slskd: Lidarr's search for the whole album was started.
        public const string AlbumSearch = "albumSearch";
        public const string Failed = "failed";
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

        // Not in Lidarr, but the album is, with only another version of the song (this length; another
        // mix or edit). 0: not so.
        public int OtherVersionMs { get; set; }
    }
}
