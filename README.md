# AlbumManager for Lidarr

A Lidarr plugin that adds an album view to the Library, release rules that choose which
release (edition) of each album Lidarr uses, and Spotify playlists synced song by song (with
Jellyfin playlists).

This repository also holds two small Jellyfin plugins: [Hide Tagged](jellyfin/README.md) hides albums and
artists with certain tags from Jellyfin's library pages, and [TV Home Rows](jellyfin-tv/README.md) puts
missed episodes first in Next Up and shows whole shows in Recently Added.

## Install

Requires a Lidarr build with plugin support, **3.1.6.5079 or newer**.

1. Lidarr → **System → Plugins**
2. Enter this repository's GitHub URL and click **Install**
3. Restart Lidarr, then hard-refresh the browser (Ctrl+F5)

## Albums view

Open it from **Library → View** or from **Albums** below Library in the sidebar.

- **Posters** (three sizes) or a **Table** with monitored toggle, type, release date, Auto Release,
  the selected release (a dropdown), track progress and size.
- **Sort** by artist, title, type, release date, release, tracks or size; **filter** by monitored,
  missing tracks, downloaded, wrong release, fixed release, in download queue and album type.
- **Select Albums**: monitor, unmonitor, search, refresh, Auto Release on/off, apply the release rules,
  or delete. **Apply Rules** never deletes files; **Force Rules** also switches albums whose files don't
  fit the rules' pick, after asking (the files are removed and the album searched again).
- **Search Missing**: searches every monitored album with missing tracks that matches the filter and
  search, on all pages, after asking. Albums in the download queue or not released yet are skipped.

## Pages

The Albums view and Lidarr's artist list show 100 entries a page, with page buttons below the list.
Filter, sort and search cover the whole library and start again at the first page. **Select All**
selects the page shown; **Update All** still updates every artist.

## Search box filter

On the Library, typing into Lidarr's search box at the top filters the list below: the artist list by
artist name, the Albums view by artist and title. **Enter** searches for new music with those words,
**Escape** clears. On other pages the box works as usual.

## Hide icons

Right of Lidarr's search box on the artist page, the Albums view and Wanted: hide albums that are
**Unmonitored**, **On the rules pick** (★), have **Auto Release on**, have **All tracks downloaded**, or
are **Playlist-only** (in Lidarr only for playlist songs: added for a playlist song, or without files by an artist
added that way, and not monitored; shown once there are such albums).
On the Library's artist list, Unmonitored switches Lidarr's filter to Monitored Only. One setting for
all pages, saved in the browser.

## Additions to Lidarr's pages

- **Download status** wherever albums are listed, and on the album and artist pages. While an album is
  queued, downloading or importing, its Search buttons open **Activity → Queue** instead.
- **Artist page**: Release and Auto columns (the Rating column is hidden).
- **Album page**: the selected release and whether it is the rules' pick, and a **Manual Import**
  button for the album's folder.
- **Edit Album**: a release dropdown with the rules' pick (★) first and failing releases (✗) last.
- **Manual Import**: per album, the release it imports into and whether that is the rules' pick (or,
  with Auto Release off, the fixed release); **Use rules pick** / **Use fixed release** moves the files
  onto it. A ⚠ after a file's track number marks a file whose song or length doesn't match.
