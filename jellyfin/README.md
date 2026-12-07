# Hide Tagged (Jellyfin plugin)

Decides by tags what the **Albums**, **Album Artists** and **Artists** pages show. Built for Jellyfin 12.4.

Made to go with AlbumManager's Spotify playlists, which tag music by how it came: `spotify-playlist` (in
a playlist), `spotify-album` (a saved album), `spotify-artist` (a followed artist). A song or album may
have several. The result: the artist pages show followed artists, the Albums page saved albums, and what
is only in a playlist is found under Playlists.

## What is shown

- **Albums** page: an album with a song that has the album tag, or a song with none of the tags.
- **Artists** and **Album Artists** pages: an artist who has the artist tag and is the album artist of a song
  with it, and anyone with a song with none of the tags. On the Album Artists page only what lists them as album artist counts.
- Music with none of the tags is shown everywhere. An artist's own tags alone decide only for an artist
  without songs or albums, because Jellyfin can give an artist the tags of its albums.

Not changed: songs, playlists, search, favourites, an artist's own page, and a page filtered by one of the
tags (Filter → Tags shows what has it). Requests made with an API key see everything, so other programs are
not affected. It applies to all users, in the web client and in apps that load these pages through the same
requests.

## "This Is" playlists

AlbumManager syncs Spotify's "This Is <artist>" playlist of each followed artist as a Jellyfin playlist and
tags it `spotify-this-is`. Such a playlist is added to the top of the album list of the artist it is named
after, in apps that load the list of an artist's albums as Finamp does (the Albums section of its artist
page). Opening it plays the playlist. The web client's artist page is not changed. Set the tag in the
settings; empty turns this off.

## Apps

It works on the server, so it applies to apps that load these lists the usual way. Checked by replaying
the requests of Finamp 1.0.2: its Albums and artist tabs and home sections. Pull to refresh (or restart
the app) after installing or changing the tags. Downloaded content shown offline is not affected.

## Install

1. Jellyfin → **Dashboard → Plugins → Repositories** (in some versions **Catalog → Repositories**) → add
   `https://raw.githubusercontent.com/gigax2/AlbumManager/main/jellyfin/manifest.json`
2. Install **Hide Tagged** from the catalog and restart Jellyfin.

By hand: take `HideTagged-jellyfin-<version>.zip` from the
[releases](https://github.com/gigax2/AlbumManager/releases), unpack it into
`<jellyfin config>/plugins/HideTagged_<version>/` and restart Jellyfin.

Settings: Dashboard → Plugins → Hide Tagged (the album tag, the artist tag, other tags, and which pages).

Up to 1.0.4.0 the plugin had one list of tags that hid (`playlist-only`); 1.0.5.0 starts with the settings
above, and goes with the AlbumManager version that writes these tags.

## Build

`./build.sh` writes `dist/Jellyfin.Plugin.HideTagged.dll`. To release, push a tag like
`jellyfin-v1.0.6.0`: GitHub builds it, publishes the release and adds it to `manifest.json` on `main`.

## Limits

- The artist requests can't leave items out in the database, so for the two artist pages the whole list
  is built and then paged. Very large libraries will notice.
- The plugin relies on the names of Jellyfin's own request handlers; check it after a Jellyfin upgrade.
