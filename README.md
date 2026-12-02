# AlbumManager for Lidarr

A Lidarr plugin that adds an album view to the Library, and release rules that choose which
release (edition) of each album Lidarr uses.

## Install

Requires a Lidarr build with plugin support, **3.1.6.5079 or newer**.

1. Lidarr → **System → Plugins**
2. Enter this repository's GitHub URL and click **Install**
3. Restart Lidarr, then hard-refresh the browser (Ctrl+F5)

## Albums view

Open it from **Library → View** or from the **Albums** entry below Library in the sidebar. Clicking
**Library** goes back to the artist view.

**Albums** shows every album in your library, as posters or as a table.
- **Posters**: cover, track progress bar, title, artist, year and type, in three sizes.
- **Table**: monitored toggle, album, artist, type, release date, Auto Release, the selected release
  (a dropdown), track progress and size. Click a column header to sort.
- **Sort** (artist, title, type, release date, release, tracks, size) and
  **filter**: monitored, unmonitored, missing tracks, all tracks downloaded, wrong release, fixed release,
  in download queue, and album type.
- **Select Albums** shows a checkbox on every album, and **Select All** next to it. The toolbar then
  offers, for the selected albums: monitor, unmonitor, search, refresh metadata, turn Auto Release on or
  off, apply the release rules, or delete them (optionally with their files). **Apply Rules** never
  deletes files: an album whose files can't move to the rules pick keeps its release. **Force Rules**
  switches those too, after asking: their files are removed (to Lidarr's recycle bin, if set) and the
  album is searched for the new release. Hover an icon for what it does.

The view follows Lidarr's theme and updates when Lidarr changes something (imports, edits, refreshes).

## Hide icons

The header bar (right of Lidarr's search box) holds **Hide** icons on the artist page, in the Albums
view and on Wanted (Missing and Cutoff Unmet). Each one hides the albums it matches:
- **Unmonitored**
- **On the rules pick** (★): the selected release is the one the release rules pick
- **Auto Release on**: the release rules manage the album's release
- **All tracks downloaded** (not on Wanted → Missing, which only lists albums with missing tracks)

On the Library's artist list only **Unmonitored** is offered: it hides unmonitored artists by switching
Lidarr's own filter from All to Monitored Only (and back when turned off; another filter you pick in
Lidarr's Filter menu is left as it is).

The two rules icons only appear while a release rule is set up. The icons are one setting for all
these pages, saved in the browser. Hidden albums are never selected.

## Additions to Lidarr's own pages

- **Download status.** While an album is in the download queue, it shows its state (Queued,
  Downloading 45%, Importing, Import failed, Download failed) in the album lists, on the artist page, the
  album page, Wanted and the Library's artist posters. The album's Search button shows a turning ring
  instead of the magnifier. While the album is queued, downloading or importing, its **Search** and
  **Interactive Search** buttons open **Activity → Queue** instead of searching for it again. Click any
  indicator to open the queue.
- **Artist page**: a Release column (dropdown) and an Auto column in the album tables. The Rating
  column is hidden.
- **Album page**: the selected release and whether it is the release rules' pick, next to Lidarr's labels.
- **Edit Album**: the plugin's release dropdown replaces Lidarr's, with the rules' pick (★) first and
  releases that fail the rules (✗) last, and a note on the release chosen.
- **Manual Import**: a summary per album: the release it imports into, how many of its tracks the
  selected files cover, and whether that release is the rules' pick (with Auto Release off: the fixed
  release). If not, **Use rules pick** (**Use fixed release**) puts the files on it. A ⚠ after a file's
  track number marks a file that doesn't match: another song or version than that track (by its tags
  and length), or than the song's track on the fixed release or the rules' pick; its tooltip says which.