- **Interactive Search**: the selected release above the results. For results that list their files
  (slskd through Tubifarry), a badge with the number of audio files, ✓ when it and the track titles in
  the file names match the selected release (hover for missing titles and extra files), and the
  result's folder. **Artist** and **Album** boxes hold the words the indexers are searched for: change
  them (add the year, a format, an edition) and press **Search** for other, usually fewer, results;
  **Reset** goes back to Lidarr's words. **Album only** searches by the album name alone, without the
  artist; it stays on (and replaces Lidarr's own search when the window opens) until switched off.
  Results found this way are grabbed as usual.
- **Wanted**: ⚠ before albums on the wrong release, and an Auto column.
- **Activity → History**: one row per album and event (click for its tracks), 20 to 250 per page.
  **Show Tracks** switches to Lidarr's list.
- **Unmapped Files**: **Rescan Unmapped** matches unmapped files against your library again.
- **System → Plugins**: **Restart Lidarr** next to Install, to apply plugin installs, updates and
  removals; the page reloads once Lidarr is back.

## Release rules

Lidarr selects the release with the most tracks. Release rules choose differently, for example the CD
release, the standard edition, or a romanized title.

### Setting up a rule

1. **Settings → Connect → + → Release Rules (AlbumManager)**. Each entry is one rule.
2. Tick **On Artist Add**: the rule's on/off switch (it never sends notifications).
3. Optional **Tags** limit the rule to artists with those tags.
4. Fill in:
   - **Must Contain** / **Must Not Contain**: terms a release must / must not match.
   - **Preferred**: a term and a score (`Deluxe` = `-10`); scores add up.
   - **Track Count**: *Most*, *Fewest* or *Most common* (usually the standard edition), with a score.
   - **Prefer Latin Script**: prefer Latin-letter titles ("Hoshi" over "星"), with a score.
   - **Download Track Count**: see [Downloading the right edition](#downloading-the-right-edition).

Terms are case-insensitive and match a release's format (CD, Digital Media, 2xCD, Vinyl…), country,
label, status, title and disambiguation. `/regex/` is a regular expression (`/regex/i` ignores case).
A comma separates terms, so use a regex to match one (`/2xCD, Vinyl/`).

With several rules for an artist, all Must Contain lists must be satisfied, all Must Not Contain terms
apply and scores add up; Track Count settings come from the most specific (tagged) rule.

### How the release is picked

Each step only decides between releases the previous steps leave tied:

1. **Filters**: releases passing Must Contain and Must Not Contain (if none: a "fallback pick", marked
   yellow, from those passing Must Not Contain, else all).
2. **Score**.
3. **Downloaded files**: releases with as many tracks as the one the files are on.
4. **Latin-script title**, then **Track Count**.
5. **Official** status, the current release, the earliest release date.

### Auto Release

The rules manage an album while its **Auto Release** is on: Lidarr's own per-album "Automatically
Switch Release" setting, shown as a checkbox in the plugin's lists. Off means the selected release is
fixed: the plugin leaves it alone, and Lidarr only imports that release. Choosing a release yourself
turns it off, unless you choose the rules' pick.

The rules select their pick for new albums, before every search (including Interactive Search), after
imports, and when you turn Auto Release on or use **Apply Rules** / **Use rules pick** / **Fix…**.

### Albums with downloaded files

When an album moves to another release with the same number of tracks, each file moves to the track
with the same song (same recording, same title, or about the same length for titles in other scripts),
without a rescan.

- The rules only switch an album when the new release has every file's song; otherwise it is marked
  ⚠ **Wrong release**.
- Choosing such a release yourself moves what fits; the rest goes to **Unmapped Files** (kept on disk).
- A release with another number of tracks asks to remove the files first (**Confirm** or **Confirm &
  Search**). Removed files go to Lidarr's recycle bin if one is set.

### Downloading the right edition

**Download Track Count** rejects search results whose number of audio files differs from the selected
release. It works with indexers that list a result's files (slskd through Tubifarry).

Downloads Lidarr rejects as another edition are imported anyway when they fit, if the album has no
files yet:
- **Fixed release** ("Album release not requested"): another edition with the same songs and track
  count is imported into the fixed release.
- **Bigger edition** ("Has missing tracks"): a download holding exactly the songs of the rules' pick,
  in the same versions, is imported into the rules' pick.

Otherwise they stay in the queue as *Import failed*; use Manual Import.

## Playlists

Lidarr's own Spotify Playlists list adds the whole album of every song. This one works song by song.
It shows where each song stands, adds the albums of missing songs to Lidarr without monitoring them,
downloads single songs, and keeps Jellyfin playlists of the songs you have.

### Setting up

**Settings → Import Lists → + → Spotify Playlists (AlbumManager)**, with *Enable Automatic Add* on
(that lets Lidarr sync it; a sync never adds artists or albums by itself). Its **Root Folder**, **Quality
Profile**, **Metadata Profile** and **Tags** are used for what a search adds. Lidarr's *Monitor*,
*Search* and *Monitor New Albums* settings are hidden for this list (it monitors and searches nothing). Turn off any of Lidarr's
own Spotify Playlists lists for the same playlists.

Click **Authenticate with Spotify** (Lidarr's own Spotify app, through its relay spotify.lidarr.audio),
then pick the playlists, also ones you follow.

**One sign-in for all Spotify lists:** authenticate and save any one of them (this list, or Lidarr's
Spotify Playlists, Saved Albums or Followed Artists) and the others of the same Spotify account get the
same sign-in. Every Authenticate therefore asks Spotify for all three permissions (playlists, saved
albums, followed artists). A list signed in to another account is left alone; one that has not had a
working sign-in since the plugin could first check it counts as the same account.

Spotify's own playlists (Discover Weekly, Top 50…) can't be read by other apps.

### Library → Playlists

Each playlist with its songs: **Downloaded** (a file in the library has the song, also on another
edition or a compilation), **Missing** (the album is in Lidarr, the track has no file), **Not in
Lidarr**, **No match** (Lidarr's metadata knows neither the Spotify album or artist, nor an album of that title
by that artist, "feat. …" left off) or
**Unavailable** (local files, songs Spotify no longer offers). **Sort** and **Filter** (by status, or
everything not downloaded) on a playlist's page. The page follows imports, deletions and renames.

The bookmark in front of a playlist's name is its **monitored** flag (off at first). A monitored
playlist brings its songs in by itself, new ones too: after each sync and library change, it searches the
songs that are missing or not in Lidarr, each at most once a day. Albums and
artists stay unmonitored in Lidarr.

**Edit** on a playlist's page has its monitored flag and, for the artists it newly adds, its own
**Quality Profile** and **Root Folder** (in place of the list's) and **Tags** (besides the list's).
Artists already in Lidarr keep theirs. The settings all playlists share stay under Settings → Import
Lists.

**Delete**, in the same window, takes the playlist out of its import list and removes it from the page and from Jellyfin (it
stays on Spotify). Its files are kept unless you tick *Delete its downloaded songs*, which follows the
rules for removed songs below. A list's only playlist can't be deleted this way.

**Automatic search** (per song) and **Search Missing** (the whole playlist) first add what isn't in
Lidarr yet:
- the song's album, unmonitored, as a manual addition (a refresh never removes it, even a single your
  metadata profile leaves out);
- its artist if new: unmonitored, new albums not monitored, tagged `playlist`, with Lidarr's **None**
  metadata profile, so their other albums don't come in (change the artist's profile for the whole
  discography);
- albums Lidarr's Spotify lookup doesn't know are looked up by title and artist; failing that, the
  artist's most likely albums are read and one that has the song is added; for a soundtrack, also
  the album of that name by whoever MusicBrainz credits (also for **No match** songs);
- once Lidarr has refreshed the artist, an added album whose selected release lacks the song is moved to
  a release that has it (its Auto Release turns off unless that is the rules' pick);
- an album none of whose releases has the song shows as **(lacks this song)**; the next search looks for
  another album that has it.

When no album with the song is found, it says **no album match** and the page warns of the songs a
search left out (the automatic search is offered again after a week).

**Classical songs** (a composer and performers, a title or album that reads like a classical work) are
filed under the composer, not under whoever recorded them. The composer's tracks match by catalogue
number or by the words of the piece's name, in any performance of a similar length (within a quarter).

**Other forms** count when the song isn't there as Spotify has it: another mix or edit, a live or
remix version, up to twice or half as long (not karaoke, instrumental, a cappella or cover versions,
and not for classical pieces or among Various Artists). A file in the library in another form shows as
**Downloaded**; one on Spotify's album without a file is **Missing** and downloaded as it is; slskd
files and albums of another form are taken only when none fits exactly. The page marks such songs
**(other version)**.

The songs then show as **Missing**. Adding runs as a Lidarr task (System → Tasks).

Then the songs are downloaded:
- first the single file from slskd, through Tubifarry's slskd download client (its address and API
  key): the file name must have the title, the path the artist, preferably the same version (remix,
  live…) and about the same length, in a quality the artist's profile allows; up to three sources are tried, and
  the file is imported onto the song's track. When a search for artist and title brings no usable
  file (Soulseek returns nothing for some), it searches the artist alone, then (compilations) the
  album, then the title alone. Files from a compilation's folder may leave the artist out when their
  length is known and fits. The log says what each search found. A download without progress for
  10 minutes is cancelled in slskd and the next source tried;
- otherwise Lidarr searches the whole album with its indexers; when a playlist-only album comes in
  whole, its tracks no playlist has are deleted again.

For playlist-only albums the release rules choose only among the releases with the most of the
album's playlist songs, so they don't move such an album to a release without them.

Each song shows its state (queued, searching, downloading, importing, album search, failed). slskd
saves to a folder Lidarr sees under another path? Add a Remote Path Mapping (Settings → Download
Clients).

When a song leaves the playlists (or a playlist is taken out of the list), its file is deleted if a
playlist search brought it in: the album is unmonitored and was added for a playlist song, or its artist was. Files stay when the
album is monitored, saved on Spotify or by a followed artist (see below), another playlist has the song,
or the file was in your library before. A playlist that suddenly reads without songs deletes nothing.
Albums and artists added for playlist songs are removed from Lidarr too once no playlist song needs them, unless
they are monitored or have files. **Delete Removed
Songs** in the list's settings turns both off.

Each song that isn't downloaded has two buttons:
- **Automatic search** (magnifier): downloads the song, adding its album to Lidarr first if needed.
- **Manual search** (person): lists your downloaded songs that might be it (picking one links it, kept
  across syncs while the file is there; **Unlink** takes it away). When there are none, or on request,
  it lists albums with the track that matches, searched by the song's artist, album and title (or by
  your own words); picking one adds the album and downloads the song. A picked album you delete from
  Lidarr is no longer picked.

