# Hide Tagged (Jellyfin plugin)

Hides entries from the **Albums**, **Album Artists** and **Artists** pages when they carry one of the
tags you list (default `playlist-only`). Built for Jellyfin 12.4.

## What is hidden

- An album with one of the tags, or whose songs all have one (not necessarily the same one).
- An artist whose songs and albums are all hidden this way. On the Album Artists page only what lists
  them as album artist counts. An artist's own tag counts only for an artist without songs or albums,
  because Jellyfin can give an artist the tags of its albums; a setting makes the tag always count.

Not changed: songs, playlists, search, favourites, an artist's own page, and a page filtered by one of the
tags (Filter → Tags shows the hidden albums again). Requests made with an API key see everything, so other
programs are not affected. It applies to all users, in the web client and in apps that load these pages
through the same requests.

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

Settings: Dashboard → Plugins → Hide Tagged (tags, one per line, and which pages).

## Build

`./build.sh` writes `dist/Jellyfin.Plugin.HideTagged.dll`. To release, push a tag like
`jellyfin-v1.0.5.0`: GitHub builds it, publishes the release and adds it to `manifest.json` on `main`.

## Limits

- The artist requests can't leave items out in the database, so for the two artist pages the whole list
  is built and then paged. Very large libraries will notice.
- The plugin relies on the names of Jellyfin's own request handlers; check it after a Jellyfin upgrade.
