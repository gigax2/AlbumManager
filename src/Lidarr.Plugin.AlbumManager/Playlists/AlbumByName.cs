using System.Text.RegularExpressions;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Music;

namespace Lidarr.Plugin.AlbumManager.Playlists
{
    // A song's Spotify album by title and artist in Lidarr's metadata (as its import lists do for
    // albums given by name), for the ids Lidarr's Spotify lookup doesn't know. Only an album of the
    // same title and version by the song's artist counts.
    internal static class AlbumByName
    {
        // Spotify has artists such as "Elgate feat. Spektrem": MusicBrainz files those under the first.
        private static readonly Regex Featuring = new Regex(@"\s+[\(\[]?(feat\.?|ft\.|featuring)\s.*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static Album Find(ISearchForNewAlbum search, PlaylistEntry song)
        {
            var name = Featuring.Replace(song.AlbumArtist ?? string.Empty, string.Empty);
            var artist = PlaylistResolver.NameKey(name);
            var title = PlaylistResolver.NameKey(song.Album);
            if (artist.Length == 0 || title.Length == 0)
            {
                return null;
            }

            var versions = PlaylistResolver.VersionsOf(song.Album);
            return search.SearchForNewAlbum(song.Album, name).FirstOrDefault(a =>
                PlaylistResolver.NameKey(a.Title) == title &&
                PlaylistResolver.VersionsOf(a.Title).SetEquals(versions) &&
                (song.ArtistMbid != null && a.ArtistMetadata?.Value?.ForeignArtistId == song.ArtistMbid ||
                 PlaylistResolver.NameKey(a.ArtistMetadata?.Value?.Name) == artist));
        }
    }
}