The playlists are saved locally. Spotify is asked for changes only every **Check Spotify Every** hours
(a list setting, 24 by default), and a playlist's songs are read again only when Spotify says it
changed; **Sync** on the page asks right away. Between checks, and when Spotify refuses, the syncs
work from the saved copy.

Added or deleted files by hand? **Refresh** on the page has Lidarr scan its root folders, then updates
the songs and the Jellyfin playlists. Files of artists Lidarr doesn't have stay unmapped. A deleted
song of a monitored playlist is missing again, so it can be searched and downloaded again. A root folder
with no music files at all is left alone by Lidarr's scan (it may not be mounted); the page then asks
whether to forget the files there.

### Jellyfin

With an **Emby / Jellyfin** connection (Settings → Connect, with an API key), every playlist is kept as
a Jellyfin playlist of the songs on disk, in Spotify's order: created, renamed, reordered, and deleted
when the playlist is no longer synced. Jellyfin only, not Emby. In the list's settings:
**Jellyfin User** owns the playlists (empty: the first administrator); **Jellyfin Path Mappings** when
Jellyfin sees the music under another path than Lidarr (a playlist's page says so when none of
Jellyfin's libraries has the folder). The plugin tells Jellyfin about songs it doesn't list yet. With the
connection's *Update Library* on, it also tells Jellyfin about every file Lidarr adds, deletes or
renames (Lidarr's own update fails with Jellyfin 12).

### Saved albums, followed artists and Jellyfin tags

Songs get Jellyfin tags that say where they come from, every one that applies (one prefix, so they sort together):

| Tag | Song |
| --- | --- |
| `spotify-playlist` | is in a synced playlist |
| `spotify-album` | is on an album in Lidarr's **Spotify Saved Albums** list |
| `spotify-artist` | is by an artist in Lidarr's **Spotify Followed Artists** list |

Albums and artists carry their songs' tags, but only a followed artist gets `spotify-artist` (not others
named on their songs), and only album artists get `spotify-album`. These tags (and `playlist-only` of
earlier versions) belong to the plugin: it removes them from everything else.

For saved albums and followed artists, add Lidarr's own **Spotify Saved Albums** and **Spotify Followed
Artists** lists (Settings → Import Lists), with *Enable Automatic Add* on; they add the music to Lidarr as
usual. After Lidarr syncs them the plugin reads them too, with the same sign-in. Saved albums and followed
artists are wanted whole: playlist cleanup never deletes their files or removes them, and a followed
artist that a playlist song had brought in gets the followed list's metadata profile, so their albums come in.
An album Lidarr's Spotify lookup doesn't know counts when the
library has it under the same artist and title, a soundtrack also under another artist. Tagging needs the
playlist list and the Jellyfin connection.

Spotify's own "This Is <artist>" playlist of each followed artist is looked for (searched for on Spotify;
artists without one are tried again after a month) and synced like the picked playlists, with a Jellyfin
playlist of the songs you have, tagged `spotify-this-is`. Nothing is downloaded for them and they are
listed apart on the Playlists page, which also keeps them out of Wanted. An artist you stop following loses
theirs.