- **Wanted**: ⚠ before albums on the wrong release, and an Auto column.
- **Activity → History**: **Show Albums** switches from one row per track to one row per album and
  event (a download's imported tracks, deleted tracks etc. are merged; click a row for its tracks).
  Lidarr's Filter still applies. **Show Tracks** switches back.
- **Unmapped Files**: **Rescan Unmapped** matches unmapped files against the albums in your library
  again, without adding new artists.

## Release rules

Lidarr selects the release with the most tracks for every new album. Release rules let you choose
differently, for example the CD release, the standard edition, or a release with a romanized title.

### Setting up a rule

1. Go to **Settings → Connect → + → Release Rules (AlbumManager)**. Each entry is one rule.
2. Tick **On Artist Add**. This is the rule's on/off switch; the rule never sends notifications.
3. Optionally add **Tags** to limit the rule to artists with those tags. A rule without tags applies to
   every artist, like Lidarr's release profiles.
4. Fill in the rule:
   - **Must Contain**: the release must match at least one of these terms.
   - **Must Not Contain**: releases matching any of these terms are not chosen.
   - **Preferred**: a term and a score (for example `Deluxe` = `-10`). Scores of matching terms add up.
   - **Track Count**: *Most tracks* (Lidarr's default), *Fewest tracks*, or *Most common track count*
     (the count most of the album's releases share, usually the standard edition; on a tie, the fewest
     tracks). Its **Score** is added to releases with that track count; with 0 it only breaks ties.
   - **Prefer Latin Script**: prefer releases whose title uses only Latin letters ("Hoshi" over "星").
     Its **Score** works the same way.
   - **Download Track Count**: see [Downloading the right edition](#downloading-the-right-edition).
     On by default.

**What terms match.** Terms are case-insensitive and match a release's format (CD, Digital Media,
2xCD, Vinyl…), country, label, status, title and disambiguation. Write `/regex/` for a regular
expression; it is case-sensitive unless written `/regex/i` (flags `i`, `m`, `s`, `x`). Anything
else starting with `/` is plain text. Backreferences, lookarounds and atomic groups aren't supported,
and a regex that doesn't compile is rejected when you save the rule. In Must Contain and Must Not
Contain a comma separates terms, so use a regex to match one (`/2xCD, Vinyl/`).

**Several rules for one artist.** Every applicable rule's Must Contain list has to be satisfied, the
Must Not Contain terms of all of them apply, and all scores add up. Track Count and Download Track Count
come from the most specific rule: a tagged rule before an untagged one.

### How the release is picked

Each step only decides between the releases that the steps above it leave tied:

1. **Filters**: the releases passing Must Contain and Must Not Contain. If none passes, the releases
   passing Must Not Contain; if none, all releases. Such a fallback pick is marked in yellow
   ("fallback pick"), and Track Count then counts as *Most common*.
2. **Score**: Preferred terms, plus the Track Count and Latin scores.
3. **Downloaded files**: if the album has files, releases with as many tracks as the release the
   files are on.
4. **Latin-script title**, if a rule prefers it.
5. **Track Count** preference.
6. **Official** status, then the currently selected release, then the earliest release date.

Every release dropdown (the Albums view, the artist page, Edit Album and Manual Import) lists the rules'
pick first, marked ★ (a fallback pick when no release passes the filters), then the other releases that
match, then those that fail the filters (✗).

### Auto Release: which albums the rules manage

The rules manage an album while its **Auto Release** is on. This is Lidarr's own per-album
**Automatically Switch Release** setting (in Edit Album), shown as a checkbox in the album lists, the
artist page and Wanted.

- **On**: the rules choose the album's release and keep it on their pick.
- **Off**: the album's selected release is fixed. The plugin leaves it alone, and Lidarr only
  imports downloads of exactly that release.

Choosing a release yourself turns Auto Release off, unless you choose the rules' pick, which turns
it on. This applies to the plugin's dropdowns and to Lidarr's Edit Album. In Manual Import, choosing
another release in "Select Album Release" turns it off when the files are imported (Lidarr does that);
choosing the rules' pick there, or **Use rules pick**, leaves it as it is. **Select Albums → Auto
Release On/Off** changes many albums at once, and an album page with a fixed release offers **Let the
rules manage it**. Because it is Lidarr's own setting, it stays as it is if you remove the plugin.

### When the rules run

For albums with Auto Release on, the rules' pick is selected:
- for new albums, when an artist is added or refreshed, before Lidarr's "search on add";
- before every search for the album: Search Album, Search Monitored, Wanted searches, the new search
  after a failed download, and Interactive Search;
- after an album is imported, since Lidarr then selects the release the files were identified as;
- when Lidarr rejects a download as an incomplete bigger edition (see **Bigger editions** below);
- when you turn Auto Release on in the plugin's lists, use **Select Albums → Apply Release Rules**, or
  click **Use rules pick** / **Fix…** next to a ⚠ wrong-release marker.

### Albums with downloaded files

Downloaded files belong to the tracks of one release. When an album with files moves to another
release with the same number of tracks, each file moves to the track with **the same song**, wherever
it is on the new release, without a rescan. The same song means the same MusicBrainz recording, the
same title (ignoring case, accents, punctuation and bracketed parts such as "(Remastered)"), or, for
titles in different scripts, about the same length.

- **The rules** switch an album with files only when the new release has every file's song. Otherwise
  they leave it on its current release and mark it ⚠ **Wrong release**.
- **Choosing a release yourself** with the same number of tracks moves every file whose song it has.
  Files whose song it lacks are unlinked and listed under **Unmapped Files**; they stay on disk.
- **Choosing a release with another number of tracks** asks you to remove the files first:
  **Confirm**, or **Confirm & Search** to search for the new release right away. Removed files go to
  Lidarr's recycle bin if one is set; otherwise they are deleted permanently.
- Turning Auto Release off keeps the album on the release its files fit.

### Downloading the right edition

**Download Track Count** rejects search results whose number of audio files differs from the album's
selected release: the rules' pick, or the release you fixed. This keeps Lidarr from downloading another
edition. It works with indexers that list a result's files (slskd through Tubifarry); other results are
not affected. Copies of a song in another format count once, and a disc folder (CD1, Disc 2…) that
matches one disc of a multi-disc release is accepted.

**Fixed releases.** Lidarr rejects a download of another release for an album with Auto Release off
("Album release not requested"), and leaves it in the queue as *Import failed*. If the album has no files
yet and the download is another edition with the same number of tracks and the same songs (for example
the same album released in another country), the plugin imports it into the fixed release, each file on
the track with its song, as you would in Manual Import. Otherwise it stays in the queue for you to
import by hand or remove. In Manual Import, **Use fixed release** puts the files on the fixed release;
importing them as another release makes that one the fixed release.

**Bigger editions.** With Auto Release on, Lidarr imports a download as whichever release the files fit
best. When the files' tags name a bigger edition (for example disc 1 of a deluxe box set), Lidarr
identifies them as that edition and rejects them as incomplete ("Has missing tracks"): *Import failed*.
If the album has no files yet and the download holds exactly the songs of the rules' pick, in the same
versions (not live or demo takes), the plugin imports it into the rules' pick instead. Auto Release
stays on. Otherwise use **Use rules pick** in Manual Import. Lidarr then shows "Album match is not
close enough" on the files, because their tags still name the other edition; that is only a warning,
and Import works.

## Options

In the Albums view, **Options** holds:
- **Poster size** (poster view).
- **Artist page** settings, both off by default, so Lidarr's own buttons work as usual:
  - **Search Monitored: one search per album**. Lidarr's Search Monitored runs one search for the
    artist's name, which on Soulseek mostly finds unrelated folders. With this on, it searches each
    monitored album that is missing tracks or below its quality cutoff instead, like Search Album, and
    skips albums already in the download queue. This uses one indexer request per album.
  - **Interactive Search: choose an album**. The artist page's Interactive Search first asks for one
    of the artist's albums and opens that album's Interactive Search. The artist-wide search stays
    available in the dialog.

Options are saved in the browser, so set them on each browser you use.

## How it works

Lidarr plugins are server-side .NET assemblies; there is no API for UI extensions. This plugin
registers an ASP.NET Core `IStartupFilter` (Lidarr auto-registers every type in a plugin assembly) that:

1. adds a small loader `<script>` to Lidarr's `index.html`,
2. serves `albummanager.js` (embedded in the DLL) at `/albummanager/albummanager.js`, and
3. answers a few requests of that script under `/albummanager/api/`, which need Lidarr's API key.

The script hooks into Lidarr's rendered pages, reads data from Lidarr's API, and reuses Lidarr's own
CSS classes and theme variables. If a hook point isn't found (for example after a big Lidarr UI change)
that part does nothing, and Lidarr keeps working. The release rules run inside Lidarr as event handlers,
a search filter and a command.

**Limitations**: labels are English only. Large libraries take a moment to load, since the Albums view
loads the whole album list.

## Development

The plugin compiles against Lidarr's own binaries. Put a Lidarr build (the version pinned in
`.github/workflows/release.yml`) in `.lidarr/Lidarr`, or pass another folder containing
`Lidarr.Core.dll`.

```sh
LIDARR_APPDATA=/path/to/lidarr/config ./deploy.sh   # build and copy into that Lidarr's plugins folder
./package.sh 0.2.0 <owner> <repo>                   # build a release zip into dist/
```

`deploy.sh` also reads `LIDARR_PATH` (the binaries folder) and `RESTART_CMD` (for example
`docker restart lidarr`); without it, restart Lidarr yourself.

### Releasing

Push a tag `vX.Y.Z`. The GitHub Actions workflow builds against the Lidarr version pinned in
`.github/workflows/release.yml` and publishes a release with `<repo>-vX.Y.Z.net8.0.zip`, which is
the asset Lidarr's installer looks for.

## License

GPL-3.0, same as Lidarr.
