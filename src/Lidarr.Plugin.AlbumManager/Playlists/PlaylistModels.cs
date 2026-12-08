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

        // Playlist (Spotify id) -> what its Delete button was told about the files, for the sync that
        // drops it.
        public Dictionary<string, PlaylistDeleteChoice> DeleteChoices { get; set; } = new Dictionary<string, PlaylistDeleteChoice>();

        // Albums and artists added to Lidarr for playlist songs (MusicBrainz ids). While such an album
        // isn't monitored it is "playlist-only" (the Hide filter), as are the file-less albums of such
        // an artist. Only the plugin's own additions: an artist or album already in Lidarr isn't listed.
        public List<string> AddedAlbums { get; set; } = new List<string>();
        public List<string> AddedArtists { get; set; } = new List<string>();

        // Import list id -> what that Spotify Saved Albums or Followed Artists list holds (SpotifyLibrary).
        public Dictionary<int, SpotifyLibraryList> SpotifyLists { get; set; } = new Dictionary<int, SpotifyLibraryList>();

        // Import list id -> the Spotify user it was last seen signed in as (SpotifySignInShare).
        public Dictionary<int, string> SpotifyAccounts { get; set; } = new Dictionary<int, string>();

        // Spotify artist id (of a followed artist) -> Spotify's "This Is <artist>" playlist, once looked for.
        public Dictionary<string, ThisIsPlaylist> ThisIs { get; set; } = new Dictionary<string, ThisIsPlaylist>();

        // Spotify track id -> when Add was asked: the page shows "Adding…" until the library has the
        // song or AddingFor has passed (Lidarr's refresh of a new artist takes a while).
        public Dictionary<string, DateTime> Adding { get; set; } = new Dictionary<string, DateTime>();

        public static readonly TimeSpan AddingFor = TimeSpan.FromMinutes(10);

        // Spotify track id -> the last Search for the song (PlaylistSearchService), shown on the page.
        // Spotify track id -> the song's manual link. Kept when the song leaves the playlists, for its
        // return.
        public Dictionary<string, ManualLink> Links { get; set; } = new Dictionary<string, ManualLink>();

        // Spotify track id -> for a song whose Spotify album has no MusicBrainz match: the album Add
        // found with the song (AlbumByTrack), which then counts as the song's album.
        public Dictionary<string, string> FoundAlbums { get; set; } = new Dictionary<string, string>();

        // Spotify track id -> when Add found no such album; it may be asked again after RetryNoAlbum.
        public Dictionary<string, DateTime> NoAlbum { get; set; } = new Dictionary<string, DateTime>();

        public static readonly TimeSpan RetryNoAlbum = TimeSpan.FromDays(7);

        // Raised when the album lookup learns something new: what an older one didn't find is asked again.
        public const int CurrentLookupVersion = 1;
        public int LookupVersion { get; set; }

        // Spotify track id -> when a monitored playlist last asked for the song's Add, and for its
        // Search; each is asked again after MonitorRetry while the song still needs it.
        public Dictionary<string, DateTime> AutoAdded { get; set; } = new Dictionary<string, DateTime>();
        public Dictionary<string, DateTime> AutoSearched { get; set; } = new Dictionary<string, DateTime>();

        public static readonly TimeSpan MonitorRetry = TimeSpan.FromDays(1);

        // Spotify track id -> when the song was asked to be downloaded before it was in Lidarr
        // (automatic or manual search): searched as soon as its album has arrived.
        public Dictionary<string, DateTime> SearchAfterAdd { get; set; } = new Dictionary<string, DateTime>();

        public Dictionary<string, SongSearch> Searches { get; set; } = new Dictionary<string, SongSearch>();
    }

    // A song linked by hand (Link… on the playlists page) to a downloaded track the automatic matching
    // didn't find. It counts while that track has a file.
    public class ManualLink
    {
        public string AlbumMbid { get; set; }
        public string AlbumTitle { get; set; }
        public string ArtistName { get; set; }

        // Picked from Lidarr's metadata (Find album…) rather than among the downloaded songs: the track
        // is the song also while it has no file, and Add brings the album in under this artist.
        public bool Picked { get; set; }
        public string ArtistMbid { get; set; }

        // The picked album has been in Lidarr: gone from there again, it was deleted and the pick with it.
        public bool InLidarr { get; set; }

        // The picked track: its recording, title and length.
        public string RecordingId { get; set; }
        public string TrackTitle { get; set; }
        public int DurationMs { get; set; }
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

    public class ThisIsPlaylist
    {
        // Null: there is none (looked for again after a while).
        public string PlaylistId { get; set; }
        public string Name { get; set; }
        public DateTime CheckedAt { get; set; }
    }

    public class SpotifyMapping
    {
        public string Mbid { get; set; }
        public DateTime At { get; set; }

        // An album the lookup didn't know ("0") has been searched by name too.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool NameSearched { get; set; }
    }

    public class PlaylistDeleteChoice
    {
        public bool DeleteFiles { get; set; }
        public DateTime At { get; set; }

        // Only for the sync that follows at once: a removal that didn't go through leaves no trace.
        public bool Fresh => DateTime.UtcNow - At < TimeSpan.FromMinutes(30);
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

        // As Lidarr's monitored artists and albums: its songs are brought in by themselves.
        public bool Monitored { get; set; }

        // Playlists page → Edit: for the artists its songs newly add, in place of the import list's
        // quality profile and root folder (0 / null: the list's), and tags besides the list's. Tags by
        // name: Lidarr deletes tags nothing of its own uses.
        public int QualityProfileId { get; set; }
        public string RootFolderPath { get; set; }
        public List<string> Tags { get; set; } = new List<string>();

        // Spotify's "This Is <artist>" of a followed artist, synced by the plugin (not picked in the list).
        public bool ThisIs { get; set; }

        // How the tracks were read: an older copy is read again although unchanged on Spotify.
        public int ReadVersion { get; set; }

        // 1: classical songs filed under their composer.
        public const int CurrentReadVersion = 1;
        public DateTime? SyncedAt { get; set; }

        // When Spotify was last asked, successfully or not.
        public DateTime? CheckedAt { get; set; }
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
        // The song's manual link (a copy of PlaylistData.Links, set before every look at the library).
        [System.Text.Json.Serialization.JsonIgnore]
        public ManualLink Link { get; set; }

        // What PlaylistResolver.SameSong reads, to use outside the store lock.
        public PlaylistEntry ForMatching() => new PlaylistEntry
        {
            SpotifyId = SpotifyId,
            Title = Title,
            Artists = Artists,
            Album = Album,
            AlbumArtist = AlbumArtist,
            DurationMs = DurationMs,
            TrackId = TrackId,
            RecordingId = RecordingId,
            Link = Link
        };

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

        // Add found no album of the artist with this song (a copy of PlaylistData.NoAlbum).
        public bool NoAlbum { get; set; }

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

        // The recording of the track, when it was found under its title on another release of the album.
        public string RecordingId { get; set; }
    }
}