With the [Hide Tagged](https://github.com/gigax2/AlbumManager/tree/main/jellyfin) Jellyfin plugin
(1.0.5.0 or newer), Jellyfin's artist pages then show followed artists, the Albums page saved albums, and
music that is only in a playlist is found under Playlists. Music with none of the tags is shown
everywhere. The plugin also adds an artist's "This Is" playlist to the artist's albums in apps like Finamp.

The playlists are kept in `albummanager/playlists.json` in Lidarr's app data folder (not part of
Lidarr's backup).

## Artist page searches

- **Search Monitored** searches each monitored album that is missing tracks or below its cutoff,
  skipping albums in the download queue (better on Soulseek; one indexer request per album).
  **Search Artist** next to it is Lidarr's own search for the artist's name.
- **Interactive Search** asks for an album first. **Whole Artist (artist name only)** in that window
  is Lidarr's own.

## How it works

Lidarr has no API for UI extensions. The plugin registers an ASP.NET Core `IStartupFilter` that adds a
loader `<script>` to `index.html`, serves `albummanager.js` from the DLL (cached by the browser per
version), and answers the script's requests under `/albummanager/api/` (with Lidarr's API key). The
script decorates Lidarr's pages using its own CSS classes and theme; if a hook point isn't found, that
part does nothing and Lidarr keeps working. The release rules run inside Lidarr as event handlers, a
search filter and a command.

Labels are English only.

## Development

Put a Lidarr build (the version pinned in `.github/workflows/release.yml`) in `.lidarr/Lidarr`, or pass
another folder containing `Lidarr.Core.dll`.

```sh
LIDARR_APPDATA=/path/to/lidarr/config ./deploy.sh   # build and copy into that Lidarr's plugins folder
./package.sh 0.2.0 <owner> <repo>                   # build a release zip into dist/
```

`deploy.sh` also reads `LIDARR_PATH` (binaries) and `RESTART_CMD` (e.g. `docker restart lidarr`).

**Releasing**: push a tag `vX.Y.Z`; the workflow publishes `<repo>-vX.Y.Z.net8.0.zip`.

## License

GPL-3.0, same as Lidarr.
