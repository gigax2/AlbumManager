# TV Home Rows (Jellyfin plugin)

Changes two rows of Jellyfin's home page, in every app that asks the server for them. Built for Jellyfin 12.4.

## Next Up: missed episodes first

Jellyfin continues a show after the furthest episode you have watched. If you watched 1, 2 and 4, it offers 5.
With this plugin it offers 3.

- Only shows that Jellyfin puts in Next Up are changed. A show with nothing left after the furthest watched
  episode stays out, even if an earlier one was missed.
- If you started a show in the middle, it goes back to the first episode. Mark episodes as watched to skip them.
- Missed specials are not shown.
- A second file of a watched episode, or one that is part of a watched double episode, does not count as missed.
- If the missed episode is already started, it is in Continue Watching and the show is not in Next Up.
- Shows are sorted by when you last watched them, so that a show moves to the front when you watch a missed
  episode.

## Recently Added: whole shows only

Jellyfin shows an episode, a season or a show, depending on what was added. With this plugin it is always the
show, once. A show moves to the front when it gets a new episode.

## Install

1. Jellyfin → **Dashboard → Plugins → Repositories** (in some versions **Catalog → Repositories**) → add
   `https://raw.githubusercontent.com/gigax2/AlbumManager/main/jellyfin/manifest.json`
   (the same one as for [Hide Tagged](../jellyfin/README.md))
2. Install **TV Home Rows** from the catalog and restart Jellyfin.

By hand: take `TvHomeRows-jellyfin-<version>.zip` from the
[releases](https://github.com/gigax2/AlbumManager/releases), unpack it into
`<jellyfin config>/plugins/TV Home Rows_<version>/` and restart Jellyfin.

Settings: Dashboard → Plugins → TV Home Rows (each row can be turned off).

## Build

`./build.sh` writes `dist/Jellyfin.Plugin.TvHomeRows.dll`. To release, push a tag like `jellyfin-tv-v1.0.1.0`:
GitHub builds it, publishes the release and adds it to `jellyfin/manifest.json` on `main`.

## How it works

Jellyfin makes the rows with two services, `ITVSeriesManager` and `IUserViewManager`. The plugin puts its own
around them (`src/Plugin.cs`): `src/NextUpRow.cs` and `src/RecentlyAddedRow.cs` ask the original and change its
answer. The episode numbers and what was watched are read from the database in one query for all shows, because
asking Jellyfin's library show by show is slow. Check the plugin after a Jellyfin upgrade: if something fails,
Jellyfin's own row is shown and the error is in Jellyfin's log.
