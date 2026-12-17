/*
 * AlbumManager for Lidarr: an Albums view for the Library, the release rules' markers and
 * controls in Lidarr's own pages, and download status indicators.
 *
 * Injected by Lidarr.Plugin.AlbumManager into Lidarr's index.html. Lidarr's UI is a compiled React
 * app, so this script works from the outside:
 *   - adds "Albums" to the Library > View menu and as a sidebar entry below Library;
 *     when it is chosen, hides the artist index and renders that view in its place
 *   - decorates Lidarr's pages (artist and album pages, Edit Album, Manual Import, Wanted, the
 *     artist index, Unmapped Files, the Release Rules settings) on every DOM change (see sync)
 *   - reuses Lidarr's own CSS module classes (looked up from the loaded stylesheets) and theme
 *     variables so it follows the active theme
 * The release rules run on the server (ReleaseRulesService); this script reads their verdicts from
 * the plugin's /albummanager/api/ endpoints. If a hook point can't be found, that part does nothing,
 * so Lidarr keeps working.
 */
(function () {
  'use strict';

  if (window.__albumManager) return;
  window.__albumManager = true;

  var urlBase = (window.Lidarr && window.Lidarr.urlBase) || '';
  // The plugin's GitHub repository (set by the loader the plugin puts into index.html).
  var REPO_URL = (document.currentScript && document.currentScript.getAttribute('data-repo')) || '';
  var PREFS_KEY = 'albummanager.prefs';
  var SIZES = { small: 150, medium: 190, large: 250 };

  // Hide filters (icons in the header bar, right of the search box): each hides the albums it
  // matches (see albumHidden). Shown on the artist page, our Albums view and Wanted; on the Library's
  // artist list only Unmonitored (see applyLibraryHide). One setting for all these pages.
  var HIDE_FILTERS = [
    { key: 'unmonitored', label: 'Unmonitored', library: true, tip: 'Hide albums that aren\'t monitored.',
      libraryTip: 'Hide artists that aren\'t monitored (Lidarr\'s "Monitored Only" filter).' },
    { key: 'matching', label: 'On the rules pick', rules: true,
      tip: 'Hide albums whose selected release is the one your release rules pick (★).' },
    { key: 'auto', label: 'Auto Release on', rules: true,
      tip: 'Hide albums whose Auto column is checked (the release rules manage their release).' },
    { key: 'complete', label: 'All tracks downloaded', tip: 'Hide albums whose tracks are all downloaded.', notOn: /^\/wanted\/missing/ },
    { key: 'playlist', label: 'Playlist-only', playlist: true,
      tip: 'Hide albums that are in Lidarr only for playlist songs: added from Library → Playlists (or albums without files of an artist added there), and not monitored.' }
  ];
  var prefs = loadPrefs();
  var data = {
    albums: null, loadedAt: 0, loading: false, error: null, playlistOnly: {}, playlistAny: false,
    rev: 0 // bumped when albums change in place (Lidarr's live updates)
  };
  var savedScroll = 0;
  // The table's horizontal scroll (wide table, narrow window). Redrawing or moving the table resets
  // it, so it is kept here and restored (restoreTableX).
  var tableScrollX = 0;
  var openMenu = null;
  var viewMenuArmedAt = 0;

  // Select mode (not persisted): ids of selected albums, plus the last clicked id for shift-ranges.
  var select = { on: false, ids: {}, last: null, busy: false, running: null, message: '' };
  var lastVisible = [];

  // ---------------------------------------------------------------- prefs


  function loadPrefs() {
    var d = {
      view: 'artists', layout: 'posters', sortKey: 'artist', sortDir: 'asc', filter: 'all', type: 'any', size: 'medium',
      // Activity → History: Lidarr's list (one row per track) instead of ours (one row per album and
      // event); ours is the default. Albums per page in ours.
      historyTracks: false, historyPageSize: 20,
      // Hide filters (icons in the header bar): filter key -> true, the same on every page.
      hide: {},
      // The Library shows Lidarr's "Monitored Only" filter because of the Unmonitored hide filter.
      hideLibrarySet: false,
      // Library → Playlists, a playlist's songs: sort and status filter.
      plSortKey: 'position', plSortDir: 'asc', plFilter: 'all',
      // Wanted → Playlist Songs: the same, for the songs of all playlists.
      plwSortKey: 'playlist', plwSortDir: 'asc', plwFilter: 'all',
      // Library → Playlists: the "This Is" section folded away.
      plThisIsFolded: false,
      // Interactive Search: search by the album name alone (kept until switched off).
      isAlbumOnly: false
    };
    try {
      var s = JSON.parse(localStorage.getItem(PREFS_KEY) || '{}');
      for (var k in s) if (Object.prototype.hasOwnProperty.call(d, k)) d[k] = s[k];
    } catch (e) { /* ignore */ }
    d.historyTracks = d.historyTracks === true;
    d.isAlbumOnly = d.isAlbumOnly === true;
    var perPage = Math.round(Number(d.historyPageSize));
    d.historyPageSize = perPage >= 1 && perPage <= 250 ? perPage : 20;
    // Earlier versions kept one set per page ({ artist: {...}, albums: {...}, wanted: {...} }): merged.
    var old = d.hide || {};
    var sets = ['artist', 'albums', 'wanted'].some(function (pg) { return old[pg] && typeof old[pg] === 'object'; })
      ? ['artist', 'albums', 'wanted'].map(function (pg) { return old[pg] || {}; }) : [old];
    var hide = {};
    HIDE_FILTERS.forEach(function (f) { if (sets.some(function (o) { return o[f.key] === true; })) hide[f.key] = true; });
    d.hide = hide;
    d.hideLibrarySet = d.hideLibrarySet === true;
    if (!SIZES[d.size]) d.size = 'medium';
    if (d.layout !== 'table') d.layout = 'posters';
    if (d.view !== 'albums') d.view = 'artists';
    return d;
  }

  function savePrefs() {
    try { localStorage.setItem(PREFS_KEY, JSON.stringify(prefs)); } catch (e) { /* ignore */ }
  }

  function setView(view, layout) {
    var changed = prefs.view !== view;
    prefs.view = view;
    if (layout) prefs.layout = layout;
    savePrefs();
    if (changed && select.on) setSelectMode(false);
    sync();
    if (isOurView() && document.getElementById('av-root')) {
      if (changed) {
        var body = document.getElementById('av-body');
        if (body) body.scrollTop = 0;
        tableScrollX = 0;
      }
      ensureData();
      render();
    }
  }

  // True when the Library screen should show one of our views instead of Lidarr's artist index.
  function isOurView() {
    return prefs.view === 'albums';
  }

  function ensureData() {
    loadAlbums(false);
  }

  // ---------------------------------------------------------------- Lidarr CSS module classes

  // Lidarr's classes look like "PageToolbar-toolbar-YMl38"; the hash changes per build, so find
  // them in the loaded stylesheets by their stable "Component-local" prefix.
  var classMap = {};
  var lastScan = 0;
  var scannedSheets = -1;

  function scanStyles() {
    lastScan = Date.now();
    scannedSheets = document.styleSheets.length;
    var re = /\.([A-Z][A-Za-z0-9]*-[A-Za-z0-9]+)-([A-Za-z0-9_-]{5})(?![A-Za-z0-9_-])/g;
    function walk(rules) {
      for (var i = 0; i < rules.length; i++) {
        var r = rules[i];
        if (r.cssRules) walk(r.cssRules);
        if (!r.selectorText) continue;
        var m;
        re.lastIndex = 0;
        while ((m = re.exec(r.selectorText))) {
          if (!classMap[m[1]]) classMap[m[1]] = m[1] + '-' + m[2];
        }
      }
    }
    for (var i = 0; i < document.styleSheets.length; i++) {
      try { walk(document.styleSheets[i].cssRules); } catch (e) { /* cross-origin sheet */ }
    }
  }

  var clsRetry = 0;

  function cls(name) {
    // Rescan for a missing class when a stylesheet came or went (lazy-loaded pages), else every 10s.
    if (!classMap[name]) {
      var age = Date.now() - lastScan;
      var changed = document.styleSheets.length !== scannedSheets;
      // While the page is held back for us (see sync), look often: it shows once the classes are found.
      var starting = document.documentElement.classList.contains('av-loading');
      if (age > 10000 || (age > 1000 && changed) || (starting && age > 50)) scanStyles();
      // A stylesheet came less than a second after the last scan: look again once that second is
      // over, even if nothing on the page changes by then.
      else if (changed && !clsRetry) clsRetry = setTimeout(function () { clsRetry = 0; schedule(); }, 1050 - age);
    }
    return classMap[name] || '';
  }

  // A stylesheet that finished loading changes no element: sync for it.
  document.addEventListener('load', function (e) {
    if (e.target && e.target.tagName === 'LINK') schedule();
  }, true);

  function qa(name, root) {
    var c = cls(name);
    return c ? Array.prototype.slice.call((root || document).querySelectorAll('.' + c)) : [];
  }

  function q(name, root) {
    return qa(name, root).filter(notOurs)[0] || null;
  }

  // Our own nodes: never taken for Lidarr's (some carry its classes), and DOM changes inside them
  // don't need a sync.
  var OWN_NODES = '#av-root, #av-pl-root, .av-menu, .av-modal-bg, #av-toasts, .av-artist-rel, .av-artist-auto, .av-wanted-auto, ' +
    '.av-relnote, .av-mi-btn, .av-edit-proxy, .av-hdr, .av-hfilters, .av-rr-info, .av-mi, .av-mi-fit, .av-is, .av-is-files, .av-is-folder, .av-dl-ext, .av-ibadge, .av-auto-note, #av-hist, #av-hist-btn, #av-plq, .av-plq-remove, .av-side-child, .av-act-badge, .av-plm, .av-pl-del, .av-pager, .av-artist-search';

  function notOurs(el) {
    return !el.closest(OWN_NODES);
  }

  // ---------------------------------------------------------------- routing

  function relPath() {
    var p = location.pathname;
    if (urlBase && p.indexOf(urlBase) === 0) p = p.slice(urlBase.length);
    return p || '/';
  }

  function isLibrary() {
    return relPath() === '/';
  }

  // Navigate inside Lidarr's single-page app: push the URL and let React Router pick it up.
  function navigate(path) {
    if (isLibrary()) savedScroll = (document.getElementById('av-body') || {}).scrollTop || 0;
    history.pushState({ key: Math.random().toString(36).slice(2, 8), state: undefined }, '', urlBase + path);
    window.dispatchEvent(new PopStateEvent('popstate', { state: history.state }));
  }

  ['pushState', 'replaceState'].forEach(function (fn) {
    var orig = history[fn];
    history[fn] = function () {
      var r = orig.apply(this, arguments);
      schedule();
      return r;
    };
  });
  window.addEventListener('popstate', schedule);

  // ---------------------------------------------------------------- data

  // Fetched once (and again only after a failure, e.g. on the login page).
  var apiKeyPromise = null;

  function apiKey() {
    if (window.Lidarr && window.Lidarr.apiKey) return Promise.resolve(window.Lidarr.apiKey);
    if (!apiKeyPromise) {
      apiKeyPromise = fetch(urlBase + '/initialize.json', { credentials: 'same-origin' })
        .then(function (r) {
          if (!r.ok) throw new Error('initialize.json: HTTP ' + r.status);
          return r.json();
        })
        .then(function (j) { return j.apiKey; });
      apiKeyPromise.catch(function () { apiKeyPromise = null; });
    }
    return apiKeyPromise;
  }

  // Lidarr's API (/api/v1). Rejects on an HTTP error.
  function api(method, path, body) {
    return apiKey().then(function (key) {
      return fetch(urlBase + '/api/v1' + path, {
        method: method,
        headers: { 'X-Api-Key': key, 'Content-Type': 'application/json' },
        body: body === undefined ? undefined : JSON.stringify(body)
      });
    }).then(function (r) {
      if (!r.ok) throw new Error(method + ' ' + path + ': HTTP ' + r.status);
      return r;
    });
  }

  // The plugin's own endpoints (AlbumManagerStartupFilter): GET without a body, POST with one.
  // keepalive: the request completes even when the page is left or reloaded right after.
  function pluginApi(name, body, keepalive) {
    return apiKey().then(function (key) {
      var post = body !== undefined;
      return fetch(urlBase + '/albummanager/api/' + name, {
        method: post ? 'POST' : 'GET',
        keepalive: !!keepalive,
        headers: post ? { 'X-Api-Key': key, 'Content-Type': 'application/json' } : { 'X-Api-Key': key },
        body: post ? JSON.stringify(body) : undefined
      });
    });
  }

  // A plugin response, or an error with the server's message ({ error }) when it failed.
  function okOrThrow(r) {
    if (r.ok) return r;
    return r.json().catch(function () { return {}; }).then(function (j) {
      throw new Error(j && j.error ? j.error : 'HTTP ' + r.status);
    });
  }

  var albumsPromise = null;
  var reloadQueued = null;

  // Resolves with the album list.
  // A forced reload during a load runs once that load ends, since it may predate the change.
  function loadAlbums(force) {
    if (data.loading) {
      if (!force) return albumsPromise;
      if (!reloadQueued) {
        reloadQueued = albumsPromise.then(function () {
          reloadQueued = null;
          return loadAlbums(true);
        });
      }
      return reloadQueued;
    }
    if (!force && data.albums && Date.now() - data.loadedAt < 60000) return Promise.resolve(data.albums);
    data.loading = true;
    data.error = null;
    render();
    var startedAt = Date.now();
    // The plugin's album list comes with the release check (one read of the library, without what
    // we don't use). Should it fail (e.g. a Lidarr update changed what it's built with): Lidarr's
    // own list, with the release check alongside.
    albumsPromise = pluginApi('albums')
      .then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (j) {
        applyReleaseCheck(j.check || {});
        applyPlaylistOnly(j.playlistOnly);
        return j.albums;
      }, function (e) {
        if (window.console) console.warn('[AlbumManager] album list, using Lidarr\'s', e);
        var check = loadReleaseCheck();
        return api('GET', '/album')
          .then(function (r) { return r.json(); })
          .then(function (albums) { return check.then(function () { return albums; }); });
      })
      .then(function (albums) {
        reapplyHubAlbums(albums, startedAt);
        data.albums = albums;
        data.loadedAt = Date.now();
        data.loadMs = data.loadedAt - startedAt;
      })
      .catch(function (e) { data.error = e.message || String(e); })
      .then(function () {
        data.loading = false;
        render();
        return data.albums || [];
      });
    return albumsPromise;
  }

  // Downloaded albums whose selected release disagrees with the plugin's release rules
  // (served by the plugin itself; see AlbumManagerStartupFilter / ReleaseRulesService).
  data.mismatch = {};
  data.verdicts = {};
  data.rulesActive = 0;
  data.recycleBin = ''; // Lidarr's recycle bin folder ('': deleted files are gone for good)

  // Albums in Lidarr only for playlist songs (the Hide filter); none from Lidarr's own list.
  function applyPlaylistOnly(ids) {
    var map = {};
    (ids || []).forEach(function (id) { map[id] = true; });
    data.playlistOnly = map;
    data.playlistAny = !!(ids && ids.length);
  }

  function applyReleaseCheck(j) {
    var map = {};
    (j.mismatches || []).forEach(function (m) { map[m.albumId] = m; });
    data.mismatch = map;
    data.verdicts = j.albums || {};
    data.rulesActive = j.rules || 0;
    data.recycleBin = j.recycleBin || '';
  }

  // After a failure again in 5s, 10s … at most a minute, until it works (the rules' markers would
  // be missing until the next reload otherwise).
  var checkRetry = { wait: 0, timer: 0 };

  function loadReleaseCheck() {
    return pluginApi('release-check')
      .then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (j) {
        applyReleaseCheck(j);
        checkRetry.wait = 0;
      })
      .catch(function (e) {
        if (window.console) console.warn('[AlbumManager] release check failed', e);
        checkRetry.wait = Math.min(60000, checkRetry.wait ? checkRetry.wait * 2 : 5000);
        clearTimeout(checkRetry.timer);
        checkRetry.timer = setTimeout(function () { loadReleaseCheck().then(function () { render(); schedule(); }); }, checkRetry.wait);
      });
  }

  // ---------------------------------------------------------------- download queue

  // Lidarr's download queue per album, for the "downloading" indicators (our views, artist page,
  // album/artist headers, Wanted, Library). Reloaded when Lidarr announces queue changes over
  // SignalR, and every 20s while something is queued (progress).
  data.queue = {};     // albumId -> queue items
  var queueSig = '';   // what the indicators show; changes trigger a repaint
  var queueLoading = false, queueAgain = false, queueTimer = 0, queueLoadedAt = 0;

  function loadQueue() {
    if (queueLoading) { queueAgain = true; return; }
    queueLoading = true;
    api('GET', '/queue/details?includeArtist=false&includeAlbum=false')
      .then(function (r) { return r.json(); })
      .then(function (items) {
        var map = {};
        (items || []).forEach(function (x) { if (x.albumId) (map[x.albumId] = map[x.albumId] || []).push(x); });
        var before = data.queue;
        data.queue = map;
        queueLoadedAt = Date.now();
        var sig = JSON.stringify(Object.keys(map).sort().map(function (id) { return [id, dlChip(Number(id))]; }));
        if (sig !== queueSig) {
          queueSig = sig;
          onQueueChanged(Object.keys(before).sort().join() !== Object.keys(map).sort().join());
        }
      })
      .catch(function (e) {
        if (window.console) console.warn('[AlbumManager] queue', e);
        setTimeout(queueSoon, 10000);
      })
      .then(function () {
        queueLoading = false;
        if (queueAgain) { queueAgain = false; queueSoon(); }
      });
  }

  function queueSoon() {
    if (queueTimer) return;
    queueTimer = setTimeout(function () { queueTimer = 0; loadQueue(); }, 1500);
  }

  // Progress while something is queued; and every 20s while Lidarr's live updates don't come
  // through (SignalR pings every 15s: none for a minute means another transport, e.g. behind a
  // proxy without WebSockets, or no connection).
  setInterval(function () {
    var hubQuiet = Date.now() - hubSeenAt > 60000;
    if (document.visibilityState === 'visible' && (Object.keys(data.queue).length || hubQuiet) && Date.now() - queueLoadedAt > 15000) loadQueue();
  }, 20000);

  // One queue item -> what to show. kind: downloading, queued, importing, importFailed, failed.
  function dlItem(x) {
    var st = String(x.status || '').toLowerCase();
    var tds = String(x.trackedDownloadState || '');
    var pct = x.size ? Math.max(0, Math.min(100, Math.floor((1 - (x.sizeleft || 0) / x.size) * 100))) : 0;
    var warn = x.trackedDownloadStatus === 'warning' || st === 'warning' || !!x.errorMessage;
    var kind, label;
    if (/^import(Failed|Blocked)$/.test(tds)) { kind = 'importFailed'; label = 'Import failed'; }
    else if (/fail/i.test(tds) || st === 'failed' || x.trackedDownloadStatus === 'error') { kind = 'failed'; label = 'Download failed'; }
    else if (/^import(Pending|ing)$/.test(tds) || st === 'completed') { kind = 'importing'; label = 'Importing'; }
    else if (st === 'paused') { kind = 'queued'; label = 'Paused'; }
    else if (st === 'delay') { kind = 'queued'; label = 'Pending'; }
    else if (st === 'downloadclientunavailable') { kind = 'queued'; label = 'Client unavailable'; }
    else if (st === 'queued' && pct === 0) { kind = 'queued'; label = 'Queued'; }
    else { kind = 'downloading'; label = 'Downloading'; }
    return { kind: kind, label: label, pct: pct, warn: warn && !dlFailed(kind), item: x };
  }

  var DL_RANK = { importing: 5, downloading: 4, queued: 3, importFailed: 2, failed: 1 };

  // Queue state of an album (the most advanced of its queue items), or null.
  function dlState(albumId) {
    var items = data.queue[albumId];
    if (!items || !items.length) return null;
    var all = items.map(dlItem).sort(function (x, y) { return DL_RANK[y.kind] - DL_RANK[x.kind] || y.pct - x.pct; });
    return { main: all[0], all: all };
  }

  // "Downloading 45%", "Queued", "Paused 12%"…: a queue item's state with its progress.
  function dlText(d) {
    return d.label + (d.kind === 'downloading' || (d.kind === 'queued' && d.pct) ? ' ' + d.pct + '%' : '');
  }

  function dlFailed(kind) {
    return kind === 'importFailed' || kind === 'failed';
  }

  function timeLeft(s) {
    var m = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(String(s || ''));
    if (!m) return '';
    var h = (Number(m[1] || 0) * 24) + Number(m[2]), min = Number(m[3]);
    if (!h && !min) return 'less than a minute';
    return h ? h + ' h ' + min + ' min' : min + ' min';
  }

  function dlTip(st) {
    var lines = st.all.map(function (d) {
      var x = d.item;
      var l = [dlText(d) + ': ' + (x.title || '')];
      if (x.size && x.sizeleft && !dlFailed(d.kind)) {
        l.push(formatBytes(x.size - x.sizeleft) + ' of ' + formatBytes(x.size) + (timeLeft(x.timeleft) ? ', about ' + timeLeft(x.timeleft) + ' left' : ''));
      }
      if (x.downloadClient) l.push('Download client: ' + x.downloadClient);
      if (x.errorMessage) l.push('⚠ ' + x.errorMessage);
      var msgs = (x.statusMessages || []).filter(function (m) { return m && m.title; });
      msgs.slice(0, 4).forEach(function (m) {
        l.push('⚠ ' + m.title + (m.messages && m.messages.length ? ': ' + m.messages.join('; ') : ''));
      });
      if (msgs.length > 4) l.push('… and ' + (msgs.length - 4) + ' more messages');
      return l.join('\n');
    });
    var hint = (st.main.kind === 'importFailed' ? 'Lidarr couldn\'t import it: import it by hand (Manual Import) or remove it.\n' : '') +
      'Click to open Activity → Queue.';
    return lines.join('\n\n') + '\n\n' + hint;
  }

  // A ring with a gap that turns, like Lidarr's search spinner (which is dots in a circle).
  var ARC = '<svg class="av-arc" viewBox="0 0 16 16" width="1em" height="1em" aria-hidden="true"><circle cx="8" cy="8" r="6.3" fill="none"' +
    ' stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-dasharray="28 11.6"/></svg>';

  function dlIcon(kind) {
    return dlFailed(kind) ? '⚠' : ARC;
  }

  // Queued, downloading or importing (not a failed download).
  function isActiveDl(st) {
    return !!st && /^(downloading|queued|importing)$/.test(st.main.kind);
  }

  // The album's download indicator (empty when it isn't in the queue). mini: icon only.
  function dlChip(albumId, mini) {
    var st = dlState(albumId);
    if (!st) return '';
    var d = st.main;
    var icon = dlIcon(d.kind);
    var text = d.kind === 'downloading' ? d.pct + '%' : dlText(d);
    if (d.warn) text += ' ⚠';
    if (st.all.length > 1) text += ' (' + st.all.length + ')';
    return '<span class="av-dl av-dl-' + d.kind + (mini ? ' av-dl-mini' : '') + '" data-av-queue title="' + esc(dlTip(st)) + '">' +
      '<span class="av-dl-i">' + icon + '</span>' + (mini ? '' : '<span>' + esc(text) + '</span>') + '</span>';
  }

  // Our own views have slots (.av-dlslot) that are refilled in place; Lidarr's pages are redone
  // by the decorators. A different set of queued albums re-renders the "In Download Queue" filter.
  function onQueueChanged(membershipChanged) {
    paintQueue();
    plqRender(); // playlist songs waiting on their whole album
    schedule();
    if (membershipChanged && isLibrary() && isOurView() && prefs.filter === 'downloading') {
      var act = document.activeElement;
      if (!(act && act.tagName === 'SELECT' && act.closest('#av-root')) && !document.querySelector('.av-modal-bg')) keepScroll(renderContent);
    }
  }

  function paintQueue() {
    var root = document.getElementById('av-root');
    if (!root) return;
    var count = root.querySelector('.av-dlcount');
    if (count) count.textContent = String(Object.keys(data.queue).length);
    Array.prototype.forEach.call(root.querySelectorAll('.av-dlslot'), function (slot) {
      var html = dlChip(Number(slot.getAttribute('data-av-dl')), slot.hasAttribute('data-av-mini'));
      if (slot.__avHtml !== html) { slot.__avHtml = html; slot.innerHTML = html; }
    });
  }

  function dlSlot(albumId, mini) {
    return '<span class="av-dlslot" data-av-dl="' + albumId + '"' + (mini ? ' data-av-mini' : '') + '>' + dlChip(albumId, mini) + '</span>';
  }

  // Puts, updates or removes an album's indicator inside one of Lidarr's elements (at the end, or
  // before `before`). Only touches the DOM when something changed (the MutationObserver re-syncs).
  function placeDl(host, albumId, before, mini) {
    var el = host.querySelector(':scope > .av-dl-ext');
    var html = albumId ? dlChip(albumId, mini) : '';
    if (!html) { if (el) el.remove(); return; }
    if (!el) {
      el = document.createElement('span');
      el.className = 'av-dl-ext' + (mini ? ' av-dl-ext-mini' : '');
    }
    if (before ? el.nextSibling !== before : el.parentNode !== host) host.insertBefore(el, before || null);
    if (el.__avHtml !== html) { el.__avHtml = html; el.innerHTML = html; }
  }

  // Lidarr shows a running search in the album's search button (its magnifier turns into a
  // spinner). While the album is queued/downloading/importing, that button shows our turning ring
  // instead and opens Activity → Queue; Lidarr's own spinner wins while it searches. withLabel: the
  // album page toolbar button, whose label then reads e.g. "Downloading 49%". Returns true when shown.
  function dlButton(btn, albumId, withLabel) {
    var st = albumId ? dlState(albumId) : null;
    var on = isActiveDl(st) && !btn.querySelector(':scope > svg.fa-spin');
    var ring = btn.querySelector(':scope > .av-arc');
    var label = btn.querySelector('.av-dlbtn-label');
    if (!on) {
      if (btn.hasAttribute('data-av-dlbtn')) {
        if (ring) ring.remove();
        if (label) label.remove();
        btn.title = btn.getAttribute('data-av-title') || '';
        ['data-av-dlbtn', 'data-av-queue', 'data-av-title'].forEach(function (k) { btn.removeAttribute(k); });
      }
      return false;
    }
    ensureStyle();
    var d = st.main;
    if (!btn.hasAttribute('data-av-dlbtn')) {
      btn.setAttribute('data-av-title', btn.title || '');
      btn.setAttribute('data-av-dlbtn', '');
      btn.setAttribute('data-av-queue', '');
    }
    var icon = btn.querySelector(':scope > svg:not(.av-arc)');
    if (!ring) {
      var tpl = document.createElement('template');
      tpl.innerHTML = ARC;
      ring = tpl.content.firstChild;
      btn.insertBefore(ring, btn.firstChild);
    }
    // Same size and alignment classes as Lidarr's icon, coloured by state.
    var ringCls = 'av-arc av-arc-' + d.kind + (icon ? ' ' + (icon.getAttribute('class') || '').replace(/\bfa-[\w-]+/g, '').trim() : '');
    if (ring.getAttribute('class') !== ringCls) ring.setAttribute('class', ringCls);
    if (icon && ring.style.fontSize !== icon.style.fontSize) ring.style.fontSize = icon.style.fontSize;
    var tip = dlTip(st);
    if (btn.title !== tip) btn.title = tip;
    if (withLabel) {
      var orig = Array.prototype.slice.call(btn.querySelectorAll('div')).filter(function (el) {
        return !el.children.length && !el.classList.contains('av-dlbtn-label') && el.textContent.trim();
      })[0];
      if (orig) {
        if (!label) {
          label = document.createElement('div');
          label.className = orig.className + ' av-dlbtn-label';
        }
        if (label.nextSibling !== orig) orig.parentNode.insertBefore(label, orig);
        var text = dlText(d);
        if (label.textContent !== text) label.textContent = text;
      }
    }
    return true;
  }

  // The search cell of an album row (artist page, Wanted): Search and Interactive Search.
  function rowSearchCell(tr) {
    var c = cls('AlbumSearchCell-AlbumSearchCell');
    return (c && tr.querySelector('td.' + c)) || null;
  }

  // The row's automatic-search button, if it's there.
  function rowSearchButton(tr) {
    var cell = rowSearchCell(tr);
    var btn = cell && cell.querySelector('button');
    return btn && (btn.hasAttribute('data-av-dlbtn') || btn.querySelector('svg[data-icon="magnifying-glass"], svg.fa-spin')) ? btn : null;
  }

  // The row's Interactive Search button, if it's there.
  function rowInteractiveButton(tr) {
    var cell = rowSearchCell(tr);
    return cell ? Array.prototype.slice.call(cell.querySelectorAll('button')).filter(function (b) {
      return b.hasAttribute('data-av-isearch') || b.querySelector(':scope > svg[data-icon="user"]');
    })[0] || null : null;
  }

  var QUEUE_LOCK_TIP = 'Interactive Search is off while this album is in the download queue.';

  // While the album is queued, downloading or importing, its Interactive Search button doesn't search
  // (like its Search button, see dlButton): it is dimmed and opens Activity → Queue.
  function queueLock(btn, albumId) {
    var st = albumId ? dlState(albumId) : null;
    if (!isActiveDl(st)) {
      if (btn.hasAttribute('data-av-isearch')) {
        btn.title = btn.getAttribute('data-av-title') || '';
        ['data-av-isearch', 'data-av-queue', 'data-av-title'].forEach(function (k) { btn.removeAttribute(k); });
      }
      return;
    }
    ensureStyle();
    if (!btn.hasAttribute('data-av-isearch')) {
      btn.setAttribute('data-av-title', btn.title || '');
      btn.setAttribute('data-av-isearch', '');
      btn.setAttribute('data-av-queue', '');
    }
    var d = st.main;
    var tip = QUEUE_LOCK_TIP + '\n' + dlText(d) + ': ' + (d.item.title || '') + '\n\nClick to open Activity → Queue.';
    if (btn.title !== tip) btn.title = tip;
  }

  // The indicators open Activity → Queue (also when they sit inside a link, e.g. on a cover).
  document.addEventListener('click', function (e) {
    var chip = e.target && e.target.closest && e.target.closest('[data-av-queue]');
    if (!chip || e.button !== 0) return;
    if (select.on && chip.closest('#av-root')) return; // select mode: the click selects the album
    e.preventDefault();
    e.stopImmediatePropagation();
    if (chip.hasAttribute('data-av-isearch')) toast(QUEUE_LOCK_TIP);
    navigate('/activity/queue');
  }, true);

  // Lidarr's per-album "Automatically Switch Release" flag decides whether the release rules manage
  // the album. Off: the selected release is fixed (chosen by hand); the plugin leaves it alone and
  // Lidarr only imports that release. See ReleaseRulesService.
  function managed(a) {
    return !a || a.anyReleaseOk !== false;
  }

  var AUTO_TIP = 'Auto Release (Lidarr\'s "Automatically Switch Release")\n' +
    'On: the release rules choose the release.\n' +
    'Off: the release stays fixed; Lidarr imports only that release.\n' +
    'Choosing a release other than the rules pick turns it off.';

  // Is the album's selected release different from the one the release rules pick?
  // Downloaded albums come from the server check; for the rest we compare with the
  // rules' pick (including the most-common-track-count fallback when nothing matches).
  // Albums with a fixed release (Auto Release off) are never "wrong".
  function wrongRelease(a) {
    if (!managed(a)) return null;
    var m = data.mismatch[a.id];
    if (m) {
      return { reason: m.reason, current: m.currentReleaseId, preferred: m.preferredReleaseId, downloaded: true,
        canMove: !!m.filesCanMove, unmatched: m.filesUnmatched || 0 };
    }
    var v = data.verdicts[a.id];
    var r = selectedRelease(a);
    if (!v || !r || !v.preferredReleaseId || r.id === v.preferredReleaseId) return null;
    var failing = v.failingReleaseIds || [];
    var reason = failing.indexOf(v.preferredReleaseId) >= 0 ? 'noMatch'
      : failing.indexOf(r.id) >= 0 ? 'excluded' : 'preferred';
    return { reason: reason, current: r.id, preferred: v.preferredReleaseId, downloaded: false };
  }

  // Can the album's downloaded files follow a switch from release cur to next that you make yourself?
  // With the same track count, yes: each file moves to the track with its song (TrackMatch on the
  // server), and files whose song the new release lacks become unmapped. Another track count means
  // removing the files first. (The rules switch an album on their own only when every file's song is
  // there: release-check's filesCanMove for their pick.)
  function filesFit(a, cur, next) {
    return !a || !cur || !next || !(stats(a).have > 0) || cur.trackCount === next.trackCount;
  }

  function misfitText(cur, next) {
    return 'has ' + next.trackCount + ' tracks, the files\' release ' + cur.trackCount;
  }

  // Why the rules' pick is a fallback (no release passes the filters); see ReleaseRulesService.Choose.
  function fallbackWhy(a) {
    var v = data.verdicts[a.id] || {};
    return (v.fallback === 'mustContain'
      ? 'No release passes Must Contain, so the rules rank those passing Must Not Contain'
      : 'No release passes the filters, so the rules rank all releases') +
      ' (by score, then ' + countBasis(a) + ').';
  }

  // What decided the fallback pick's track count: albums with files go by the track count of the
  // release their files are on, the others by the most common one.
  function countBasis(a) {
    var v = data.verdicts[a.id];
    var pick = v && relById(a, v.preferredReleaseId);
    return v && v.filesTrackCount > 0 && pick && pick.trackCount === v.filesTrackCount
      ? 'the track count of the downloaded files (' + v.filesTrackCount + ')' : 'the most common track count';
  }

  function mismatchText(a) {
    var m = wrongRelease(a);
    if (!m) return '';
    var cr = relById(a, m.current), pr = relById(a, m.preferred);
    function rel(r, id) { return r ? releaseOption(a, r) : 'release ' + id; }
    var cur = (m.downloaded ? 'Downloaded as ' : 'Selected: ') + rel(cr, m.current);
    var pref = rel(pr, m.preferred);
    var t;
    if (m.reason === 'noMatch') t = cur + '. ' + fallbackWhy(a) + ' Their pick: ' + pref + '.';
    else if (m.reason === 'excluded') t = cur + ' (excluded by your rules). Rules pick: ' + pref + '.';
    else t = cur + '. Rules pick: ' + pref + '.';
    t += !m.downloaded
      ? '\nFix: choose the rules pick, or Select Albums → Apply Release Rules.'
      : m.canMove
        ? '\nFix: choose the rules pick, or Select Albums → Apply Release Rules. The files move along (same songs).'
        : cr && pr && cr.trackCount === pr.trackCount
          ? '\nThe rules pick lacks the songs of ' + plural(m.unmatched, 'file') + ', so the rules don\'t switch it. ' +
            'Choosing it yourself moves the other files; ' + (m.unmatched === 1 ? 'that one goes' : 'those go') + ' to Unmapped Files. Or turn Auto Release off to keep this release.'
          : '\nThe rules pick ' + (cr && pr ? misfitText(cr, pr) : 'has another track count') +
            ', so the files can\'t move to it: switching removes them first (you\'ll be asked). Or turn Auto Release off to keep this release.';
    return t;
  }

  // ---------------------------------------------------------------- helpers

  function esc(s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }

  // "1 album", "3 albums".
  function plural(n, word) {
    return n + ' ' + word + (n === 1 ? '' : 's');
  }

  // Natural, case- and accent-insensitive text order.
  // One shared collator: localeCompare with options builds a new one on every call.
  var collator = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });
  function byText(x, y) { return collator.compare(x, y); }

  function fold(s) {
    return String(s || '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();
  }

  function stats(a) {
    var s = a.statistics || {};
    var have = s.trackFileCount || 0;
    var total = s.totalTrackCount || s.trackCount || 0;
    var pct = total ? Math.min(100, (have / total) * 100) : 0;
    return { have: have, total: total, pct: pct, size: s.sizeOnDisk || 0 };
  }

  function isComplete(st) {
    return st.total > 0 && st.have >= st.total;
  }

  function statusKind(a, st) {
    if (isComplete(st)) return 'complete';
    return a.monitored ? 'missing' : 'unmonitored';
  }

  function formatBytes(b) {
    if (!b) return '0 B';
    var u = ['B', 'KiB', 'MiB', 'GiB', 'TiB'];
    var i = Math.min(u.length - 1, Math.floor(Math.log(b) / Math.log(1024)));
    return (b / Math.pow(1024, i)).toFixed(i > 2 ? 1 : 0) + ' ' + u[i];
  }

  function coverUrl(a) {
    var img = (a.images || []).filter(function (i) { return i.coverType === 'cover'; })[0];
    if (!img) return { local: '', remote: a.remoteCover || '' };
    return {
      local: img.url ? img.url.replace('cover.jpg', 'cover-250.jpg') : '',
      remote: img.remoteUrl || a.remoteCover || ''
    };
  }

  function artistName(a) {
    return (a.artist && a.artist.artistName) || '';
  }

  function releaseTime(a) {
    var t = a.releaseDate ? Date.parse(a.releaseDate) : NaN;
    return isNaN(t) ? null : t;
  }

  // ---------------------------------------------------------------- filtering & sorting

  var FILTERS = [
    ['all', 'All'],
    ['monitored', 'Monitored Only'],
    ['unmonitored', 'Unmonitored Only'],
    ['missing', 'Missing Tracks'],
    ['complete', 'All Tracks Downloaded'],
    ['wrongRelease', 'Wrong Release'],
    ['fixed', 'Fixed Release (Auto Release off)'],
    ['downloading', 'In Download Queue'],
    ['playlist', 'Playlist Songs']
  ];

  var SORTS = [
    ['artist', 'Artist'],
    ['title', 'Album Title'],
    ['type', 'Type'],
    ['releaseDate', 'Release Date'],
    ['release', 'Release'],
    ['progress', 'Tracks'],
    ['size', 'Size on Disk']
  ];

  // The release Lidarr is set to use for an album (the monitored entry in album.releases).
  function selectedRelease(a) {
    var rs = a.releases || [];
    for (var i = 0; i < rs.length; i++) if (rs[i].monitored) return rs[i];
    return null;
  }

  function relById(a, id) {
    return (a.releases || []).filter(function (x) { return x.id === id; })[0];
  }

  function releaseText(r) {
    if (!r) return '';
    var parts = [];
    if (r.format) parts.push(r.format);
    if (r.trackCount) parts.push(plural(r.trackCount, 'track'));
    if (r.country && r.country.length) parts.push(r.country[0]);
    return parts.join(' · ');
  }

  function releaseTooltip(a, r) {
    if (!r) return 'No release selected';
    var lines = [r.title + (r.disambiguation ? ' (' + r.disambiguation + ')' : '')];
    if (r.format) lines.push('Format: ' + r.format + (r.mediumCount > 1 ? ' (' + r.mediumCount + ' discs)' : ''));
    if (r.trackCount) lines.push('Tracks: ' + r.trackCount);
    if (r.country && r.country.length) lines.push('Country: ' + r.country.join(', '));
    if (r.label && r.label.length) lines.push('Label: ' + r.label.join(', '));
    if (r.status) lines.push('Status: ' + r.status);
    var n = (a.releases || []).length;
    if (n > 1) lines.push(n + ' releases available');
    return lines.join('\n');
  }

  function pickSort(key) {
    if (prefs.sortKey === key) {
      prefs.sortDir = prefs.sortDir === 'asc' ? 'desc' : 'asc';
    } else {
      prefs.sortKey = key;
      prefs.sortDir = key === 'artist' || key === 'title' || key === 'type' || key === 'release' || key === 'auto' ? 'asc' : 'desc';
    }
    savePrefs();
    renderContent();
  }

  function visibleAlbums() {
    var words = searchWords(headerSearch.term);
    var list = (data.albums || []).filter(function (a) {
      if (words.length && !matchesSearch(artistName(a) + ' ' + (a.title || ''), words)) return false;
      var st = stats(a);
      switch (prefs.filter) {
        case 'monitored': if (!a.monitored) return false; break;
        case 'unmonitored': if (a.monitored) return false; break;
        case 'missing': if (!(a.monitored && !isComplete(st))) return false; break;
        case 'complete': if (!isComplete(st)) return false; break;
        case 'wrongRelease': if (!wrongRelease(a)) return false; break;
        case 'fixed': if (managed(a)) return false; break;
        case 'downloading': if (!data.queue[a.id]) return false; break;
        case 'playlist': if (!plLib.byAlbum[a.id]) return false; break;
      }
      if (prefs.type !== 'any' && (a.albumType || 'Other') !== prefs.type) return false;
      return true;
    });
    // Hide filters (header icons), on top of the Filter menu.
    var hideBy = activeHideFilters('albums');
    hiddenCount.albums = 0;
    if (hideBy.length) {
      list = list.filter(function (a) {
        var h = albumHidden(a, hideBy);
        if (h) hiddenCount.albums++;
        return !h;
      });
    }

    var dir = prefs.sortDir === 'desc' ? -1 : 1;
    function byDate(x, y) {
      var tx = releaseTime(x), ty = releaseTime(y);
      if (tx === ty) return 0;
      if (tx === null) return 1;
      if (ty === null) return -1;
      return tx - ty;
    }
    function artistKey(a) { return (a.artist && a.artist.sortName) || artistName(a); }

    // The Auto column is hidden without release rules; sort by artist then.
    var sortKey = prefs.sortKey === 'auto' && !data.rulesActive ? 'artist' : prefs.sortKey;
    // Keys worked out once per album rather than in every comparison.
    var keyOf = { release: function (a) { return releaseText(selectedRelease(a)); },
      progress: function (a) { return stats(a).pct; }, size: function (a) { return stats(a).size; } }[sortKey];
    var key = {};
    if (keyOf) list.forEach(function (a) { key[a.id] = keyOf(a); });
    list.sort(function (x, y) {
      var r = 0;
      switch (sortKey) {
        case 'title': r = byText(x.title || '', y.title || ''); break;
        case 'type': r = byText(x.albumType || '', y.albumType || '') || byText(artistKey(x), artistKey(y)) || byDate(x, y); break;
        case 'releaseDate': r = byDate(x, y); break;
        case 'release': r = byText(key[x.id], key[y.id]); break;
        case 'auto': r = (managed(x) ? 1 : 0) - (managed(y) ? 1 : 0); break;
        case 'progress':
        case 'size': r = key[x.id] - key[y.id]; break;
        default:
          r = byText(artistKey(x), artistKey(y));
          if (r === 0) return byDate(x, y); // keep each artist's albums in release order
      }
      return r * dir || byText(x.title || '', y.title || '');
    });
    return list;
  }

  // ---------------------------------------------------------------- styles

  function ensureStyle() {
    if (document.getElementById('av-style')) return;
    var sidebar = cls('PageSidebar-sidebarContainer');
    var hide = sidebar ? ':not(.' + sidebar + ')' : ':not(:first-child)';
    var css = [
      '.av-on > :not(#av-root)' + hide + '{display:none !important}',
      // Page buttons under the artist list and our album list.
      '.av-pager{display:flex;justify-content:center;align-items:center;gap:6px;padding:16px 0 8px}',
      '.av-pg{background:none;border:0;padding:6px 8px;cursor:pointer;color:var(--textColor,#ccc);font-size:14px;display:flex;align-items:center}',
      '.av-pg:hover:not(:disabled){color:var(--linkColor,#5d9cec)}',
      '.av-pg:disabled{color:var(--disabledColor,#666);cursor:default}',
      '.av-pg-num{min-width:64px;justify-content:center}',
      '.av-pg-select{background:var(--inputBackgroundColor,#333);color:var(--textColor,#ccc);border:1px solid var(--inputBorderColor,#555);border-radius:4px;padding:3px 6px}',
      // Same sizing trick Lidarr uses (PageContentBody: flex 1 0 1px) so the body scrolls
      // instead of growing the page.
      // clip, not just hidden: a hidden overflow can still be scrolled (focus, scrollIntoView), which
      // shifted the whole view to the left with no way back.
      '#av-root{display:flex;flex-direction:column;flex:1 1 auto;min-width:0;min-height:0;overflow:hidden;overflow:clip}',
      // Too wide for the window (select mode has many buttons): the toolbar scrolls on its own.
      '#av-root .av-toolbar{display:flex;justify-content:space-between;align-items:center;flex:0 0 auto;',
      '  overflow-x:auto;overflow-y:hidden;scrollbar-width:thin;scrollbar-color:var(--scrollbarBackgroundColor) transparent}',
      '#av-root .av-tb-section{display:flex;align-items:center}',
      '#av-root .av-btn{cursor:pointer;user-select:none}',
      '#av-root .av-btn.av-disabled{opacity:.5;pointer-events:none}',
      '#av-root .av-icon{display:flex;justify-content:center;align-items:center;height:21px;font-size:21px}',
      '#av-root .av-icon svg{height:21px;width:auto}',
      '#av-root .av-sep{width:1px;height:40px;margin:0 10px;background:currentColor;opacity:.25}',
      '#av-body{flex:1 0 1px;min-height:0;overflow-y:auto;overflow-x:hidden;padding:20px;',
      '  scrollbar-color:var(--scrollbarBackgroundColor) transparent;scrollbar-width:thin}',
      '#av-table-wrap{overflow-x:auto}',
      // select mode
      '#av-root .av-btn.av-active{color:var(--primaryColor,#5d9cec)}',
      // Select mode is a class on #av-root: the boxes are always rendered, so turning it on/off and
      // selecting albums only patch classes instead of rebuilding every card.
      '#av-root:not(.av-selmode) .av-card > .av-sel,#av-root:not(.av-selmode) .av-selcol{display:none}',
      '#av-root.av-selmode .av-card{cursor:pointer}',
      '#av-root.av-selmode .av-card .av-cover,#av-root.av-selmode .av-card a{pointer-events:none}',
      '.av-card.av-selected{outline:3px solid var(--primaryColor,#5d9cec);outline-offset:-3px}',
      '.av-sel{position:absolute;top:6px;right:6px;z-index:2;display:flex;align-items:center;justify-content:center;width:22px;height:22px;',
      '  border:2px solid #fff;border-radius:4px;background:rgba(0,0,0,.5);color:#fff;box-shadow:0 0 4px rgba(0,0,0,.6)}',
      '.av-sel.av-sel-tb{position:static;width:24px;height:24px;background:transparent;box-shadow:none}',
      '#av-root [hidden]{display:none !important}',
      '.av-selected .av-sel{background:var(--primaryColor,#5d9cec);border-color:var(--primaryColor,#5d9cec)}',
      '.av-cb{display:inline-flex;align-items:center;justify-content:center;width:18px;height:18px;border:1px solid var(--inputBorderColor,#777);',
      '  border-radius:3px;background:var(--inputBackgroundColor,#333);color:#fff;cursor:pointer;vertical-align:middle}',
      '.av-cb.av-on-cb{background:var(--primaryColor,#5d9cec);border-color:var(--primaryColor,#5d9cec)}',
      '#av-table tr[data-id]{cursor:default}',
      '#av-table tr.av-selected-row{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.06))}',
      // select-mode actions: toolbar buttons like Refresh/Select Albums, plus the count and last result
      '#av-actions{display:flex;align-items:center;min-width:0}',
      '#av-actions .av-btn.av-danger:hover{color:var(--dangerColor,#f05050)}',
      '#av-actions .av-btn.av-warn .av-icon{color:var(--warningColor,#ffa500)}',
      '#av-actions .av-btn.av-warn.av-disabled .av-icon{color:inherit}',
      '#av-actions .av-btn.av-warn:hover{color:var(--warningColor,#ffa500)}',
      '#av-root .av-btn.av-disabled.av-running{opacity:1}',
      '.av-a-info{display:flex;flex-direction:column;justify-content:center;min-width:0;max-width:260px;margin-left:10px;line-height:1.3}',
      '.av-a-count{font-weight:bold;white-space:nowrap}',
      '.av-a-msg{font-size:12px;opacity:.75;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}',
      '.av-abtn{padding:6px 16px;font-size:14px;cursor:pointer}',
      '.av-abtn[disabled]{opacity:.5;cursor:default}',
      '.av-modal-bg{position:fixed;inset:0;z-index:10001;display:flex;align-items:center;justify-content:center;padding:16px;',
      '  background:var(--modalBackdropBackgroundColor,rgba(0,0,0,.6))}',
      '.av-modal{width:520px;max-width:100%;max-height:90vh;overflow:auto;border-radius:6px;background:var(--modalBackgroundColor,#2a2a2a);',
      '  color:var(--textColor,#ccc);box-shadow:0 5px 20px rgba(0,0,0,.6)}',
      '.av-modal-head{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:15px 20px;font-size:18px;border-bottom:1px solid var(--borderColor,#555)}',
      '.av-modal-x{flex:0 0 auto;padding:0 4px;border:0;background:none;color:inherit;font-size:26px;line-height:1;opacity:.7;cursor:pointer}.av-modal-x:hover{opacity:1}',
      '.av-modal-body{padding:15px 20px}.av-modal-body ul{margin:6px 0 14px;padding-left:20px}',
      '.av-modal-body label{display:flex;align-items:center;gap:8px;margin:6px 0;cursor:pointer}',
      '.av-del-warn{color:var(--dangerColor,#f05050);font-weight:bold}',
      '.av-modal-foot{display:flex;justify-content:flex-end;gap:10px;padding:15px 20px;border-top:1px solid var(--borderColor,#555)}',
      '#av-table{width:100%;border-collapse:collapse;color:var(--textColor,#ccc);font-size:14px}',
      '#av-table th{padding:8px;text-align:left;font-weight:bold;white-space:nowrap;cursor:pointer;user-select:none}',
      '#av-table th.av-nosort{cursor:default}',
      '#av-table th .av-arrow{margin-left:6px;font-size:10px}',
      '#av-table td{padding:8px;border-top:1px solid var(--borderColor,#555);line-height:1.52857143;white-space:nowrap}',
      '#av-table tbody tr{transition:background-color 500ms}',
      '#av-table tbody tr:hover{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.05))}',
      '#av-table .av-c-title{max-width:420px;overflow:hidden;text-overflow:ellipsis}',
      // A long title gives way to its playlist marker.
      '#av-table .av-c-title > a:not(:only-child){display:inline-block;max-width:calc(100% - 44px);overflow:hidden;text-overflow:ellipsis;vertical-align:bottom}',
      '#av-table .av-c-artist{max-width:260px;overflow:hidden;text-overflow:ellipsis}',
      // Fixed width: which albums the filters leave shown must not resize the column.
      '#av-table .av-c-release{width:300px;min-width:300px;max-width:300px;overflow:hidden;text-overflow:ellipsis}',
      '.av-rel-select{width:100%;max-width:300px;height:28px;padding:0 6px;border:1px solid var(--inputBorderColor,#555);border-radius:4px;',
      '  background:var(--inputBackgroundColor,#333);color:var(--textColor,#ccc);font-size:13px;cursor:pointer;text-overflow:ellipsis}',
      '.av-rel-select:disabled{opacity:.5;cursor:progress}',
      '.av-hide-cell{display:none !important}',
      '[data-av-hide]{display:none !important}',
      '.av-hfilters{display:flex;align-items:center;gap:4px;margin-left:12px;color:#fff;white-space:nowrap}',
      '.av-hf-label{font-size:12px;opacity:.75;margin-right:2px}',
      '.av-hf{display:flex;align-items:center;justify-content:center;width:30px;height:30px;padding:0;border:0;border-radius:4px;',
      '  background:transparent;color:inherit;opacity:.5;cursor:pointer}',
      '.av-hf svg{width:16px;height:16px}',
      '.av-hf:hover{opacity:.85;background:rgba(0,0,0,.12)}',
      '.av-hf.av-hf-on{opacity:1;background:rgba(0,0,0,.28);box-shadow:inset 0 0 0 1px rgba(255,255,255,.55)}',
      '.av-hf-count{font-size:12px;margin-left:4px}',
      'td.av-artist-rel{max-width:360px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}',
      'td.av-artist-rel .av-rel-select{width:auto;max-width:280px}',
      'th.av-artist-relh{white-space:nowrap}',
      '.av-rel-select.av-rel-bad,td.av-rel-bad{color:var(--dangerColor,#f05050)}',
      '.av-rel-select option{color:var(--textColor,#ccc);background:var(--inputBackgroundColor,#333)}',
      '.av-rel-select option.av-opt-bad,.av-rel-select optgroup.av-opt-bad{color:var(--dangerColor,#f05050)}',
      '.av-rel-select option.av-opt-pick,.av-rel-select optgroup.av-opt-pick{color:var(--successColor,#27c24c);font-weight:600}',
      '.av-rel-select option.av-opt-fallback,.av-rel-select optgroup.av-opt-fallback{color:#e6c200;font-weight:600}',
      '.av-rel-select.av-rel-fallback,td.av-rel-fallback{color:#e6c200}',
      '.av-rel-select optgroup{color:var(--helpTextColor,#909293);font-style:normal}',
      '.av-rel-select.av-edit-proxy{display:block;width:100%;max-width:none;height:35px}',
      'select.av-edit-proxy.av-rel-bad{color:var(--dangerColor,#f05050)}',
      'select.av-edit-proxy.av-rel-warn{color:var(--warningColor,#ffa500)}',
      'select.av-edit-proxy.av-rel-pick{color:var(--successColor,#27c24c)}',
      'select.av-edit-proxy.av-rel-fallback{color:#e6c200}',
      '.av-relnote{margin-top:6px;font-size:13px;line-height:1.45;white-space:pre-line}',
      '.av-relnote.av-rel-bad{color:var(--dangerColor,#f05050)}',
      '.av-relnote.av-rel-warn{color:var(--warningColor,#ffa500)}',
      '.av-relnote.av-rel-pick{color:var(--successColor,#27c24c)}',
      '.av-relnote.av-rel-fallback{color:#e6c200}',
      '.av-relnote button{margin-left:8px;padding:1px 8px;border:1px solid currentColor;border-radius:3px;background:transparent;color:inherit;font-size:12px;cursor:pointer}',
      '#av-table .av-rel-title{font-size:12px;color:var(--helpTextColor,#909293);overflow:hidden;text-overflow:ellipsis}',
      '#av-table a{color:inherit;text-decoration:none}',
      '#av-table a:hover{color:var(--linkHoverColor,#5d9cec);text-decoration:underline}',
      '#av-table .av-c-num{text-align:right}',
      '.av-mon{display:inline-flex;cursor:pointer;color:var(--textColor,#ccc);opacity:.9}',
      '.av-mon:hover{opacity:1;color:var(--linkHoverColor,#5d9cec)}',
      '.av-mon.av-busy{opacity:.4;pointer-events:none}',
      // Like Lidarr's ProgressBar: the text in the back colour, and again in the front colour
      // inside the fill (clipped to it), so it reads on light and dark themes.
      '.av-tpb{position:relative;width:150px;height:18px;border-radius:4px;overflow:hidden;background:var(--progressBarBackgroundColor,#5b5b5b);',
      '  box-shadow:inset 0 1px 2px rgba(0,0,0,.1)}',
      '.av-tpb > div{position:absolute;top:0;bottom:0;left:0;overflow:hidden}',
      '.av-tpb span{position:absolute;top:0;bottom:0;left:0;width:150px;display:flex;align-items:center;justify-content:center;font-size:12px;font-weight:bold;',
      '  color:var(--progressBarBackTextColor,#fff)}',
      '.av-tpb > div > span{color:var(--progressBarFrontTextColor,#fff)}',
      '#av-grid{display:grid;gap:20px;justify-content:start}',
      // As Lidarr's artist posters: flat footer in its poster colour, a shadow only on hover.
      '.av-card{position:relative;background:var(--artistBackgroundColor,var(--cardBackgroundColor,#333));overflow:hidden;',
      '  font-size:12px;color:var(--textColor,#ccc);transition:box-shadow 200ms ease-in}',
      '.av-card:hover{z-index:2;box-shadow:0 0 12px var(--black,#000)}',
      '.av-cover{position:relative;display:block;aspect-ratio:1/1;background:var(--cardAlternateBackgroundColor,#2a2a2a);overflow:hidden}',
      '.av-cover img{width:100%;height:100%;object-fit:cover;display:block}',
      '.av-cover .av-ph{position:absolute;inset:0;display:none;align-items:center;justify-content:center;padding:10px;text-align:center;',
      '  font-size:16px;color:var(--textColor,#eee)}',
      '.av-cover.av-noimg img{display:none}.av-cover.av-noimg .av-ph{display:flex}',
      '.av-cover .av-unmon{position:absolute;top:6px;left:6px;padding:1px 6px;border-radius:3px;font-size:11px;',
      '  background:rgba(0,0,0,.65);color:#fff}',
      '.av-cover .av-wrongrel{position:absolute;top:6px;right:6px;padding:1px 6px;border-radius:3px;font-size:11px;',
      '  background:var(--warningColor,#ffa500);color:#000;font-weight:600}',
      '.av-relwarn{display:inline-block;margin-right:6px;color:var(--warningColor,#ffa500);cursor:help;font-size:14px}',
      '.av-c-release .av-relwarn + .av-rel-select{width:calc(100% - 22px)}',
      '.av-rel-wrap{display:flex;align-items:center;gap:6px}',
      '.av-rel-wrap .av-relwarn{margin-right:0}',
      '.av-rel-wrap .av-rel-select{flex:1 1 auto;min-width:0;width:auto}',
      // Two-column grid: every group spans both columns except a paired setting (left) and its
      // Score (right, same row). The score's own label/help text are replaced by a "Score" caption.
      '[data-av-rr-form]{display:grid !important;grid-template-columns:minmax(0,1fr) auto;column-gap:16px}',
      '[data-av-rr-form] > *{grid-column:1 / -1;min-width:0}',
      '[data-av-rr-form] > [data-av-rr="main"]{grid-column:1}',
      '[data-av-rr-form] > [data-av-rr="score"]{grid-column:2;display:flex !important;align-items:center;align-self:start;gap:8px;margin-bottom:20px}',
      '[data-av-rr="score"]::before{content:"Score";font-weight:bold;white-space:nowrap}',
      '[data-av-rr="score"] > label,[data-av-rr="score"] [class*="FormInputHelpText"]{display:none !important}',
      '[data-av-rr="score"] > *{flex:0 0 auto !important;width:auto !important;margin:0 !important}',
      '[data-av-rr="score"] input{width:80px !important;min-width:0 !important}',
      '@media (max-width:550px){[data-av-rr-form] > [data-av-rr="main"],[data-av-rr-form] > [data-av-rr="score"]{grid-column:1 / -1}}',
      '.av-rr-info{margin:0 0 20px;padding:10px 14px;border-left:3px solid var(--primaryColor,#5d9cec);border-radius:3px;',
      '  background:rgba(127,127,127,.08);font-size:13px;line-height:1.5;color:var(--textColor,#ccc)}',
      '.av-rr-info ol{margin:6px 0 0;padding-left:20px}',
      '.av-rel-select.av-rel-pending{outline:1px dashed var(--themeBlue,#5d9cec);outline-offset:1px}',
      '.av-rel-confirm{flex:0 0 auto;width:26px;height:26px;padding:0;border:1px solid var(--inputBorderColor,#555);border-radius:4px;',
      '  background:var(--successColor,#27c24c);color:#fff;font-size:14px;line-height:24px;cursor:pointer}',
      // Only there while a release change waits to be confirmed; its place stays, so rows don't shift.
      '.av-rel-confirm:disabled{visibility:hidden}',
      '#av-table tr.av-wrong-row td.av-c-release{color:var(--warningColor,#ffa500)}',
      // notifications, release-rule markers in Lidarr's own pages, wrong-release dialog
      '#av-toasts{position:fixed;right:20px;bottom:20px;z-index:10002;display:flex;flex-direction:column;gap:8px;max-width:440px}',
      '.av-toast{padding:10px 14px;border-left:4px solid var(--primaryColor,#5d9cec);border-radius:4px;background:var(--modalBackgroundColor,#2a2a2a);',
      '  color:var(--textColor,#ccc);box-shadow:0 2px 10px rgba(0,0,0,.5);font-size:14px;white-space:pre-line;cursor:pointer}',
      '.av-toast-error{border-left-color:var(--dangerColor,#f05050)}',
      '.av-toast-ok{border-left-color:var(--successColor,#27c24c)}',
      '.av-toast-warn{border-left-color:var(--warningColor,#ffa500)}',
      '.av-rel-confirm.av-rel-confirm-warn:not(:disabled){background:var(--warningColor,#ffa500);color:#000;font-weight:bold}',
      // Same text size/weight as the labels Lidarr puts next to it (their text sits in inner spans).
      '.av-hdr{display:inline-flex !important;align-items:center;gap:8px;font-size:17px;font-weight:300;cursor:help}',
      '.av-hdr button{padding:0 8px;border:1px solid currentColor;border-radius:3px;background:transparent;color:inherit;font-size:12px;line-height:18px;cursor:pointer}',
      '.av-ibadge{display:inline-block;margin-right:6px;padding:0 5px;border-radius:3px;background:var(--warningColor,#ffa500);color:#000;',
      '  font-size:11px;font-weight:600;line-height:16px;cursor:help;vertical-align:middle}',
      '.av-ibadge-over{position:absolute;left:4px;bottom:4px;z-index:3;margin:0}',
      '.av-wmark{margin-right:6px;color:var(--warningColor,#ffa500);cursor:pointer}',
      // Playlist songs on Lidarr's pages (decorateAlbumPlaylist …)
      '.av-plm{display:inline-flex;align-items:center;gap:4px;margin-left:8px;font-size:12px;font-weight:normal;line-height:16px;vertical-align:middle;',
      '  white-space:nowrap;color:var(--helpTextColor,#909293);cursor:pointer}',
      '.av-plm > svg{flex:0 0 auto;width:12px;height:12px}',
      '.av-plm-missing{color:var(--warningColor,#ffa500)}',
      '.av-plm-active{color:var(--primaryColor,#5d9cec)}',
      '.av-plm-failed{color:var(--dangerColor,#f05050)}',
      '.av-plm a{color:var(--linkColor,#5d9cec);cursor:pointer;text-decoration:none}',
      '.av-plm a:hover{text-decoration:underline}',
      '.av-plm a::before{content:"·";margin-right:4px;color:var(--helpTextColor,#909293)}',
      '.av-hdr.av-hdr-pl{cursor:pointer}',
      '.av-hdr.av-hdr-pl svg{width:15px;height:15px;vertical-align:-2px}',
      '.av-hdr button:disabled{opacity:.5;cursor:default}',
      '.av-pl-del svg{vertical-align:-2px}',
      '.av-info .av-plm{margin-left:6px}',
      // Activity → History by album (decorateHistory)
      '.av-lidarr-hidden{display:none !important}',
      '.av-hist-sep{width:1px;height:40px;margin:0 10px;background:currentColor;opacity:.25}',
      '#av-hist-btn .av-hist-icon{display:flex;justify-content:center;align-items:center;height:21px}',
      '#av-hist-btn .av-hist-icon svg{height:21px;width:auto}',
      '#av-hist .av-h-table{width:100%}',
      '#av-hist .av-h-group[data-h-key]{cursor:pointer}',
      '#av-hist .av-h-group[data-h-key]:hover{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.06))}',
      '#av-hist .av-h-ic{width:35px;text-align:center}',
      '#av-hist .av-h-icon{display:inline-flex;vertical-align:middle}',
      '#av-hist .av-h-icon svg{width:14px;height:14px}',
      '#av-hist .av-h-count{opacity:.75}',
      '#av-hist .av-h-date{white-space:nowrap}',
      '#av-hist .av-h-tog{width:30px;text-align:center;opacity:.7}',
      '#av-hist .av-h-item td{padding-top:4px;padding-bottom:4px;font-size:13px;border-top:0}',
      '#av-hist .av-h-item td:first-child{opacity:.7}',
      '#av-hist .av-h-open td{border-bottom:0}',
      // Phones: the table scrolls sideways, like Lidarr's.
      '#av-hist .av-h-scroll{overflow-x:auto}',
      '#av-hist .av-h-table td{white-space:nowrap}',
      '#av-hist .av-h-src{color:var(--helpTextColor,#909293)}',
      '#av-hist .av-h-pager .av-arc{width:20px;height:20px}',
      '#av-hist .av-h-pgtxt{font-size:16px}',
      '#av-hist .av-h-recs{align-items:center;flex-wrap:wrap;row-gap:4px}',
      '#av-hist .av-h-total{white-space:nowrap}',
      '#av-hist .av-h-size{width:auto;margin:0 12px 0 0}',
      // download indicators (see dlChip)
      '.av-dl{display:inline-flex;align-items:center;gap:4px;padding:0 6px;border-radius:3px;font-size:11px;font-weight:600;line-height:18px;',
      '  white-space:nowrap;cursor:pointer;vertical-align:middle;color:#fff;background:var(--primaryColor,#5d9cec)}',
      '.av-dl-i{display:inline-flex}',
      '.av-dl-queued{background:#7a7a7a}',
      '.av-dl-importing{background:var(--purple,#7a43b6)}',
      '.av-dl-importFailed{background:var(--warningColor,#ffa500);color:#000}',
      '.av-dl-failed{background:var(--dangerColor,#f05050)}',
      '@keyframes av-spin{to{transform:rotate(360deg)}}',
      '.av-arc{display:inline-block;flex:0 0 auto;animation:av-spin 1.1s linear infinite}',
      '@media (prefers-reduced-motion:reduce){.av-arc{animation:none !important}}',
      // in Lidarr's search buttons while the album downloads (see dlButton)
      '[data-av-dlbtn] > svg:not(.av-arc){display:none !important}',
      '[data-av-dlbtn] > .av-arc{width:1em;height:1em}',
      '.av-arc-downloading{color:var(--primaryColor,#5d9cec) !important}',
      '.av-arc-importing{color:var(--purple,#7a43b6) !important}',
      '.av-dlbtn-label + *{display:none !important}',
      // Interactive Search while the album is in the download queue (see queueLock)
      '[data-av-isearch]{opacity:.4}',
      '.av-dl-mini{padding:0 3px;line-height:15px}',
      '.av-dlslot:empty{display:none}',
      '.av-cover .av-dlslot{position:absolute;left:6px;bottom:6px;z-index:1}',
      '.av-c-tracks{white-space:nowrap}.av-c-tracks .av-tpb{display:inline-block;vertical-align:middle}.av-c-tracks .av-dlslot{margin-left:8px}',
      '.av-dl-ext{display:inline-block;margin-left:8px;vertical-align:middle}',
      '.av-dl-ext.av-dl-ext-mini{margin-left:0}.av-dl-ext-mini + span{display:none !important}',
      '.av-hdr.av-hdr-dl{cursor:pointer}',
      '.av-hdr.av-hdr-dl[data-av-kind="info"]{background-color:var(--primaryColor,#5d9cec) !important;border-color:var(--primaryColor,#5d9cec) !important;color:#fff !important}',
      '.av-ibadge.av-ibadge-dl{background:var(--primaryColor,#5d9cec);color:#fff;cursor:pointer}',
      '.av-ibadge-over.av-ibadge-dl{left:auto;right:4px}',
      '.av-ibadge.av-ibadge-dl.av-ibadge-dlbad{background:var(--warningColor,#ffa500);color:#000}',
      '.av-dlg-pick{color:var(--successColor,#27c24c)}',
      // Auto Release checkboxes (see autoToggle)
      'input.av-auto{margin:0;cursor:pointer;vertical-align:middle}input.av-auto:disabled{cursor:wait;opacity:.5}',
      '#av-table .av-c-auto{width:44px;text-align:center}',
      '.av-auto-lbl{display:inline-flex;align-items:center;gap:5px;margin-top:3px;font-size:12px;color:var(--helpTextColor,#909293);cursor:pointer}',
      'td.av-artist-auto,th.av-artist-autoh,td.av-wanted-auto,th.av-wanted-autoh{width:50px;text-align:center !important}',
      '.av-auto-note{margin-top:6px;font-size:12px;line-height:1.5;color:var(--helpTextColor,#909293)}',
      // artist Interactive Search: album picker
      '.av-pick-list{list-style:none;margin:8px 0 0;padding:0;max-height:55vh;overflow:auto}',
      '.av-pick-row{display:flex;align-items:center;gap:12px;padding:6px 2px;border-bottom:1px solid var(--borderColor,rgba(127,127,127,.2))}',
      '.av-pick-main{flex:1 1 auto;min-width:0}.av-pick-main .av-dl{margin-left:6px}',
      // Manual Import summary (left of the file filter) and the Unmapped Files rescan button
      '.av-mi{flex:1 1 auto;min-width:0;margin-right:20px;font-size:13px;line-height:1.6}',
      '.av-mi-row{padding-left:8px;border-left:3px solid var(--borderColor,#555)}',
      '.av-mi-row.av-mi-ok{border-left-color:var(--successColor,#27c24c)}',
      '.av-mi-row.av-mi-warn{border-left-color:var(--warningColor,#ffa500)}',
      '.av-mi-row.av-mi-bad{border-left-color:var(--dangerColor,#f05050)}',
      '.av-mi-count{margin-left:10px;font-weight:bold}',
      '.av-mi-ok .av-mi-count{color:var(--successColor,#27c24c)}',
      '.av-mi-warn .av-mi-count{color:var(--warningColor,#ffa500)}',
      '.av-mi-bad .av-mi-count{color:var(--dangerColor,#f05050)}',
      '.av-mi-pick{color:var(--successColor,#27c24c)}.av-mi-notpick{color:var(--warningColor,#ffa500);cursor:help}',
      '.av-mi-fit{margin-left:6px;color:var(--warningColor,#ffa500);cursor:help}',
      '.av-mi button{margin-left:8px;padding:0 8px;border:1px solid var(--warningColor,#ffa500);border-radius:3px;background:transparent;color:var(--warningColor,#ffa500);font-size:12px;line-height:1.5;cursor:pointer}',
      // Interactive Search: the selected release (left of the filter) and each result's files
      '.av-is{flex:1 1 auto;min-width:0;margin-right:20px;font-size:13px;line-height:1.6;align-self:center}',
      '.av-is-rel{padding-left:8px;border-left:3px solid var(--borderColor,#555)}',
      '.av-is-pick{color:var(--successColor,#27c24c)}.av-is-notpick{color:var(--warningColor,#ffa500)}',
      '.av-is-note{color:var(--helpTextColor,#909293);font-size:12px}',
      '.av-is-term{display:flex;flex-wrap:wrap;align-items:center;gap:6px;margin-bottom:6px}',
      '.av-is-term input{width:14em;min-width:8em;flex:0 1 auto;padding:2px 6px;border:1px solid var(--inputBorderColor,#555);border-radius:3px;background:var(--inputBackgroundColor,transparent);color:inherit;font-size:13px;line-height:1.6}',
      '.av-is-term button{padding:0 10px;border:1px solid var(--borderColor,#555);border-radius:3px;background:transparent;color:inherit;font-size:12px;line-height:1.9;cursor:pointer}',
      '.av-is-term button:disabled{opacity:.5;cursor:default}',
      '.av-is-term input:disabled{opacity:.5}',
      '.av-is-only{display:inline-flex;align-items:center;gap:4px;font-size:13px;cursor:pointer;white-space:nowrap}',
      '.av-is-term .av-is-only input{width:auto;min-width:0;margin:0}',
      '.av-is-term .av-is-used{color:var(--warningColor,#ffa500);font-size:12px}',
      '.av-is-files{display:inline-block;margin-right:6px;padding:0 5px;border-radius:3px;font-size:11px;font-weight:bold;line-height:16px;color:#fff;white-space:nowrap;cursor:help;vertical-align:1px}',
      '.av-is-files.av-is-ok{background:var(--successColor,#27c24c)}',
      '.av-is-files.av-is-warn{background:var(--warningColor,#ffa500)}',
      '.av-is-files.av-is-bad{background:var(--dangerColor,#f05050)}',
      '.av-is-folder{display:block;max-width:70ch;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;font-size:11px;color:var(--helpTextColor,#909293)}',
      '.av-restart{margin-left:10px}' +
      '.av-rescan.av-busy-btn svg{animation:av-spin 1s linear infinite}.av-rescan.av-busy-btn{pointer-events:none;opacity:.7}',
      // Library entry while our Albums view is shown (see ensureSidebarItem)
      '[data-av-inactive]{border-left-color:transparent !important}',
      '[data-av-inactive] > a{background-color:transparent !important;color:var(--sidebarColor) !important}',
      '[data-av-inactive] > a:hover{color:var(--themeBlue) !important}',
      '[data-av-inactive] > :not(a){display:none !important}',
      '.av-ms-head{padding:8px;font-weight:bold}.av-ms-note{padding:8px}',
      '.av-modal-body li a{color:inherit;text-decoration:none}.av-modal-body li a:hover{color:var(--linkHoverColor,#5d9cec);text-decoration:underline}',
      '.av-dlg-note{white-space:pre-line;color:var(--helpTextColor,#909293)}',
      '.av-dlg-status{color:var(--helpTextColor,#909293)}.av-dlg-status.av-err{color:var(--dangerColor,#f05050)}',
      '.av-pb{height:5px;background:var(--progressBarBackgroundColor,#444)}',
      '.av-pb > div{height:100%}',
      '.av-k-complete{background:var(--successColor,#27c24c)}',
      '.av-k-missing{background:var(--dangerColor,#f05050)}',
      '.av-k-unmonitored{background:var(--warningColor,#ffa500)}',
      '.av-info{padding:5px 8px 8px;text-align:center}',
      '.av-title{font-size:13px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}',
      '.av-artist{display:block;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:var(--linkColor,#5d9cec);text-decoration:none}',
      '.av-artist:hover{text-decoration:underline}',
      '.av-meta{color:var(--helpTextColor,#909293);white-space:nowrap;overflow:hidden;text-overflow:ellipsis}',
      '.av-message{padding:40px;text-align:center;color:var(--helpTextColor,#909293);font-size:16px}',
      '.av-footer{display:flex;flex-wrap:wrap;gap:8px 40px;margin-top:30px;font-size:13px;color:var(--textColor,#ccc)}',
      '.av-legend > div{display:flex;align-items:center;margin-bottom:4px}',
      '.av-legend span{display:inline-block;width:30px;height:16px;margin-right:8px;border-radius:4px}',
      '.av-stats{display:grid;grid-template-columns:auto auto;gap:2px 12px;align-content:start}',
      '.av-stats span{text-align:right;font-weight:bold}',
      '.av-menu{position:fixed;z-index:10000;min-width:180px;max-height:70vh;overflow-y:auto}',
      // Lidarr's menu items stop at 250px; our labels can be longer.
      '.av-menu .av-mitem{display:flex;justify-content:space-between;align-items:center;gap:16px;max-width:none;cursor:pointer}',
      '.av-menu .av-check{width:14px;text-align:right}',
      '.av-menu .av-msep{height:1px;margin:4px 0;background:var(--borderColor,#555)}',
      '.av-menu .av-mhead{padding:6px 15px 2px;font-size:11px;text-transform:uppercase;color:var(--helpTextColor,#909293)}',
      '@media (max-width:768px){#av-body{padding:10px}#av-grid{gap:10px}#av-root .av-label{display:none}}'
    ].join('\n');
    var el = document.createElement('style');
    el.id = 'av-style';
    el.textContent = css;
    document.head.appendChild(el);
  }

  // ---------------------------------------------------------------- icons

  // Our toolbar borrows its SVG icons from Lidarr's own (hidden) Library toolbar, so they match
  // exactly. Found by icon name; by position as a fallback ([Update All, RSS Sync, Select Artists,
  // Options] buttons, then [View, Sort, Filter] menu buttons). The search icon is our own.
  var BORROW = { refresh: 'arrows-rotate', select: 'check', view: 'eye', sort: 'sort', filter: 'filter' };

  function borrowIcon(kind) {
    var toolbar = q('PageToolbar-toolbar');
    if (!toolbar) return '';
    var buttons = qa('PageToolbarButton-toolbarButton', toolbar);
    var menus = qa('ToolbarMenuButton-menuButton', toolbar);
    var src = buttons.concat(menus).filter(function (b) { return iconOf(b) === BORROW[kind]; })[0] ||
      { refresh: buttons[0], select: buttons[2], view: menus[0], sort: menus[1], filter: menus[2] }[kind];
    var svg = src && src.querySelector('svg');
    return svg ? svg.outerHTML : '';
  }

  var CHECK = '<svg viewBox="0 0 16 16" width="12" height="12"><path d="M2 8.5l4 4 8-9" fill="none" stroke="currentColor" stroke-width="2.2"/></svg>';

  // ---------------------------------------------------------------- page structure

  function button(id, kind, label) {
    return '<a id="' + id + '" class="av-btn ' + cls('PageToolbarButton-toolbarButton') + '" data-icon="' + kind + '" title="' + esc(label) + '">' +
      '<span class="av-icon">' + (kind === 'search' ? actionIcon(kind) : borrowIcon(kind)) + '</span>' +
      '<div class="' + cls('PageToolbarButton-labelContainer') + '"><div class="av-label ' + cls('PageToolbarButton-label') + '">' + esc(label) + '</div></div></a>';
  }

  function buildRoot() {
    var root = document.createElement('div');
    root.id = 'av-root';
    root.className = cls('PageContent-content');
    root.innerHTML =
      '<div class="av-toolbar ' + cls('PageToolbar-toolbar') + '">' +
        '<div class="av-tb-section">' +
          button('av-refresh', 'refresh', 'Refresh') +
          '<div class="av-sep"></div>' +
          button('av-select', 'select', 'Select Albums') +
          '<a id="av-selall" class="av-btn ' + cls('PageToolbarButton-toolbarButton') + '" title="Select all shown albums" hidden>' +
            '<span class="av-icon"><span class="av-sel av-sel-tb"></span></span>' +
            '<div class="' + cls('PageToolbarButton-labelContainer') + '"><div class="av-label ' + cls('PageToolbarButton-label') + '">Select All</div></div></a>' +
          '<div id="av-actions" hidden></div>' +
        '</div>' +
        '<div class="av-tb-section">' +
          button('av-search', 'search', 'Search Missing') +
          '<div class="av-sep"></div>' +
          button('av-view', 'view', 'View') +
          button('av-sort', 'sort', 'Sort') +
          button('av-filter', 'filter', 'Filter') +
        '</div>' +
      '</div>' +
      '<div id="av-body"><div id="av-content"></div></div>';

    root.querySelector('#av-refresh').addEventListener('click', function () { loadAlbums(true); });
    root.querySelector('#av-select').addEventListener('click', function () { setSelectMode(!select.on); });
    root.querySelector('#av-selall').addEventListener('click', function () { if (!select.busy) toggleSelectAllVisible(); });
    root.querySelector('#av-actions').addEventListener('click', onActionClick);
    root.querySelector('#av-view').addEventListener('click', function (e) { toggleMenu(e.currentTarget, viewMenu); });
    root.querySelector('#av-sort').addEventListener('click', function (e) { toggleMenu(e.currentTarget, sortMenu); });
    root.querySelector('#av-filter').addEventListener('click', function (e) { toggleMenu(e.currentTarget, filterMenu); });
    root.querySelector('#av-search').addEventListener('click', confirmSearchMissing);

    // In-app navigation for album/artist links; let modified clicks open new tabs normally.
    root.addEventListener('click', function (e) {
      if (!e.target.closest) return;
      if (e.target.closest('[data-select-all]')) { e.preventDefault(); toggleSelectAllVisible(); return; }
      var th = e.target.closest('th[data-sort]');
      if (th) { pickSort(th.getAttribute('data-sort')); return; }
      if (select.on) {
        // In select mode a click on a card/row selects it instead of navigating.
        var target = e.target.closest('[data-id]');
        if (target && !e.target.closest('[data-monitor]') && !e.target.closest('.av-rel-select') && !e.target.closest('.av-rel-confirm') &&
            !e.target.closest('.av-auto-lbl, [data-av-auto]')) {
          e.preventDefault();
          toggleSelected(Number(target.getAttribute('data-id')), e.shiftKey);
          return;
        }
      }
      var ok = e.target.closest('[data-release-confirm]');
      if (ok) {
        e.preventDefault();
        var albumId = Number(ok.getAttribute('data-release-confirm'));
        if (releasePending[albumId] !== undefined && !releaseBusy[albumId]) {
          setRelease(albumId, releasePending[albumId], ok.parentNode.querySelector('.av-rel-select'));
        }
        return;
      }
      var mon = e.target.closest('[data-monitor]');
      if (mon) { e.preventDefault(); toggleMonitored(Number(mon.getAttribute('data-monitor')), mon); return; }
      var a = e.target.closest('[data-nav]');
      if (!a || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      e.preventDefault();
      navigate(a.getAttribute('data-nav'));
    });

    root.addEventListener('change', function (e) {
      var sel = e.target;
      if (!sel || !sel.matches || !sel.matches('.av-rel-select')) return;
      stageRelease(sel);
    });

    // Cover fallback: local resized cover -> remote cover -> title placeholder.
    root.addEventListener('error', function (e) {
      var img = e.target;
      if (!img || img.tagName !== 'IMG') return;
      var remote = img.getAttribute('data-remote');
      if (remote) {
        img.removeAttribute('data-remote');
        img.src = remote;
      } else {
        img.parentNode.classList.add('av-noimg');
      }
    }, true);

    return root;
  }

  function refreshIcons(root) {
    root.querySelectorAll('[data-icon]').forEach(function (b) {
      var holder = b.querySelector('.av-icon');
      if (holder && !holder.firstChild) holder.innerHTML = borrowIcon(b.getAttribute('data-icon'));
    });
  }

  // ---------------------------------------------------------------- rendering

  // Rebuilding the list while a release picker is open (or one of our dialogs is up) would close it:
  // wait until it loses focus (see the focusout listener and sync).
  var renderDeferred = false;

  function render() {
    var root = document.getElementById('av-root');
    if (!root) return;
    root.classList.toggle('av-selmode', select.on);
    root.querySelector('#av-refresh').classList.toggle('av-disabled', data.loading);
    if (uiBusy()) { renderDeferred = true; return; }
    renderDeferred = false;
    renderContent();
  }

  function renderContent() {
    var host = document.getElementById('av-content');
    if (!host) return;

    if (data.error && !data.albums) {
      host.innerHTML = '<div class="av-message">Unable to load albums: ' + esc(data.error) + '</div>';
      return;
    }
    if (!data.albums) {
      host.innerHTML = '<div class="av-message">Loading albums…</div>';
      return;
    }

    plLibNeed();
    var list = visibleAlbums();
    // One page of them; another filter, sort or search starts at the first.
    var key = [prefs.filter, prefs.type, prefs.sortKey, prefs.sortDir, headerSearch.term].join('|');
    if (albumPage.key !== key) { albumPage.key = key; albumPage.page = 1; }
    var pages = Math.max(1, Math.ceil(list.length / PAGE_SIZE));
    albumPage.page = Math.min(albumPage.page, pages);
    var shown = list.slice((albumPage.page - 1) * PAGE_SIZE, albumPage.page * PAGE_SIZE);
    lastVisible = shown;
    pruneSelection(shown);
    var w = SIZES[prefs.size];
    var html = [];

    if (!list.length) {
      html.push('<div class="av-message">' + (!data.albums.length ? 'No albums yet.' : headerSearch.term
        ? 'No albums match "' + esc(headerSearch.term) + '". Press Enter in the search box to search for new music.' : hiddenCount.albums
        ? 'No albums to show: ' + plural(hiddenCount.albums, 'album') + ' hidden by the Hide icons at the top.'
        : 'No albums match the current filter.') + '</div>');
    } else if (prefs.layout === 'table') {
      html.push(renderTable(shown));
    } else {
      html.push('<div id="av-grid" style="grid-template-columns:repeat(auto-fill,' + w + 'px)">');
      shown.forEach(function (a) {
        var st = stats(a);
        var kind = statusKind(a, st);
        var cover = coverUrl(a);
        var t = releaseTime(a);
        var meta = [t !== null ? new Date(t).getUTCFullYear() : '', a.albumType].filter(Boolean).join(' · ');
        var artist = a.artist || {};
        var src = cover.local || cover.remote;
        html.push(
          '<div class="av-card' + (select.ids[a.id] ? ' av-selected' : '') + '" data-id="' + a.id + '">' +
            '<span class="av-sel">' + (select.ids[a.id] ? CHECK : '') + '</span>' +
            '<a class="av-cover' + (src ? '' : ' av-noimg') + '" href="' + esc(urlBase + '/album/' + a.foreignAlbumId) + '"' +
              ' data-nav="/album/' + esc(a.foreignAlbumId) + '" title="' + esc(a.title) + '">' +
              (src
                ? '<img loading="lazy" alt="" src="' + esc(src) + '"' +
                  (cover.local && cover.remote ? ' data-remote="' + esc(cover.remote) + '"' : '') + '>'
                : '') +
              '<div class="av-ph">' + esc(a.title) + '</div>' +
              (a.monitored ? '' : '<span class="av-unmon">Unmonitored</span>') +
              (wrongRelease(a) ? '<span class="av-wrongrel" title="' + esc(mismatchText(a)) + '">⚠ Wrong release</span>' : '') +
              dlSlot(a.id) +
            '</a>' +
            '<div class="av-pb" title="' + st.have + ' / ' + st.total + ' tracks"><div class="av-k-' + kind + '" style="width:' +
              (isComplete(st) ? 100 : st.pct) + '%"></div></div>' +
            '<div class="av-info">' +
              '<div class="av-title" title="' + esc(a.title) + '">' + esc(a.title) + '</div>' +
              (artist.foreignArtistId
                ? '<a class="av-artist" href="' + esc(urlBase + '/artist/' + artist.foreignArtistId) + '" data-nav="/artist/' +
                  esc(artist.foreignArtistId) + '" title="' + esc(artistName(a)) + '">' + esc(artistName(a)) + '</a>'
                : '<div class="av-meta">' + esc(artistName(a)) + '</div>') +
              '<div class="av-meta">' + esc(meta) + plmAlbumHtml(a.id) + '</div>' +
              (data.rulesActive ? '<label class="av-auto-lbl" title="' + esc(AUTO_TIP) + '">' + autoToggle(a, true) + ' Auto release</label>' : '') +
            '</div>' +
          '</div>'
        );
      });
      html.push('</div>');
    }

    if (pages > 1) html.push('<div class="av-pager" data-av-pager="albums">' + pagerHtml(albumPage.page, pages) + '</div>');
    html.push(renderFooter(list));
    renderActions();
    host.innerHTML = html.join('');
    restoreTableX();
    decorateHideIcons(); // hidden count
  }

  var BOOKMARK_ON = '<svg viewBox="0 0 384 512" width="12" height="14"><path fill="currentColor" d="M0 48C0 21.5 21.5 0 48 0h288c26.5 0 48 21.5 48 48v464L192 400 0 512z"/></svg>';
  var BOOKMARK_OFF = '<svg viewBox="0 0 384 512" width="12" height="14"><path fill="none" stroke="currentColor" stroke-width="40" d="M40 48c0-4 4-8 8-8h288c4 0 8 4 8 8v392L192 352 40 440z"/></svg>';

  // Auto Release checkbox (Lidarr's Automatically Switch Release; see managed()).
  var autoBusy = {};

  function autoToggle(a, bare) {
    return '<input type="checkbox" class="av-auto" data-av-auto="' + a.id + '"' + (managed(a) ? ' checked' : '') +
      (autoBusy[a.id] ? ' disabled' : '') + (bare ? '' : ' title="' + esc(AUTO_TIP) + '"') + '>';
  }

  // Turns Auto Release on/off for albums (plugin endpoint; turning it on applies the rules right away).
  function setManaged(ids, on) {
    ids.forEach(function (id) { autoBusy[id] = true; });
    paintAutoToggles();
    var albums = ids.map(byId).filter(Boolean);
    var name = albums.length === 1 ? '"' + albums[0].title + '"' : plural(ids.length, 'album');
    return pluginApi('set-managed', { albumIds: ids, managed: on })
      .then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (res) {
        albums.forEach(function (a) { a.anyReleaseOk = on; });
        var text;
        if (!on) {
          text = 'Auto Release off for ' + name + ': ' + (albums.length === 1 ? 'its release stays fixed.' : 'their releases stay fixed.');
        } else {
          text = 'Auto Release on for ' + name + ': the release rules manage ' + (albums.length === 1 ? 'it' : 'them') + '.';
          if (res.switched) text += ' Switched ' + (albums.length === 1 ? 'it' : res.switched) + ' to the rules pick.';
          if (res.keptTitles && res.keptTitles.length) {
            text += ' ' + (albums.length === 1 ? 'It keeps its' : res.keptTitles.length + ' keep their') +
              ' current release: the files can\'t move to the rules pick (other track count or songs).';
          }
        }
        toast(text, res.keptTitles && res.keptTitles.length ? 'warn' : 'ok');
        return res;
      })
      .catch(function (e) {
        toast('Could not change Auto Release for ' + name + ': ' + (e.message || e), 'error');
        throw e;
      })
      .finally(function () {
        ids.forEach(function (id) { delete autoBusy[id]; });
        loadAlbums(true).then(schedule);
      });
  }

  // Checkbox states after a change (our views re-render; Lidarr's pages are redone by the decorators).
  function paintAutoToggles() {
    Array.prototype.forEach.call(document.querySelectorAll('input[data-av-auto]'), function (box) {
      var a = byId(Number(box.getAttribute('data-av-auto')));
      if (!a) return;
      box.checked = managed(a);
      box.disabled = !!autoBusy[a.id];
    });
  }

  document.addEventListener('change', function (e) {
    var box = e.target;
    if (!box || !box.matches || !box.matches('input[data-av-auto]')) return;
    var id = Number(box.getAttribute('data-av-auto'));
    if (!byId(id)) return;
    setManaged([id], box.checked).catch(function () { paintAutoToggles(); });
  });

  // "Let the rules manage it" (album page header of a fixed release).
  document.addEventListener('click', function (e) {
    var t = e.target && e.target.closest && e.target.closest('[data-av-manage]');
    if (!t) return;
    e.preventDefault();
    e.stopPropagation();
    setManaged([Number(t.getAttribute('data-av-manage'))], true).catch(function () {});
  });

  function monitorToggle(a) {
    return '<span class="av-mon" data-monitor="' + a.id + '" title="' + (a.monitored ? 'Monitored — click to unmonitor' : 'Unmonitored — click to monitor') + '">' +
      (a.monitored ? BOOKMARK_ON : BOOKMARK_OFF) + '</span>';
  }

  // Dropdown label for one release: "[title — ]format · tracks · country (disambiguation) — label".
  function releaseOption(a, r) {
    var t = releaseText(r) || r.title || ('Release ' + r.id);
    if (r.title && fold(r.title) !== fold(a.title)) t = r.title + ' — ' + t;
    if (r.disambiguation) t += ' (' + r.disambiguation + ')';
    if (r.label && r.label.length) t += ' — ' + r.label[0];
    return t;
  }

  // The options of every release picker (our lists, the artist page, Edit Album, Manual Import):
  // the rules pick in its own group at the top, then the releases that match the rules, then those
  // that don't; without rules, all releases. selId is the release shown as selected.
  function releaseOptionsHtml(a, selId) {
    var r = selectedRelease(a);
    var rs = a.releases || [];
    var v = data.verdicts[a.id];
    var failing = {};
    if (v) (v.failingReleaseIds || []).forEach(function (id) { failing[id] = true; });
    var option = function (x) {
      var star = v && x.id === v.preferredReleaseId;
      var mine = !managed(a) && x === r && !star;
      var bad = failing[x.id];
      // The pick has its own group at the top, which names it (phones ignore option colours).
      var label = (star ? '★ ' : '') + (mine ? '📌 ' : '') + (bad && !star ? '✗ ' : '') + releaseOption(a, x) +
        (mine ? '  (fixed, Auto Release off)' : '');
      return '<option value="' + x.id + '"' + (x.id === selId ? ' selected' : '') + (star && bad ? ' class="av-opt-fallback"' : star ? ' class="av-opt-pick"' : bad ? ' class="av-opt-bad"' : '') +
        '>' + esc(label) + '</option>';
    };
    var opts = rs.some(function (x) { return x.id === selId; }) ? '' : '<option value="" selected disabled>— choose a release —</option>';
    if (!v) return opts + rs.map(option).join('');
    var pick = relById(a, v.preferredReleaseId);
    var rest = rs.filter(function (x) { return x !== pick; });
    var good = rest.filter(function (x) { return !failing[x.id]; });
    var bad = rest.filter(function (x) { return failing[x.id]; });
    if (pick) {
      opts += failing[pick.id]
        ? '<optgroup label="★ Fallback pick (no release matches the rules)" class="av-opt-fallback">' + option(pick) + '</optgroup>'
        : '<optgroup label="★ Rules pick" class="av-opt-pick">' + option(pick) + '</optgroup>';
    }
    if (good.length) opts += '<optgroup label="' + (pick && !failing[pick.id] ? 'Also matches' : 'Matches') + ' release rules">' + good.map(option).join('') + '</optgroup>';
    if (bad.length) opts += '<optgroup label="Does not match release rules" class="av-opt-bad">' + bad.map(option).join('') + '</optgroup>';
    return opts;
  }

  // confirm: our album list stages the pick (releasePending) until the ✓ button is pressed;
  // the artist page applies it right away.
  function releaseCell(a, confirm) {
    var r = selectedRelease(a);
    var pendingId = confirm ? releasePending[a.id] : undefined;
    var rs = a.releases || [];
    var v = data.verdicts[a.id]; // rule verdicts, when release rules apply to this artist
    var failing = {};
    if (v) (v.failingReleaseIds || []).forEach(function (id) { failing[id] = true; });
    var fallback = !!(v && r && failing[r.id] && r.id === v.preferredReleaseId); // nothing passes the filters; fallback pick
    var curBad = !!wrongRelease(a);

    var warnText = mismatchText(a);
    var fallbackNote = fallback && !warnText ? fallbackWhy(a) + ' This is their pick.\n\n' : '';
    var warn = warnText ? '<span class="av-relwarn" title="' + esc(warnText) + '">⚠</span>' : '';
    var tip = esc(warnText || fallbackNote + releaseTooltip(a, r));

    if (rs.length > 1) {
      var busy = releaseBusy[a.id];
      var opts = releaseOptionsHtml(a, pendingId !== undefined ? pendingId : r && r.id);
      var selectHtml = '<select class="av-rel-select' + (curBad ? ' av-rel-bad' : fallback ? ' av-rel-fallback' : '') +
        (pendingId !== undefined ? ' av-rel-pending' : '') +
        '" data-release-album="' + a.id + '"' + (busy ? ' disabled' : '') + '>' + opts + '</select>';
      if (!confirm) return '<td class="av-c-release" title="' + tip + '">' + warn + selectHtml + '</td>';
      return '<td class="av-c-release" title="' + tip + '"><span class="av-rel-wrap">' + warn + selectHtml +
        confirmButton(a.id) + '</span></td>';
    }
    var dis = r && r.disambiguation ? ' <span class="av-meta">(' + esc(r.disambiguation) + ')</span>' : '';
    var title = r && r.title && fold(r.title) !== fold(a.title) ? '<div class="av-rel-title">' + esc(r.title) + '</div>' : '';
    return '<td class="av-c-release' + (curBad ? ' av-rel-bad' : fallback ? ' av-rel-fallback' : '') + '" title="' + tip + '">' + warn +
      (r ? title + esc(releaseText(r)) + dis : '<span class="av-meta">—</span>') + '</td>';
  }

  var releasePending = {}; // albumId -> releaseId picked in our album list, not yet confirmed

  function confirmButton(albumId) {
    var on = releasePending[albumId] !== undefined && !releaseBusy[albumId];
    var a = byId(albumId);
    var cur = a && selectedRelease(a);
    var next = on && a && relById(a, releasePending[albumId]);
    var undone = !!(next && cur && !filesFit(a, cur, next));
    var title = !on ? 'Choose a release, then click to apply it'
      : undone ? 'This release ' + misfitText(cur, next) + ', so the files can\'t move to it. Click to remove them and switch.'
        : 'Apply the selected release';
    return '<button type="button" class="av-rel-confirm' + (undone ? ' av-rel-confirm-warn' : '') + '" data-release-confirm="' + albumId + '"' +
      (on ? '' : ' disabled') + ' title="' + esc(title) + '">' + (undone ? '!' : '✓') + '</button>';
  }

  // The album is in the download queue: that download was grabbed for the current release. done(ok).
  // Not asked for downloads that failed (setRelease): switching doesn't affect them.
  function confirmQueued(album, st, cur, next, done) {
    var d = st.main;
    var fixes = next && !(data.verdicts[album.id] && data.verdicts[album.id].preferredReleaseId === next.id);
    var nextName = esc(next ? releaseOption(album, next) : 'the new release');
    var grabbed = 'The download was grabbed for the current release' + (cur ? ' (' + esc(releaseOption(album, cur)) + ')' : '') + '. ';
    var head, body;
    if (d.kind === 'importFailed') {
      head = 'has a download that failed to import';
      body = '<p>' + grabbed + 'Lidarr couldn\'t import it; it waits in Activity → Queue.</p><p>' +
        (fixes
          ? 'After switching to ' + nextName + ', the release is fixed (Auto Release off). Import the download by hand (Manual Import) if it fits, or remove it.'
          : 'After switching, you can still import it by hand (Manual Import) or remove it.') + '</p>';
    } else {
      head = d.kind === 'importing' ? 'is being imported' : d.kind === 'queued' ? 'is waiting in the download queue' : 'is being downloaded';
      body = '<p>' + grabbed +
        (fixes
          ? 'After switching to ' + nextName + ', the release is fixed (Auto Release off), ' +
            'so Lidarr won\'t import a download of another release: it stays in the queue as "Import failed".'
          : 'After switching, Lidarr may import it as the release it really is and switch the album back.') +
        '</p><p>Or wait for the download to finish, or remove it in Activity → Queue first.</p>';
    }
    openDialog({
      title: '"' + album.title + '" ' + head,
      body: '<p>' + esc(dlText(d)) + ': ' + esc(d.item.title || '') + '</p>' + body,
      foot: actionButton('cancel', 'Cancel', 'default') +
        actionButton('ok', d.kind === 'importFailed' ? 'Switch' : 'Switch Anyway', 'primary'),
      onCancel: function () { done(false); },
      onAction: function (act, dlg) { dlg.close(); done(true); }
    });
  }

  // Switching to a release the downloaded files don't fit: the files have to go first. done(choice):
  // null (cancel), 'confirm' or 'search'.
  function confirmRemoveFiles(album, cur, next, done) {
    var n = stats(album).have;
    var where = data.recycleBin
      ? 'They go to Lidarr\'s recycle bin (' + data.recycleBin + ').'
      : 'Lidarr has no recycle bin, so they are deleted permanently.';
    openDialog({
      title: 'Switch release of "' + album.title + '"?',
      body: '<p>The ' + esc(plural(n, 'downloaded file')) + ' belong to <b>' + esc(releaseOption(album, cur)) + '</b> (' + cur.trackCount + ' tracks). ' +
          '<span class="av-dlg-pick">' + esc(releaseOption(album, next)) + '</span> has ' + next.trackCount + ' tracks, ' +
          'so the files can\'t move to it.</p>' +
        '<p>Switching removes the files; the album then waits for a download of the new release. ' +
          '<span class="' + (data.recycleBin ? '' : 'av-del-warn') + '">' + esc(where) + '</span></p>',
      foot: actionButton('cancel', 'Cancel', 'default') +
        actionButton('confirm', 'Confirm', data.recycleBin ? 'default' : 'danger') +
        actionButton('search', 'Confirm & Search', data.recycleBin ? 'primary' : 'danger'),
      onCancel: function () { done(null); },
      onAction: function (act, dlg) { dlg.close(); done(act); }
    });
  }

  // "Lidarr switched X back": the text for a release change Lidarr undid.
  function revertText(album, want, cur) {
    return 'Lidarr switched "' + album.title + '" back to ' + (cur ? releaseOption(album, cur) : 'another release') + '. ' +
      'Its files match that release' + (cur && want ? ' (' + cur.trackCount + ' tracks, not ' + want.trackCount + ')' : '') +
      ', and Lidarr keeps an album on the release its files match.';
  }

  // What a release change actually did, as { kind, text, fresh }. res: the set-release response.
  // When Lidarr had to rescan the files ("rescan"), it may switch back to the release they match,
  // so that case is checked twice (the rescan runs as a separate command).
  function releaseOutcome(albumId, releaseId, res) {
    var mode = (res && res.mode) || '';
    function wait(ms) { return new Promise(function (r) { setTimeout(r, ms); }); }
    function load() { return api('GET', '/album/' + albumId).then(function (r) { return r.json(); }); }
    return wait(mode === 'rescan' ? 4000 : 1500).then(load)
      .then(function (fresh) {
        var cur = selectedRelease(fresh);
        return mode === 'rescan' && cur && cur.id === releaseId ? wait(6000).then(load) : fresh;
      })
      .then(function (fresh) {
        var cur = selectedRelease(fresh);
        var want = relById(fresh, releaseId);
        var name = '"' + fresh.title + '"';
        var rel = want ? releaseOption(fresh, want) : 'the new release';
        var st = stats(fresh);
        if (!cur || cur.id !== releaseId) return { kind: 'warn', fresh: fresh, text: revertText(fresh, want, cur) };
        if (mode === 'unchanged') return { kind: 'ok', fresh: fresh, text: name + ' already uses ' + rel + '.' };
        if (mode === 'filesRemoved') {
          return { kind: 'ok', fresh: fresh, text: 'Switched ' + name + ' to ' + rel + '. Removed its ' + plural(res.removed, 'downloaded file') +
            (data.recycleBin ? ' (moved to the recycle bin)' : ' (deleted)') + '. ' +
            (res.searched ? 'Search started for the new release.' : 'Search for the album to download this release.') };
        }
        if (mode === 'remapped') {
          var lost = res.unmapped || [];
          if (!lost.length) {
            return { kind: 'ok', fresh: fresh, text: 'Switched ' + name + ' to ' + rel + '. Its ' + plural(res.files, 'downloaded file') + ' moved to the tracks with the same songs.' };
          }
          return { kind: 'warn', fresh: fresh, text: 'Switched ' + name + ' to ' + rel + '. ' + st.have + ' of its files moved to the tracks with the same songs. ' +
            'It doesn\'t have ' + lost.slice(0, 3).map(function (t) { return '"' + t + '"'; }).join(', ') + (lost.length > 3 ? ' and ' + (lost.length - 3) + ' more' : '') +
            ', so ' + (lost.length === 1 ? 'that file is' : 'those files are') + ' now under Unmapped Files (Library → Unmapped Files), still on disk.' };
        }
        if (mode === 'rescan') {
          return { kind: st.have ? 'ok' : 'warn', fresh: fresh, text: 'Switched ' + name + ' to ' + rel + '. ' +
            (res.tracklistDiffers ? 'It has none of its files\' songs, so they couldn\'t move along. ' : '') +
            'Lidarr rescanned its files: ' +
            st.have + ' of ' + st.total + ' tracks have files now' + (st.have < st.total ? ' (search to fill the rest)' : '') + '.' };
        }
        return { kind: 'ok', fresh: fresh, text: 'Switched ' + name + ' to ' + rel + '.' };
      });
  }

  function stageRelease(sel) {
    var albumId = Number(sel.getAttribute('data-release-album'));
    var album = byId(albumId);
    var cur = album && selectedRelease(album);
    var id = Number(sel.value);
    if (cur && cur.id === id) delete releasePending[albumId];
    else releasePending[albumId] = id;
    sel.classList.toggle('av-rel-pending', releasePending[albumId] !== undefined);
    var btn = sel.parentNode.querySelector('.av-rel-confirm');
    if (btn) btn.outerHTML = confirmButton(albumId);
  }

  // Release changes go to the plugin's own endpoint with fetch keepalive, so the request completes
  // even when the page is left or reloaded right after. Until the server confirms, the change is
  // also kept in localStorage and resent on the next page load (the endpoint is idempotent).
  var RELEASE_QUEUE = 'albummanager.pendingReleases';

  function releaseQueue(update) {
    var q = {};
    try { q = JSON.parse(localStorage.getItem(RELEASE_QUEUE) || '{}') || {}; } catch (e) {}
    if (update) {
      update(q);
      try {
        if (Object.keys(q).length) localStorage.setItem(RELEASE_QUEUE, JSON.stringify(q));
        else localStorage.removeItem(RELEASE_QUEUE);
      } catch (e) {}
    }
    return q;
  }

  // Resolves with the set-release response. extra: { removeFiles, search } for a confirmed switch to
  // a release the files don't fit. Those are never resent after a reload (they delete files), only
  // plain switches are.
  function postRelease(albumId, releaseId, extra) {
    extra = extra || {};
    var queued = !extra.removeFiles && !extra.search;
    if (queued) releaseQueue(function (q) { q[albumId] = { releaseId: releaseId, at: Date.now() }; });
    var body = { albumId: albumId, releaseId: releaseId, removeFiles: !!extra.removeFiles, search: !!extra.search };
    return pluginApi('set-release', body, true)
      .then(function (r) {
        // Done, or permanently impossible (album/release gone): either way stop resending.
        if (queued && (r.ok || r.status === 400 || r.status === 404)) {
          releaseQueue(function (q) { if (q[albumId] && q[albumId].releaseId === releaseId) delete q[albumId]; });
        }
        return okOrThrow(r);
      })
      .then(function (r) { return r.json().catch(function () { return {}; }); });
  }

  // Resend release changes a previous page didn't see confirmed (at most a day old).
  function flushReleaseQueue() {
    var q = releaseQueue();
    Object.keys(q).forEach(function (id) {
      var e = q[id];
      if (!e || Date.now() - e.at > 86400000) { releaseQueue(function (x) { delete x[id]; }); return; }
      postRelease(Number(id), e.releaseId)
        .then(function () { if (data.albums) loadAlbums(true).then(schedule); })
        .catch(function (err) { if (window.console) console.warn('[AlbumManager] resending release change failed', err); });
    });
  }

  var releaseBusy = {}; // albumId -> a release change is being sent

  // Switch an album's selected release (ReleaseRulesService.SetRelease, like Lidarr's Edit Album).
  // Asks first when the album has a download in the queue, or files that can't move to the new
  // release; then reports what the server did (releaseOutcome). extra: { removeFiles, search, queueOk }.
  function setRelease(albumId, releaseId, el, extra) {
    var album = byId(albumId);
    if (!album || !album.releases) return;
    var prev = selectedRelease(album);
    if (prev && prev.id === releaseId) { delete releasePending[albumId]; renderContent(); schedule(); return; }
    var next = relById(album, releaseId);
    function undo() {
      delete releasePending[albumId];
      if (el && prev) el.value = String(prev.id);
      renderContent();
      schedule();
    }
    // A download in the queue was grabbed for the current release; say what switching means for it
    // (not for failed downloads: switching doesn't change anything for those).
    var queued = dlState(albumId);
    if (queued && queued.main.kind !== 'failed' && !(extra && extra.queueOk)) {
      confirmQueued(album, queued, prev, next, function (ok) {
        if (!ok) { undo(); return; }
        setRelease(albumId, releaseId, el, Object.assign({}, extra || {}, { queueOk: true }));
      });
      return;
    }
    // Files that don't fit the new release can't follow it: they have to go first, so ask.
    if (!(extra && extra.removeFiles) && prev && next && !filesFit(album, prev, next)) {
      confirmRemoveFiles(album, prev, next, function (choice) {
        if (!choice) { undo(); return; }
        setRelease(albumId, releaseId, el, { removeFiles: true, search: choice === 'search', queueOk: true });
      });
      return;
    }
    delete releasePending[albumId];
    releaseBusy[albumId] = true;
    if (el) el.disabled = true;
    var wasManaged = managed(album);
    var setRes = null;
    postRelease(albumId, releaseId, extra)
      .then(function (res) {
        setRes = res;
        album.releases.forEach(function (x) { x.monitored = x.id === releaseId; });
        data.tracksLoadedAt = 0; // the album's tracklist changed
        return releaseOutcome(albumId, releaseId, res);
      })
      .then(function (o) {
        var fresh = o.fresh;
        var i = (data.albums || []).indexOf(album);
        if (i >= 0 && fresh && fresh.id === albumId) {
          if (!fresh.artist) fresh.artist = album.artist;
          data.albums[i] = fresh;
        }
        var text = o.text;
        if (setRes && typeof setRes.managed === 'boolean' && setRes.managed !== wasManaged) {
          album.anyReleaseOk = setRes.managed;
          if (data.albums && data.albums[i]) data.albums[i].anyReleaseOk = setRes.managed;
          text += setRes.managed
            ? ' It is the rules pick, so Auto Release is on again.'
            : ' It isn\'t the rules pick, so Auto Release is now off: the release stays fixed.';
        }
        toast(text, o.kind);
        return loadReleaseCheck();
      })
      .catch(function (e) {
        if (window.console) console.warn('[AlbumManager] release change failed', e);
        // The user is told it failed, so don't apply it silently on the next page load.
        releaseQueue(function (q) { if (q[albumId] && q[albumId].releaseId === releaseId) delete q[albumId]; });
        if (el && prev) el.value = String(prev.id);
        toast('Could not change the release of "' + album.title + '": ' + (e.message || e), 'error');
      })
      .then(function () {
        delete releaseBusy[albumId];
        renderContent();
        schedule();
      });
  }

  function renderTable(list) {
    var cols = [
      ['', null, ''],
      ['Album Title', 'title', ''],
      ['Artist', 'artist', ''],
      ['Type', 'type', ''],
      ['Release Date', 'releaseDate', ''],
      ['Auto', 'auto', 'av-c-auto', AUTO_TIP],
      ['Release', 'release', 'av-c-release'],
      ['Tracks', 'progress', ''],
      ['Size', 'size', 'av-c-num']
    ].filter(function (c) { return c[1] !== 'auto' || data.rulesActive; }); // Auto Release only matters with release rules
    var head = cols.map(function (c) {
      if (!c[1]) {
        var all = list.length && list.every(function (a) { return select.ids[a.id]; });
        return '<th class="av-nosort av-selcol" style="width:30px"><span class="av-cb' + (all ? ' av-on-cb' : '') + '" data-select-all title="Select all">' +
          (all ? CHECK : '') + '</span></th>' + '<th class="av-nosort" style="width:30px"></th>';
      }
      var arrow = prefs.sortKey === c[1] ? '<span class="av-arrow">' + (prefs.sortDir === 'asc' ? '▲' : '▼') + '</span>' : '';
      return '<th data-sort="' + c[1] + '" class="' + c[2] + '"' + (c[3] ? ' title="' + esc(c[3]) + '"' : '') + '>' + esc(c[0]) + arrow + '</th>';
    }).join('');

    var rows = list.map(function (a) {
      var st = stats(a);
      var kind = statusKind(a, st);
      var t = releaseTime(a);
      var artist = a.artist || {};
      var date = t !== null ? new Date(t).toISOString().slice(0, 10) : '';
      var sel = !!select.ids[a.id];
      var rowCls = [sel ? 'av-selected-row' : '', wrongRelease(a) ? 'av-wrong-row' : ''].filter(Boolean).join(' ');
      return '<tr data-id="' + a.id + '"' + (rowCls ? ' class="' + rowCls + '"' : '') + '>' +
        '<td class="av-selcol"><span class="av-cb' + (sel ? ' av-on-cb' : '') + '">' + (sel ? CHECK : '') + '</span></td>' +
        '<td>' + monitorToggle(a) + '</td>' +
        '<td class="av-c-title"><a href="' + esc(urlBase + '/album/' + a.foreignAlbumId) + '" data-nav="/album/' + esc(a.foreignAlbumId) + '" title="' + esc(a.title) + '">' + esc(a.title) + '</a>' + plmAlbumHtml(a.id) + '</td>' +
        '<td class="av-c-artist">' + (artist.foreignArtistId
          ? '<a href="' + esc(urlBase + '/artist/' + artist.foreignArtistId) + '" data-nav="/artist/' + esc(artist.foreignArtistId) + '" title="' + esc(artistName(a)) + '">' + esc(artistName(a)) + '</a>'
          : esc(artistName(a))) + '</td>' +
        '<td>' + esc(a.albumType || '') + (a.secondaryTypes && a.secondaryTypes.length ? ' <span class="av-meta">(' + esc(a.secondaryTypes.join(', ')) + ')</span>' : '') + '</td>' +
        '<td>' + esc(date) + '</td>' +
        (data.rulesActive ? '<td class="av-c-auto">' + autoToggle(a) + '</td>' : '') +
        releaseCell(a, true) +
        '<td class="av-c-tracks"><div class="av-tpb" title="' + st.have + ' / ' + st.total + ' tracks"><span>' + st.have + ' / ' + st.total + '</span>' +
          '<div class="av-k-' + kind + '" style="width:' + (isComplete(st) ? 100 : st.pct) + '%"><span>' + st.have + ' / ' + st.total + '</span></div></div>' +
          dlSlot(a.id) + '</td>' +
        '<td class="av-c-num">' + (st.size ? esc(formatBytes(st.size)) : '') + '</td>' +
      '</tr>';
    }).join('');

    return '<div id="av-table-wrap"><table id="av-table"><thead><tr>' + head + '</tr></thead><tbody>' + rows + '</tbody></table></div>';
  }

  // Toggle an album's monitored flag through Lidarr's API (PUT /api/v1/album/monitor).
  function toggleMonitored(id, el) {
    var album = byId(id);
    if (!album) return;
    var next = !album.monitored;
    el.classList.add('av-busy');
    api('PUT', '/album/monitor', { albumIds: [id], monitored: next })
      .then(function () { album.monitored = next; })
      .catch(function (e) {
        // album.monitored is unchanged, so the re-render below shows the old state again.
        if (window.console) console.warn('[AlbumManager] monitor toggle failed', e);
        toast('Could not ' + (next ? 'monitor' : 'unmonitor') + ' "' + album.title + '": ' + (e.message || e), 'error');
      })
      .then(function () { keepScroll(renderContent); });
  }

  // ---------------------------------------------------------------- select mode & bulk actions

  function setSelectMode(on) {
    select.on = on;
    select.ids = {};
    select.last = null;
    select.message = '';
    var btn = document.getElementById('av-select');
    if (btn) {
      btn.classList.toggle('av-active', on);
      // As Lidarr's own Select Artists: "Stop Selecting" while on.
      var label = btn.querySelector('.av-label');
      if (label) label.textContent = on ? 'Stop Selecting' : 'Select Albums';
      btn.title = on ? 'Stop Selecting' : 'Select Albums';
    }
    syncSelection();
  }

  // Show select mode and the selection on the rendered cards/rows without re-rendering them.
  function syncSelection() {
    var root = document.getElementById('av-root');
    if (!root) return;
    root.classList.toggle('av-selmode', select.on);
    var host = document.getElementById('av-content');
    if (host) {
      host.querySelectorAll('.av-card[data-id], #av-table tr[data-id]').forEach(function (el) {
        var on = !!select.ids[el.getAttribute('data-id')];
        var row = el.tagName === 'TR';
        if (el.classList.contains(row ? 'av-selected-row' : 'av-selected') === on) return;
        el.classList.toggle(row ? 'av-selected-row' : 'av-selected', on);
        var box = el.querySelector(row ? '.av-selcol .av-cb' : '.av-sel');
        if (box) { box.classList.toggle('av-on-cb', on); box.innerHTML = on ? CHECK : ''; }
      });
      var head = host.querySelector('[data-select-all]');
      if (head) {
        var all = lastVisible.length > 0 && lastVisible.every(function (a) { return select.ids[a.id]; });
        head.classList.toggle('av-on-cb', all);
        head.innerHTML = all ? CHECK : '';
      }
    }
    renderActions();
  }

  function selectedIds() {
    return Object.keys(select.ids).map(Number);
  }

  function pruneSelection(list) {
    if (!select.on) return;
    var visible = {};
    list.forEach(function (a) { visible[a.id] = true; });
    Object.keys(select.ids).forEach(function (id) { if (!visible[id]) delete select.ids[id]; });
  }

  // Shift-click selects the range between the last clicked album and this one (in visible order).
  function toggleSelected(id, range) {
    var on = !select.ids[id];
    if (range && select.last !== null) {
      var ids = lastVisible.map(function (a) { return a.id; });
      var i = ids.indexOf(select.last), j = ids.indexOf(id);
      if (i >= 0 && j >= 0) {
        on = !!select.ids[select.last];
        ids.slice(Math.min(i, j), Math.max(i, j) + 1).forEach(function (x) {
          if (on) select.ids[x] = true; else delete select.ids[x];
        });
      }
    } else if (on) {
      select.ids[id] = true;
    } else {
      delete select.ids[id];
    }
    select.last = id;
    select.message = '';
    syncSelection();
  }

  function toggleSelectAllVisible() {
    var all = lastVisible.length && lastVisible.every(function (a) { return select.ids[a.id]; });
    select.ids = {};
    if (!all) lastVisible.forEach(function (a) { select.ids[a.id] = true; });
    select.message = '';
    syncSelection();
  }

  // A table narrower than before (fewer albums shown) clamps the restore; its scroll event is ours,
  // not the user's, so it must not overwrite tableScrollX.
  var restoredWrap = null;

  function restoreTableX() {
    var wrap = tableScrollX && document.getElementById('av-table-wrap');
    if (!wrap || wrap.scrollLeft === tableScrollX) return;
    var before = wrap.scrollLeft;
    wrap.scrollLeft = tableScrollX;
    if (wrap.scrollLeft !== before) restoredWrap = wrap;
  }

  // Scroll events don't bubble: listen in the capture phase (the table is redrawn often).
  document.addEventListener('scroll', function (e) {
    var t = e.target;
    // The body only scrolls up and down; a sideways scroll (focus, scrollIntoView) is undone.
    if (t && t.id === 'av-body' && t.scrollLeft) { t.scrollLeft = 0; return; }
    if (!t || t.id !== 'av-table-wrap' || !t.isConnected) return;
    if (t === restoredWrap) { restoredWrap = null; return; }
    tableScrollX = t.scrollLeft;
  }, true);

  function keepScroll(fn) {
    var body = document.getElementById('av-body');
    var y = body ? body.scrollTop : 0;
    fn();
    if (body) body.scrollTop = y;
  }

  var ACTION_TIPS = {
    autoOn: 'The release rules manage these albums and switch them to their pick when the files can move along.',
    autoOff: 'Fix the current release of these albums; the release rules leave them alone.',
    rules: 'Switch these albums to the rules pick (only albums with Auto Release on).\n' +
      'Never deletes files: albums whose files can\'t move to the pick keep their release.',
    rulesForce: 'Switch these albums to the rules pick (only albums with Auto Release on), also those whose ' +
      'files can\'t move to it: their files are removed and the album is searched for the new release.'
  };

  function actionButton(action, label, kind, disabled) {
    return '<button type="button" data-action="' + action + '" class="av-abtn ' + cls('Button-button') + ' ' + cls('Button-' + kind) +
      ' av-b-' + kind + '"' + (disabled ? ' disabled' : '') + (ACTION_TIPS[action] ? ' title="' + esc(ACTION_TIPS[action]) + '"' : '') + '>' + esc(label) + '</button>';
  }

  // Built on first use: HIDE_ICONS is defined further down.
  var ACTION_ICONS = null;
  function actionIcon(action) {
    if (action === 'refresh') return borrowIcon('refresh');
    if (!ACTION_ICONS) ACTION_ICONS = {
    monitor: HIDE_ICONS.monitored,
    unmonitor: HIDE_ICONS.unmonitored,
    search: '<svg viewBox="0 0 24 24"><circle cx="10" cy="10" r="6.8" fill="none" stroke="currentColor" stroke-width="3"/>' +
      '<path d="M15.2 15.2l6 6" stroke="currentColor" stroke-width="3.4" stroke-linecap="round"/></svg>',
    autoOn: HIDE_ICONS.auto,
    autoOff: HIDE_ICONS.auto.replace('</svg>', '<path d="M2 22L22 2" stroke="currentColor" stroke-width="2.6"/></svg>'),
    rules: HIDE_ICONS.matching,
    // The star with a download arrow: the rules pick, downloaded again.
    rulesForce: '<svg viewBox="0 0 24 24"><path fill="currentColor" d="M10 1.2l2.6 5.3 5.8.85-4.2 4.1 1 5.8L10 14.5l-5.2 2.75 1-5.8-4.2-4.1 5.8-.85z"/>' +
      '<path d="M18.5 12.5v8.5M15 17.6l3.5 3.6 3.5-3.6" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"/></svg>',
    'delete': '<svg viewBox="0 0 24 24"><path fill="currentColor" d="M8.5 1.5h7l1 2.5H21v3H3V4h4.5zM4.5 8.5h15l-1.3 13a2 2 0 0 1-2 1.8H7.8a2 2 0 0 1-2-1.8z"/></svg>'
    };
    return ACTION_ICONS[action] || '';
  }

  // Select-mode actions are toolbar buttons (icon + label), like the buttons next to them.
  function toolbarAction(action, label, disabled, longLabel) {
    // Running (select.running): a spinning icon, like Lidarr's toolbar buttons.
    var running = select.busy && select.running === action;
    var icon = running ? ARC : actionIcon(action);
    var tip = (longLabel || label) + (ACTION_TIPS[action] ? '\n' + ACTION_TIPS[action] : '');
    return '<a data-action="' + action + '" class="av-btn ' + cls('PageToolbarButton-toolbarButton') +
      (action === 'delete' ? ' av-danger' : action === 'rulesForce' ? ' av-warn' : '') + (disabled ? ' av-disabled' : '') +
      (running ? ' av-running' : '') + '" title="' + esc(tip) + '"' +
      (disabled ? ' aria-disabled="true"' : '') + '>' +
      '<span class="av-icon">' + icon + '</span>' +
      '<div class="' + cls('PageToolbarButton-labelContainer') + '"><div class="av-label ' + cls('PageToolbarButton-label') + '">' + esc(label) + '</div></div></a>';
  }

  function renderActions() {
    var bar = document.getElementById('av-actions');
    if (!bar) return;
    var allBtn = document.getElementById('av-selall');
    if (allBtn) {
      var all = select.on && lastVisible.length > 0 && lastVisible.every(function (a) { return select.ids[a.id]; });
      allBtn.hidden = !select.on;
      allBtn.classList.toggle('av-selected', all);
      allBtn.classList.toggle('av-disabled', !!select.busy);
      allBtn.setAttribute('aria-pressed', all ? 'true' : 'false');
      allBtn.querySelector('.av-sel').innerHTML = all ? CHECK : '';
    }
    bar.hidden = !select.on;
    if (bar.hidden) { bar.innerHTML = ''; bar.removeAttribute('data-av-key'); return; }
    var n = selectedIds().length;
    var none = n === 0 || select.busy;
    var html =
      '<div class="av-sep"></div>' +
      toolbarAction('monitor', 'Monitor', none) +
      toolbarAction('unmonitor', 'Unmonitor', none) +
      toolbarAction('search', 'Search', none) +
      toolbarAction('refresh', 'Refresh Metadata', none) +
      '<div class="av-sep"></div>' +
      toolbarAction('autoOn', 'Auto On', none, 'Auto Release On') +
      toolbarAction('autoOff', 'Auto Off', none, 'Auto Release Off') +
      toolbarAction('rules', 'Apply Rules', none, 'Apply Release Rules (keep files)') +
      toolbarAction('rulesForce', 'Force Rules', none, 'Force Release Rules (replace files)') +
      '<div class="av-sep"></div>' +
      toolbarAction('delete', 'Delete', none) +
      '<div class="av-a-info"><span class="av-a-count">' + plural(n, 'album') + ' selected</span>' +
      (select.message ? '<span class="av-a-msg" title="' + esc(select.message) + '">' + esc(select.message) + '</span>' : '') + '</div>';
    // Unchanged: keep the nodes (no flicker, hover and tooltips survive re-renders).
    if (bar.getAttribute('data-av-key') === html) return;
    bar.setAttribute('data-av-key', html);
    bar.innerHTML = html;
  }

  function onActionClick(e) {
    var b = e.target.closest && e.target.closest('[data-action]');
    if (!b || b.disabled || b.classList.contains('av-disabled')) return;
    var action = b.getAttribute('data-action');
    if (action === 'all') { toggleSelectAllVisible(); return; }
    var ids = selectedIds();
    if (!ids.length) return;
    if (action === 'delete') { confirmDelete(ids); return; }
    if (action === 'rulesForce') { confirmForceRules(ids); return; }
    runAction(action, ids);
  }

  var idIndex = { list: null, len: 0, map: {} };

  function byId(id) {
    var list = data.albums;
    if (!list) return undefined;
    if (idIndex.list !== list || idIndex.len !== list.length) {
      idIndex = { list: list, len: list.length, map: {} };
      list.forEach(function (a, i) { idIndex.map[a.id] = i; });
    }
    var a = list[idIndex.map[id]];
    return a && a.id === id ? a : undefined;
  }

  function runAction(action, ids, opts) {
    select.busy = true;
    select.running = action;
    select.message = 'Working…';
    renderActions();
    var job;
    switch (action) {
      case 'monitor':
      case 'unmonitor':
        var monitored = action === 'monitor';
        job = api('PUT', '/album/monitor', { albumIds: ids, monitored: monitored }).then(function () {
          ids.forEach(function (id) { var a = byId(id); if (a) a.monitored = monitored; });
          return (monitored ? 'Monitored ' : 'Unmonitored ') + plural(ids.length, 'album') + '.';
        });
        break;
      case 'search':
        job = api('POST', '/command', { name: 'AlbumSearch', albumIds: ids }).then(function () {
          return 'Search started for ' + plural(ids.length, 'album') + ' — see System → Tasks / Activity.';
        });
        break;
      case 'refresh':
        // RefreshAlbum takes one album per command; Lidarr queues them.
        job = Promise.all(ids.map(function (id) {
          return api('POST', '/command', { name: 'RefreshAlbum', albumId: id });
        })).then(function () {
          return 'Metadata refresh queued for ' + plural(ids.length, 'album') + '.';
        });
        break;
      case 'autoOn':
      case 'autoOff':
        job = setManaged(ids, action === 'autoOn').then(function (res) {
          return 'Auto Release ' + (action === 'autoOn' ? 'on' : 'off') + ' for ' + plural(ids.length, 'album') +
            (res.switched ? ', ' + res.switched + ' switched to the rules pick' : '') + '.';
        });
        break;
      case 'rules':
      case 'rulesForce':
        // Plugin command (ReleaseRulesService): picks each album's release from the
        // "Release Rules (AlbumManager)" connections; albums with files switch only when the
        // better release has the same songs (the files move along).
        // Force Rules: also albums whose files can't move; their files go and they're searched.
        select.message = (action === 'rulesForce' ? 'Forcing' : 'Applying') + ' release rules to ' + plural(ids.length, 'album') + '…';
        renderActions();
        var liveAt = Date.now();
        job = api('POST', '/command', { name: 'ApplyReleaseRules', albumIds: ids, force: action === 'rulesForce' })
          .then(function (r) { return r.json(); })
          .then(function (cmd) {
            // While it runs: its progress, and the list reloaded now and then so switched releases
            // and the Wrong release marks show as they change (not more often than a load takes x3).
            return waitForCommand(cmd.id, 600, function (c) {
              var m = /^Applying release rules: (\d+) of (\d+)/.exec(c.message || '');
              if (m) {
                select.message = (action === 'rulesForce' ? 'Forcing' : 'Applying') + ' release rules: ' + m[1] + ' of ' + plural(Number(m[2]), 'album') + '…';
                renderActions();
              }
              if (!data.loading && Date.now() - liveAt > Math.max(5000, 3 * (data.loadMs || 0))) {
                liveAt = Date.now();
                data.tracksLoadedAt = 0;
                loadAlbums(true);
              }
            });
          })
          .then(function (cmd) {
            data.tracksLoadedAt = 0;
            return loadAlbums(true).then(function () {
              return (cmd.message || 'Release rules applied') + '.';
            });
          });
        break;
      case 'delete':
        var qs = '?deleteFiles=' + !!opts.deleteFiles + '&addImportListExclusion=' + !!opts.addImportListExclusion;
        var done = [];
        // Sequential, so a failure stops the rest and we know exactly what was deleted.
        job = ids.reduce(function (p, id) {
          return p.then(function () {
            return api('DELETE', '/album/' + id + qs).then(function () { done.push(id); });
          });
        }, Promise.resolve()).then(function () {
          return 'Deleted ' + plural(done.length, 'album') + (opts.deleteFiles ? ' and their files' : '') + '.';
        }, function (err) {
          throw new Error('Deleted ' + done.length + ' of ' + ids.length + ', then failed: ' + err.message);
        }).finally(function () {
          data.albums = (data.albums || []).filter(function (a) { return done.indexOf(a.id) < 0; });
          done.forEach(function (id) { delete select.ids[id]; });
        });
        break;
      default:
        return;
    }
    job.then(function (msg) { select.message = msg; }, function (err) {
      select.message = 'Failed: ' + (err.message || err);
      if (window.console) console.warn('[AlbumManager]', err);
    }).then(function () {
      select.busy = false;
      select.running = null;
      keepScroll(renderContent);
    });
  }

  // Poll a Lidarr command until it finishes (max ~60s). onPoll(cmd): each poll while it runs.
  function waitForCommand(id, maxSeconds, onPoll) {
    var tries = 0;
    var limit = maxSeconds || 60;
    function poll() {
      return new Promise(function (res) { setTimeout(res, tries++ ? 1000 : 300); })
        .then(function () { return api('GET', '/command/' + id); })
        .then(function (r) { return r.json(); })
        .then(function (cmd) {
          if (cmd.status === 'completed') return cmd;
          if (cmd.status === 'failed' || cmd.status === 'aborted' || cmd.status === 'cancelled') {
            throw new Error(cmd.message || cmd.exception || 'command ' + cmd.status);
          }
          if (tries > limit) return { message: 'Still running — check System → Tasks' };
          if (onPoll) onPoll(cmd);
          return poll();
        });
    }
    return poll();
  }

  // Force Rules: names the albums whose files would be replaced (the server's release check knows
  // which downloaded albums' files can't move to the rules pick). None: same as Apply Rules, no question.
  function confirmForceRules(ids) {
    var hit = ids.map(byId).filter(function (a) { var m = a && wrongRelease(a); return m && m.downloaded && !m.canMove; });
    if (!hit.length) { runAction('rulesForce', ids); return; }
    var names = hit.slice(0, 8).map(function (a) {
      var m = wrongRelease(a);
      var cur = relById(a, m.current), pick = relById(a, m.preferred);
      return '<li>' + esc(a.title) + ' <span class="av-meta">— ' + esc(artistName(a)) + ', ' + esc(plural(stats(a).have, 'file')) +
        (cur && pick && cur.trackCount !== pick.trackCount ? ', ' + cur.trackCount + ' → ' + pick.trackCount + ' tracks'
          : m.unmatched ? ', ' + plural(m.unmatched, 'song') + ' not on the new release' : '') + '</span></li>';
    }).join('') + (hit.length > 8 ? '<li>… and ' + (hit.length - 8) + ' more</li>' : '');
    openDialog({
      title: 'Force release rules on ' + plural(ids.length, 'album') + '?',
      body: '<p>The downloaded files of ' + esc(plural(hit.length, 'album')) + ' can\'t move to the rules pick. ' +
          'Their files are removed and the albums are searched for the new release:</p><ul>' + names + '</ul>' +
        '<p class="' + (data.recycleBin ? '' : 'av-del-warn') + '">' + esc(data.recycleBin
          ? 'The files go to Lidarr\'s recycle bin (' + data.recycleBin + ').'
          : 'Lidarr has no recycle bin set, so the files are deleted permanently. This cannot be undone.') + '</p>' +
        '<p>The other albums switch as with Apply Rules, keeping their files.</p>',
      foot: actionButton('cancel', 'Cancel', 'default') + actionButton('confirm', 'Replace & Search', 'danger'),
      onAction: function (act, dlg) {
        if (act !== 'confirm') return;
        dlg.close();
        runAction('rulesForce', ids);
      }
    });
  }

  function confirmDelete(ids) {
    var names = ids.slice(0, 8).map(function (id) {
      var a = byId(id);
      return a ? '<li>' + esc(a.title) + ' <span class="av-meta">— ' + esc(artistName(a)) + '</span></li>' : '';
    }).join('') + (ids.length > 8 ? '<li>… and ' + (ids.length - 8) + ' more</li>' : '');

    var dlg = openDialog({
      title: 'Delete ' + plural(ids.length, 'album'),
      body: '<p>These albums will be removed from Lidarr:</p><ul>' + names + '</ul>' +
        '<label><input type="checkbox" id="av-del-files"> Delete album files from disk</label>' +
        '<label><input type="checkbox" id="av-del-excl"> Add to import list exclusion</label>' +
        '<p class="av-del-warn" hidden>' + (data.recycleBin
          ? 'Files will be moved to Lidarr\'s recycle bin (' + esc(data.recycleBin) + ').'
          : 'Lidarr has no recycle bin set, so the files will be permanently deleted from disk. This cannot be undone.') + '</p>',
      foot: actionButton('cancel', 'Cancel', 'default') + actionButton('confirm', 'Delete', 'danger'),
      onAction: function (act) {
        if (act !== 'confirm') return;
        var opts = { deleteFiles: files.checked, addImportListExclusion: dlg.el.querySelector('#av-del-excl').checked };
        dlg.close();
        runAction('delete', ids, opts);
      }
    });
    var files = dlg.el.querySelector('#av-del-files');
    files.addEventListener('change', function () { dlg.el.querySelector('.av-del-warn').hidden = !files.checked; });
  }

  // One line of a footer's statistics.
  function statRow(k, v) { return '<span>' + esc(k) + '</span><div>' + esc(v) + '</div>'; }

  function renderFooter(list) {
    var all = data.albums || [];
    var monitored = 0, complete = 0, size = 0, tracks = 0, files = 0;
    all.forEach(function (a) {
      var st = stats(a);
      if (a.monitored) monitored++;
      if (isComplete(st)) complete++;
      size += st.size;
      tracks += st.total;
      files += st.have;
    });
    return '<div class="av-footer">' +
      '<div class="av-legend">' +
        '<div><span class="av-k-complete"></span>All tracks downloaded</div>' +
        '<div><span class="av-k-missing"></span>Missing tracks (album monitored)</div>' +
        '<div><span class="av-k-unmonitored"></span>Missing tracks (album not monitored)</div>' +
      '</div>' +
      '<div class="av-stats">' + statRow('Albums', all.length) + statRow('Shown', list.length) +
        '<span>In Download Queue</span><div class="av-dlcount">' + Object.keys(data.queue).length + '</div></div>' +
      '<div class="av-stats">' + statRow('Monitored', monitored) + statRow('Unmonitored', all.length - monitored) + '</div>' +
      '<div class="av-stats">' + statRow('Complete', complete) + statRow('Tracks', files + ' / ' + tracks) + '</div>' +
      '<div class="av-stats">' + statRow('Total File Size', formatBytes(size)) +
        (data.rulesActive ? statRow('Wrong Release', all.filter(wrongRelease).length) + statRow('Fixed Release', all.filter(function (a) { return !managed(a); }).length) : '') + '</div>' +
    '</div>';
  }

  // ---------------------------------------------------------------- menus

  function item(label, selected, onPick, extra, tip) {
    return { label: label, selected: selected, onPick: onPick, extra: extra || '', tip: tip || '' };
  }

  // Our View menu: the views and the poster size.
  function viewMenu() {
    var albums = prefs.view === 'albums';
    var items = [
      item('Artists', prefs.view === 'artists', function () { setView('artists'); }),
      'sep',
      'Albums',
      item('Posters', albums && prefs.layout === 'posters', function () { setView('albums', 'posters'); }),
      item('Table', albums && prefs.layout === 'table', function () { setView('albums', 'table'); })
    ];
    if (prefs.layout === 'posters') {
      items.push('sep', 'Poster size');
      [['small', 'Small'], ['medium', 'Medium'], ['large', 'Large']].forEach(function (s) {
        items.push(item(s[1], prefs.size === s[0], function () { prefs.size = s[0]; savePrefs(); renderContent(); }));
      });
    }
    return items;
  }

  // Search Missing: every released, monitored album with missing tracks that the filter and search
  // leave, on every page. Albums already in the download queue are left alone.
  function confirmSearchMissing() {
    if (!data.albums) return;
    var now = Date.now();
    var ids = visibleAlbums().filter(function (a) {
      var t = releaseTime(a);
      return a.monitored && !isComplete(stats(a)) && !data.queue[a.id] && !(t !== null && t > now);
    }).map(function (a) { return a.id; });
    if (!ids.length) {
      toast('Nothing to search: no monitored album shown here is missing tracks.', 'ok');
      return;
    }
    openDialog({
      title: 'Search ' + plural(ids.length, 'missing album') + '?',
      body: '<p>Searches every monitored album with missing tracks that matches the current filter and search, ' +
        'on all pages. Albums already in the download queue or not released yet are skipped.</p>' +
        '<p>Each album is searched on your indexers one after another, and what is found is downloaded.</p>',
      foot: actionButton('cancel', 'Cancel', 'default') + actionButton('ok', 'Search', 'primary'),
      onAction: function (act, dlg) {
        dlg.close();
        api('POST', '/command', { name: 'AlbumSearch', albumIds: ids })
          .then(function () { toast('Search started for ' + plural(ids.length, 'album') + ' — see System → Tasks / Activity.', 'ok'); })
          .catch(function (e) { toast('Could not start the search: ' + (e.message || e), 'error'); });
      }
    });
  }

  function sortMenu() {
    var key = prefs.sortKey;
    var dir = prefs.sortDir;
    return SORTS.map(function (s) {
      var sel = key === s[0];
      return item(s[1], sel, function () { pickSort(s[0]); }, sel ? (dir === 'asc' ? '▲' : '▼') : '');
    });
  }

  function filterMenu() {
    // Playlist Songs: albums with songs of the playlists (Library → Playlists), once there are any.
    var items = FILTERS.filter(function (f) { return f[0] !== 'playlist' || (plLib.songs && plLib.songs.length) || prefs.filter === 'playlist'; }).map(function (f) {
      return item(f[1], prefs.filter === f[0], function () { prefs.filter = f[0]; savePrefs(); renderContent(); },
        '', f[0] === 'playlist' ? 'Albums with songs of your playlists (Library → Playlists)' : undefined);
    });
    var types = {};
    (data.albums || []).forEach(function (a) { types[a.albumType || 'Other'] = true; });
    var typeList = Object.keys(types).sort();
    if (typeList.length > 1) {
      items.push('sep', 'Album type');
      items.push(item('Any', prefs.type === 'any', function () { prefs.type = 'any'; savePrefs(); renderContent(); }));
      typeList.forEach(function (t) {
        items.push(item(t, prefs.type === t, function () { prefs.type = t; savePrefs(); renderContent(); }));
      });
    }
    return items;
  }

  function closeMenu() {
    if (openMenu) {
      openMenu.el.remove();
      openMenu = null;
    }
  }

  function toggleMenu(anchor, build) {
    var same = openMenu && openMenu.anchor === anchor;
    closeMenu();
    if (same) return;

    var el = document.createElement('div');
    el.className = 'av-menu ' + cls('MenuContent-menuContent');
    build().forEach(function (it) {
      if (it === 'sep') {
        el.insertAdjacentHTML('beforeend', '<div class="av-msep"></div>');
      } else if (typeof it === 'string') {
        el.insertAdjacentHTML('beforeend', '<div class="av-mhead">' + esc(it) + '</div>');
      } else {
        var a = document.createElement('a');
        a.className = 'av-mitem ' + cls('MenuItem-menuItem');
        a.innerHTML = '<span>' + esc(it.label) + (it.extra ? ' ' + it.extra : '') + '</span><span class="av-check">' + (it.selected ? CHECK : '') + '</span>';
        if (it.tip) a.title = it.tip;
        a.addEventListener('click', function (e) {
          e.preventDefault();
          closeMenu();
          it.onPick();
        });
        el.appendChild(a);
      }
    });
    document.body.appendChild(el);

    var r = anchor.getBoundingClientRect();
    el.style.top = r.bottom + 'px';
    el.style.left = Math.max(8, Math.min(r.left, window.innerWidth - el.offsetWidth - 8)) + 'px';
    openMenu = { el: el, anchor: anchor };
  }

  document.addEventListener('mousedown', function (e) {
    if (!openMenu) return;
    if (openMenu.el.contains(e.target) || openMenu.anchor.contains(e.target)) return;
    closeMenu();
  }, true);
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape') closeMenu(); });
  window.addEventListener('resize', closeMenu);

  // ---------------------------------------------------------------- hooks into Lidarr's own UI

  // Remember when the Library toolbar's View menu button (eye icon) is clicked, so the menu that
  // opens next can get an "Albums" entry. Language-independent: matches by icon, not text.
  document.addEventListener('click', function (e) {
    if (!isLibrary() || isOurView() || !e.target.closest) return;
    var btnCls = cls('ToolbarMenuButton-menuButton');
    var btn = btnCls && e.target.closest('.' + btnCls);
    if (!btn) return;
    var toolbar = btn.closest('.' + cls('PageToolbar-toolbar'));
    var menus = toolbar ? qa('ToolbarMenuButton-menuButton', toolbar) : [];
    var view = menus.filter(function (m) { return iconOf(m) === 'eye'; })[0] || menus[0];
    if (toolbar && view === btn) {
      viewMenuArmedAt = Date.now();
      schedule();
    } else {
      viewMenuArmedAt = 0;
    }
  }, true);

  function injectViewMenuItem() {
    if (!viewMenuArmedAt) return;
    if (Date.now() - viewMenuArmedAt > 2000) { viewMenuArmedAt = 0; return; }
    // Lidarr keeps the closed menus' (empty) containers in the page: take the open one, with items.
    var menus = qa('MenuContent-menuContent').filter(function (m) { return notOurs(m) && qa('MenuItem-menuItem', m).length; });
    var menu = menus[menus.length - 1];
    if (!menu || menu.querySelector('.av-view-item')) return;
    var items = qa('MenuItem-menuItem', menu);
    var last = items[items.length - 1];
    if (!last) return;
    viewMenuArmedAt = 0;

    [['albums', 'Albums']].forEach(function (v) {
      var clone = last.cloneNode(true);
      clone.classList.add('av-view-item');
      clone.removeAttribute('href');
      clone.style.cursor = 'pointer';
      var inner = qa('SelectedMenuItem-item', clone)[0] || clone;
      // Replace the label text (first non-empty text node) and show the check icon as unselected.
      setFirstText(inner, v[1]);
      var sel = cls('SelectedMenuItem-isSelected');
      var notSel = cls('SelectedMenuItem-isNotSelected');
      inner.querySelectorAll('svg').forEach(function (svg) {
        if (sel) svg.classList.remove(sel);
        if (notSel) svg.classList.add(notSel);
      });
      clone.addEventListener('click', function (e) {
        e.preventDefault();
        setView(v[0]);
      });
      last.parentNode.appendChild(clone);
    });
  }

  function setFirstText(el, text) {
    var walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    for (var n = walker.nextNode(); n; n = walker.nextNode()) {
      if (n.nodeValue.trim()) { n.nodeValue = text; return; }
    }
  }

  // Sidebar: "Albums" as a top-level entry right below Library (cloned from the
  // Calendar entry, with its own icon). While it is shown, Library is drawn as
  // inactive (React still considers it active, since the path is "/"), and its "Library" link
  // switches back to the artist view.
  var SIDE_ITEMS = [
    ['albums', 'Albums', '0 0 512 512',
      '<path fill="currentColor" fill-rule="evenodd" d="M256 16a240 240 0 1 0 0 480 240 240 0 1 0 0-480zm0 176a64 64 0 1 1 0 128 64 64 0 1 1 0-128zm0 40a24 24 0 1 0 0 48 24 24 0 1 0 0-48z"/>']
  ];

  function ensureSidebarItem() {
    var sidebar = q('PageSidebar-sidebar');
    var itemCls = cls('PageSidebarItem-item');
    if (!sidebar || !itemCls) return;
    var libLink = sidebar.querySelector('a[href="' + urlBase + '/"]:not(.av-side-link)');
    var libItem = libLink && libLink.closest('.' + itemCls);
    var calLink = sidebar.querySelector('a[href$="/calendar"]');
    var template = calLink && calLink.closest('.' + itemCls);
    if (!libItem || !template) return;
    ensureStyle();

    var activeItem = cls('PageSidebarItem-isActiveItem');
    var activeParent = cls('PageSidebarItem-isActiveParentLink');
    var activeLink = cls('PageSidebarItem-isActiveLink');
    var anchor = libItem;

    SIDE_ITEMS.forEach(function (v) {
      var item = sidebar.querySelector('.av-side-item[data-av-view="' + v[0] + '"]');
      if (!item) {
        item = template.cloneNode(true);
        item.classList.add('av-side-item');
        item.setAttribute('data-av-view', v[0]);
        var link = item.querySelector('a');
        link.classList.add('av-side-link');
        link.setAttribute('data-av-view', v[0]);
        link.setAttribute('href', urlBase + '/');
        var svg = link.querySelector('svg');
        if (svg) {
          svg.setAttribute('viewBox', v[2]);
          svg.innerHTML = v[3];
        }
        setFirstText(link, v[1]);
        link.addEventListener('click', function (e) {
          if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
          e.preventDefault();
          if (isLibrary()) { setView(v[0]); return; }
          prefs.view = v[0];
          savePrefs();
          navigate('/');
        });
      }
      if (item.previousElementSibling !== anchor) anchor.parentNode.insertBefore(item, anchor.nextSibling);
      anchor = item;

      var on = isLibrary() && prefs.view === v[0];
      var a = item.querySelector('a');
      if (activeItem) item.classList.toggle(activeItem, on);
      if (activeParent) a.classList.toggle(activeParent, on);
      if (activeLink) a.classList.toggle(activeLink, on);
    });

    // Our Albums view or Playlists page: Lidarr's Library entry isn't the active one.
    var ours = (isLibrary() && isOurView()) || isPlPage();
    if (ours !== libItem.hasAttribute('data-av-inactive')) {
      if (ours) libItem.setAttribute('data-av-inactive', ''); else libItem.removeAttribute('data-av-inactive');
    }

    if (!libLink.__avHooked) {
      libLink.__avHooked = true;
      libLink.addEventListener('click', function () {
        if (isOurView()) setView('artists');
      }, true);
    }
  }

  // ---------------------------------------------------------------- mount / unmount

  function mount() {
    var main = q('Page-main');
    if (!main) return;
    ensureStyle();
    var root = document.getElementById('av-root');
    if (!root) {
      root = buildRoot();
      main.appendChild(root);
      render();
      ensureData();
      if (savedScroll) {
        var y = savedScroll;
        savedScroll = 0;
        requestAnimationFrame(function () {
          var body = document.getElementById('av-body');
          if (body) body.scrollTop = y;
        });
      }
    } else if (root.parentNode !== main) {
      // Moving the view resets its scroll positions: put them back.
      var body = document.getElementById('av-body');
      var top = body ? body.scrollTop : 0;
      main.appendChild(root);
      if (body) body.scrollTop = top;
      restoreTableX();
    }
    if (!main.classList.contains('av-on')) main.classList.add('av-on');
    refreshIcons(root);
  }

  // Runs on every sync outside our views: only does work when our view was shown.
  function unmount() {
    var root = document.getElementById('av-root');
    if (!root) {
      // Lidarr may have dropped our view itself; never leave its page hidden.
      document.querySelectorAll('.av-on').forEach(function (el) { el.classList.remove('av-on'); });
      return;
    }
    root.remove();
    select.on = false;
    select.ids = {};
    closeMenu();
    document.querySelectorAll('.av-on').forEach(function (el) { el.classList.remove('av-on'); });
  }

  // ---------------------------------------------------------------- artist page
  //
  // Lidarr's artist page lists albums in React-rendered tables (one per album type). We add a
  // Release cell (before Status; the same dropdown as our album table) and an Auto Release cell to
  // each row, show the download state in its search buttons, and hide the Rating column. React
  // leaves foreign nodes alone, and every sync re-checks the rows.

  var artistPagePath = null;
  var artistReloadAt = 0;

  // Cells we add to Lidarr's album tables (artist page, Wanted); Lidarr's own columns go by position.
  function notOurCell(c) {
    return !/\bav-(artist|wanted)-(rel|auto)h?\b/.test(c.className);
  }

  // The header row of the table a row is in.
  function headRow(tr) {
    var table = tr.closest('table');
    return table && table.querySelector('thead tr');
  }

  // Lidarr's plain cell class (padding, borders), borrowed from one of the row's own cells.
  function lidarrCellClass(cells) {
    return Array.prototype.slice.call(cells).map(function (c) {
      return (c.className.match(/\bTableRowCell-cell-[\w-]{5}\b/) || [])[0];
    }).filter(Boolean)[0] || '';
  }

  // Our Auto Release cell in one of Lidarr's album tables, before `before` (a cell of that row), with
  // its header before `beforeTh`. cellCls: our class for the cell; the header gets cellCls + "h".
  function placeAutoCell(tr, album, before, cellCls, beforeTh) {
    var td = tr.querySelector('td.' + cellCls);
    if (!td) {
      td = document.createElement('td');
      var cellClass = lidarrCellClass(tr.cells);
      td.className = cellCls + (cellClass ? ' ' + cellClass : '');
    }
    if (td.nextSibling !== before) tr.insertBefore(td, before);
    var key = album ? JSON.stringify([album.id, managed(album), !!autoBusy[album.id]]) : '';
    if (td.getAttribute('data-av-key') !== key) {
      td.innerHTML = album ? autoToggle(album) : '';
      td.setAttribute('data-av-key', key);
    }

    var head = headRow(tr);
    if (!head || !beforeTh || beforeTh.parentNode !== head) return;
    var th = head.querySelector('th.' + cellCls + 'h');
    if (!th) {
      th = document.createElement('th');
      var sample = Array.prototype.slice.call(head.cells).filter(notOurCell)[1];
      th.className = cellCls + 'h ' + (sample ? sample.className : '');
      th.textContent = 'Auto';
      th.title = AUTO_TIP;
    }
    if (th.nextSibling !== beforeTh) head.insertBefore(th, beforeTh);
  }

  function isArtistPage() {
    return /^\/artist\/[^/]+\/?$/.test(relPath());
  }

  // ---- hide filters (header icons; hide album rows on Lidarr's pages, cards/rows in our Albums view)

  // Which kind of page this is for the filters, or '' on pages without an album or artist list.
  function hidePage() {
    if (isArtistPage()) return 'artist';
    if (isLibrary()) return prefs.view === 'albums' ? 'albums' : 'library';
    if (/^\/wanted\/(missing|cutoffunmet)\/?$/.test(relPath())) return 'wanted';
    return '';
  }

  // The filters offered on this page: the rules ones only with release rules, "all tracks" not on
  // Missing, only Unmonitored on the Library's artist list.
  function hideFiltersHere() {
    var path = relPath();
    var library = hidePage() === 'library';
    return HIDE_FILTERS.filter(function (f) {
      return (library ? f.library : true) && (!f.rules || data.rulesActive) && !(f.notOn && f.notOn.test(path)) &&
        (!f.playlist || data.playlistAny);
    });
  }

  function activeHideFilters() {
    return hideFiltersHere().filter(function (f) { return prefs.hide[f.key]; });
  }

  // Lidarr's Redux store (from the React tree), for its own list filters. Read-only except for
  // applyLibraryHide's filter change, a plain Lidarr action.
  var lidarrStore = null;
  function getLidarrStore() {
    if (lidarrStore) return lidarrStore;
    var root = document.getElementById('root');
    var key = root && Object.keys(root).filter(function (k) { return k.indexOf('__reactContainer$') === 0; })[0];
    for (var f = key && root[key], i = 0; f && i < 40; f = f.child, i++) {
      var pr = f.memoizedProps;
      if (pr && pr.store && typeof pr.store.dispatch === 'function') return (lidarrStore = pr.store);
    }
    return null;
  }

  // Library (artist list): Lidarr positions posters and rows itself, so hiding some would leave gaps.
  // "Hide Unmonitored" switches Lidarr's own filter instead: All -> Monitored Only when it is turned
  // on or the Library is opened with it on, and back to All when it is turned off (only if it was us).
  // Another filter chosen in Lidarr's menu is left alone.
  var libraryHideState = '';
  function applyLibraryHide() {
    if (hidePage() !== 'library') { libraryHideState = ''; return; }
    var want = !!prefs.hide.unmonitored;
    var state = relPath() + '|' + want;
    if (state === libraryHideState) return;
    var store = getLidarrStore();
    var index = store && store.getState().artistIndex;
    if (!index) return;
    libraryHideState = state;
    var key = index.selectedFilterKey;
    var set = function (k) { store.dispatch({ type: 'artistIndex/setArtistFilter', payload: { selectedFilterKey: k } }); };
    if (want && key === 'all') {
      set('monitored');
      prefs.hideLibrarySet = true;
      savePrefs();
    } else if (!want && key === 'monitored' && prefs.hideLibrarySet) {
      set('all');
    }
    if (!want && prefs.hideLibrarySet) {
      prefs.hideLibrarySet = false;
      savePrefs();
    }
  }

  // ---- Pages of 100: our Albums view and Lidarr's artist list

  var PAGE_SIZE = 100;
  var albumPage = { page: 1, key: '', pick: false };
  var artistPage = { page: 1, key: '', pick: false, memo: [], info: { ids: null, pages: 1, all: [] } };

  // Lidarr's pager icons (Font Awesome): first, previous, next, last.
  var PAGER_ICONS = {
    first: 'M493.6 445c-11.2 5.3-24.5 3.6-34.1-4.4L288 297.7V416c0 12.4-7.2 23.7-18.4 29s-24.5 3.6-34.1-4.4L64 297.7V416c0 17.7-14.3 32-32 32S0 433.7 0 416V96C0 78.3 14.3 64 32 64s32 14.3 32 32v118.3L235.5 71.4c9.5-7.9 22.8-9.7 34.1-4.4S288 83.6 288 96v118.3L459.5 71.4c9.5-7.9 22.8-9.7 34.1-4.4S512 83.6 512 96v320c0 12.4-7.2 23.7-18.4 29z',
    previous: 'M459.5 440.6c9.5 7.9 22.8 9.7 34.1 4.4s18.4-16.6 18.4-29V96c0-12.4-7.2-23.7-18.4-29s-24.5-3.6-34.1 4.4L288 214.3v83.4zM256 352V96c0-12.4-7.2-23.7-18.4-29s-24.5-3.6-34.1 4.4l-192 160C4.2 237.5 0 246.5 0 256s4.2 18.5 11.5 24.6l192 160c9.5 7.9 22.8 9.7 34.1 4.4s18.4-16.6 18.4-29v-64z',
    next: 'M52.5 440.6c-9.5 7.9-22.8 9.7-34.1 4.4S0 428.4 0 416V96c0-12.4 7.2-23.7 18.4-29s24.5-3.6 34.1 4.4L224 214.3v83.4zM256 352V96c0-12.4 7.2-23.7 18.4-29s24.5-3.6 34.1 4.4l192 160c7.3 6.1 11.5 15.1 11.5 24.6s-4.2 18.5-11.5 24.6l-192 160c-9.5 7.9-22.8 9.7-34.1 4.4s-18.4-16.6-18.4-29v-64z',
    last: 'M18.4 445c11.2 5.3 24.5 3.6 34.1-4.4L224 297.7V416c0 12.4 7.2 23.7 18.4 29s24.5 3.6 34.1-4.4L448 297.7V416c0 17.7 14.3 32 32 32s32-14.3 32-32V96c0-17.7-14.3-32-32-32s-32 14.3-32 32v118.3L276.5 71.4c-9.5-7.9-22.8-9.7-34.1-4.4S224 83.6 224 96v118.3L52.5 71.4c-9.5-7.9-22.8-9.7-34.1-4.4S0 83.6 0 96v320c0 12.4 7.2 23.7 18.4 29z'
  };

  // Like Lidarr's: first, previous, "page / pages" (a click turns it into a select), next, last.
  function pagerHtml(page, pages, pick) {
    var link = function (icon, to, label) {
      var off = to < 1 || to > pages || to === page;
      return '<button type="button" class="av-pg" title="' + label + '"' + (off ? ' disabled' : ' data-av-page="' + to + '"') + '>' +
        '<svg viewBox="0 0 512 512" width="14" height="14"><path fill="currentColor" d="' + PAGER_ICONS[icon] + '"/></svg></button>';
    };
    var number = '<button type="button" class="av-pg av-pg-num" data-av-pagepick title="Go to page">' + page + ' / ' + pages + '</button>';
    if (pick) {
      var options = '';
      for (var n = 1; n <= pages; n++) options += '<option value="' + n + '"' + (n === page ? ' selected' : '') + '>' + n + '</option>';
      number = '<select class="av-pg-select" data-av-pageselect>' + options + '</select>';
    }
    return link('first', 1, 'First page') + link('previous', page - 1, 'Previous page') + number +
      link('next', page + 1, 'Next page') + link('last', pages, 'Last page');
  }

  // Lidarr's filter conditions (its createClientSideCollectionSelector), to know which artists there
  // are before one page of them is taken.
  var FILTER_TYPES = {
    contains: function (v, f) { return Array.isArray(v) ? v.indexOf(f) >= 0 : String(v).toLowerCase().indexOf(String(f).toLowerCase()) >= 0; },
    notContains: function (v, f) { return !FILTER_TYPES.contains(v, f); },
    equal: function (v, f) { return v === f; },
    notEqual: function (v, f) { return v !== f; },
    greaterThan: function (v, f) { return v > f; },
    greaterThanOrEqual: function (v, f) { return v >= f; },
    lessThan: function (v, f) { return v < f; },
    lessThanOrEqual: function (v, f) { return v <= f; },
    startsWith: function (v, f) { return String(v).toLowerCase().indexOf(String(f).toLowerCase()) === 0; },
    notStartsWith: function (v, f) { return !FILTER_TYPES.startsWith(v, f); },
    endsWith: function (v, f) { return String(v).toLowerCase().endsWith(String(f).toLowerCase()); },
    notEndsWith: function (v, f) { return !FILTER_TYPES.endsWith(v, f); }
  };

  function passesFilters(item, filters, predicates) {
    return filters.every(function (f) {
      var type = f.type || 'equal';
      var test;
      if (predicates && Object.prototype.hasOwnProperty.call(predicates, f.key)) {
        test = function (v) { return predicates[f.key](item, v, type); };
      } else if (Object.prototype.hasOwnProperty.call(item, f.key) && FILTER_TYPES[type]) {
        test = function (v) { return FILTER_TYPES[type](item[f.key], v); };
      } else {
        return false;
      }
      if (!Array.isArray(f.value)) return test(f.value);
      return type === 'notContains' || type === 'notEqual' ? f.value.every(test) : f.value.some(test);
    });
  }

  // The order of lodash's orderBy, which Lidarr sorts with (null, undefined and NaN go last).
  function sortOrder(a, b) {
    var rank = function (v) { return v === null ? 1 : v === undefined ? 2 : v !== v ? 3 : 0; };
    var r = rank(a) - rank(b);
    if (r || rank(a)) return r;
    return a > b ? 1 : a < b ? -1 : 0;
  }

  // The artists Lidarr's filter leaves, in its sort order: all of them, the number of pages, and the
  // ids of the page shown (null: there is only one). Worked out again only when something changed.
  function artistPageInfo() {
    var state = getLidarrStore().getState();
    var index = state.artistIndex;
    var items = state.artist.items;
    var custom = (state.customFilters || {}).items || [];
    var memo = [items, index, custom, artistPage.page, headerSearch.term];
    if (memo.every(function (v, i) { return v === artistPage.memo[i]; })) return artistPage.info;
    var selected = index.selectedFilterKey;
    var filter = selected && (index.filters.find(function (f) { return f.key === selected; }) ||
      custom.filter(function (f) { return f.id === selected; })[0]);
    var conditions = (filter ? filter.filters : []).filter(function (f) { return f.key !== 'avPage'; });
    var all = items.filter(function (item) { return passesFilters(item, conditions, index.filterPredicates); });
    var key = [selected, index.sortKey, index.sortDirection, headerSearch.term].join('|');
    if (artistPage.key && artistPage.key !== key) artistPage.page = 1;
    artistPage.key = key;
    var pages = Math.max(1, Math.ceil(all.length / PAGE_SIZE));
    artistPage.page = Math.min(artistPage.page, pages);
    var ids = null;
    if (pages > 1) {
      var sorts = [[index.sortKey, index.sortDirection]];
      if (index.secondarySortKey && index.secondarySortDirection &&
          (index.sortKey !== index.secondarySortKey || index.sortDirection !== index.secondarySortDirection)) {
        sorts.push([index.secondarySortKey, index.secondarySortDirection]);
      }
      var value = function (item, sort) {
        var by = (index.sortPredicates || {})[sort[0]];
        return by ? by(item, sort[1]) : item[sort[0]];
      };
      var keyed = all.map(function (item) { return { id: item.id, by: sorts.map(function (sort) { return value(item, sort); }) }; });
      keyed.sort(function (x, y) {
        for (var i = 0; i < sorts.length; i++) {
          var r = sortOrder(x.by[i], y.by[i]);
          if (r) return sorts[i][1] === 'ascending' ? r : -r;
        }
        return 0;
      });
      ids = {};
      keyed.slice((artistPage.page - 1) * PAGE_SIZE, artistPage.page * PAGE_SIZE).forEach(function (k) { ids[k.id] = true; });
    }
    artistPage.memo = [items, index, custom, artistPage.page, headerSearch.term];
    artistPage.info = { ids: ids, pages: pages, all: all };
    return artistPage.info;
  }

  // The pager under Lidarr's artist list (above its legend), and the legend's totals: Lidarr counts
  // only the artists shown, so those of every page are written into it.
  function decorateArtistPages() {
    var own = document.querySelector('.av-pager[data-av-pager="artists"]');
    var footer = isLibrary() && !isOurView() && document.querySelector('[class*="ArtistIndexFooter-footer"]');
    var info = footer && artistFilters.applied && getLidarrStore() ? artistPageInfo() : null;
    if (!info || info.pages < 2) {
      if (own) own.remove();
      return;
    }
    ensureStyle();
    if (!own) {
      own = document.createElement('div');
      own.className = 'av-pager';
      own.setAttribute('data-av-pager', 'artists');
    }
    if (own.nextSibling !== footer) footer.parentNode.insertBefore(own, footer);
    var shownAs = artistPage.page + '/' + info.pages + (artistPage.pick ? '?' : '');
    if (own.getAttribute('data-shown') !== shownAs) {
      own.setAttribute('data-shown', shownAs);
      own.innerHTML = pagerHtml(artistPage.page, info.pages, artistPage.pick);
    }
    writeArtistTotals(footer, info.all);
  }

  function writeArtistTotals(footer, all) {
    var ended = 0, monitored = 0, tracks = 0, files = 0, size = 0;
    all.forEach(function (a) {
      var st = a.statistics || {};
      if (a.status === 'ended') ended++;
      if (a.monitored) monitored++;
      tracks += st.trackCount || 0;
      files += st.trackFileCount || 0;
      size += st.sizeOnDisk || 0;
    });
    var unit = size ? Math.min(4, Math.floor(Math.log(size) / Math.log(1024))) : 0;
    var totals = [all.length, ended, all.length - ended, monitored, all.length - monitored, tracks, files,
      Math.round(size / Math.pow(1024, unit) * 10) / 10 + ' ' + ['B', 'KiB', 'MiB', 'GiB', 'TiB'][unit]];
    var cells = footer.querySelectorAll('dd');
    if (cells.length !== totals.length) return;
    totals.forEach(function (total, i) {
      // The text node itself is changed, so React can still update it.
      var text = cells[i].firstChild;
      if (text && text.nodeType === 3 && text.nodeValue !== String(total)) text.nodeValue = String(total);
    });
  }

  function goToPage(where, page) {
    var state = where === 'albums' ? albumPage : artistPage;
    state.page = page;
    state.pick = false;
    if (where === 'albums') {
      renderContent();
      var body = document.getElementById('av-body');
      if (body) body.scrollTop = 0;
      return;
    }
    var pager = document.querySelector('.av-pager[data-av-pager="artists"]');
    for (var el = pager && pager.parentNode; el; el = el.parentNode) if (el.scrollTop) el.scrollTop = 0;
    window.scrollTo(0, 0);
    applyArtistFilters();
    schedule();
  }

  document.addEventListener('click', function (e) {
    var el = e.target && e.target.closest && e.target.closest('.av-pager [data-av-page], .av-pager [data-av-pagepick]');
    if (!el) return;
    var pager = el.closest('.av-pager');
    var where = pager.getAttribute('data-av-pager');
    if (el.hasAttribute('data-av-page')) { goToPage(where, Number(el.getAttribute('data-av-page'))); return; }
    var state = where === 'albums' ? albumPage : artistPage;
    var pages = Number(el.textContent.split('/')[1]);
    pager.innerHTML = pagerHtml(state.page, pages, true);
    if (where === 'artists') { state.pick = true; pager.setAttribute('data-shown', state.page + '/' + pages + '?'); }
    pager.querySelector('select').focus();
  });

  document.addEventListener('change', function (e) {
    var sel = e.target;
    if (!sel || !sel.matches || !sel.matches('[data-av-pageselect]')) return;
    goToPage(sel.closest('.av-pager').getAttribute('data-av-pager'), Number(sel.value));
  });

  // Left without choosing: the number again.
  document.addEventListener('focusout', function (e) {
    var sel = e.target;
    if (!sel || !sel.matches || !sel.matches('[data-av-pageselect]')) return;
    setTimeout(function () {
      var pager = sel.isConnected && sel.closest('.av-pager');
      if (!pager) return;
      artistPage.pick = false;
      if (pager.getAttribute('data-av-pager') === 'albums') pager.innerHTML = pagerHtml(albumPage.page, sel.options.length);
      else schedule();
    }, 0);
  });

  // Lidarr's Update All / Update Filtered takes the artists shown: here, those of every page.
  document.addEventListener('click', function (e) {
    var btn = e.target && e.target.closest && e.target.closest('[class*="PageToolbarButton-toolbarButton"]');
    if (!btn || !isLibrary() || isOurView() || !artistFilters.applied || !/^\s*update (all|filtered)\s*$/i.test(btn.textContent)) return;
    var info = artistPageInfo();
    if (info.pages < 2) return;
    e.preventDefault();
    e.stopPropagation();
    api('POST', '/command', { name: 'RefreshArtist', artistIds: info.all.map(function (a) { return a.id; }) })
      .then(function () { toast('Updating ' + plural(info.all.length, 'artist') + '.', 'ok'); })
      .catch(function (err) { toast('Could not update the artists: ' + (err.message || err), 'error'); });
  }, true);

  // ---- Lidarr's search box filters the Library
  //
  // On the Library, what is typed into the header's search box filters the list below: our Albums
  // view (artist and title), or Lidarr's artist list (artist name), in place of the box's dropdown.
  // Enter goes on to Add New with the words; Escape clears. Lidarr empties the box when it loses the
  // focus: that is kept from it while a filter is on.

  var headerSearch = { term: '', timer: 0, releasing: false };
  var artistFilters = { original: null, applied: null, key: '', own: null };

  function plainText(s) {
    return String(s || '').normalize('NFKD').replace(/[\u0300-\u036f'’]/g, '').toLowerCase();
  }

  function searchWords(term) {
    return plainText(term).split(/\s+/).filter(Boolean);
  }

  function matchesSearch(text, words) {
    var t = plainText(text);
    return words.every(function (w) { return t.indexOf(w) >= 0; });
  }

  function headerSearchInput(el) {
    return !!(el && el.tagName === 'INPUT' && el.closest('[class*="ArtistSearchInput-wrapper"]'));
  }

  // Lidarr's artist list: conditions added to each of its filters (in memory only; the chosen filter
  // stays), for the search and for the pages.
  function applyArtistFilters() {
    var want = headerSearch.term && isLibrary() && !isOurView() ? headerSearch.term : '';
    var store = getLidarrStore();
    var state = store && store.getState();
    var index = state && state.artistIndex;
    if (!index || !index.filters) return;
    var paged = ((state.artist || {}).items || []).length > PAGE_SIZE;
    var set = function (values) { store.dispatch({ type: 'base/set', payload: Object.assign({ section: 'artistIndex' }, values) }); };
    if (!want && !paged) {
      if (!artistFilters.original) return;
      var original = artistFilters.original;
      artistFilters.original = artistFilters.applied = null;
      set({ filters: original });
      return;
    }
    var custom = (state.customFilters || {}).items || [];
    var own = custom.filter(function (f) { return f.id === index.selectedFilterKey; })[0];
    var key = [want, paged ? artistPage.page : 0, own ? own.id : ''].join('|');
    if (index.filters === artistFilters.applied && key === artistFilters.key && own === artistFilters.own) return;
    if (index.filters !== artistFilters.applied) artistFilters.original = index.filters;
    var extra = [];
    if (want) extra.push({ key: 'avSearch', value: want, type: 'equal' });
    if (paged) extra.push({ key: 'avPage', value: 'page', type: 'equal' });
    var add = function (f) { return Object.assign({}, f, { filters: f.filters.concat(extra) }); };
    var filters = artistFilters.original.map(add);
    // A filter of the user's own: stood in for under its id, found by Lidarr's lookup but not listed
    // in its Filter menu a second time.
    if (own) {
      var standIn = [add({ key: own.id, label: own.label, filters: own.filters })];
      filters.find = function (test) { return Array.prototype.find.call(this, test) || standIn.find(test); };
    }
    var predicates = Object.assign({}, index.filterPredicates, {
      avSearch: function (artist, value) { return matchesSearch(artist.artistName, searchWords(value)); },
      avPage: function (artist) {
        var ids = artistPageInfo().ids;
        return !ids || !!ids[artist.id];
      }
    });
    artistFilters.applied = filters;
    artistFilters.key = key;
    artistFilters.own = own;
    set({ filterPredicates: predicates, filters: filters });
  }

  function setHeaderSearch(term) {
    if (term === headerSearch.term) return;
    headerSearch.term = term;
    document.documentElement.classList.toggle('av-searching', !!term);
    applyArtistFilters();
    if (isOurView()) renderContent();
  }

  // Empties Lidarr's box (through its own change handler) and lets it finish a blur held back.
  function clearHeaderSearch() {
    var input = document.querySelector('[class*="ArtistSearchInput-wrapper"] input');
    setHeaderSearch('');
    if (!input || !input.value) return;
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, '');
    input.dispatchEvent(new Event('input', { bubbles: true }));
    if (document.activeElement !== input) {
      headerSearch.releasing = true;
      input.dispatchEvent(new FocusEvent('focusout', { bubbles: true }));
      headerSearch.releasing = false;
    }
  }

  // Capture on the document: before React's own listeners.
  document.addEventListener('input', function (e) {
    if (!headerSearchInput(e.target) || !isLibrary()) return;
    var term = e.target.value.trim();
    clearTimeout(headerSearch.timer);
    headerSearch.timer = setTimeout(function () { if (isLibrary()) setHeaderSearch(term); }, term ? 150 : 0);
  }, true);

  document.addEventListener('focusout', function (e) {
    if (headerSearchInput(e.target) && isLibrary() && e.target.value.trim() && !headerSearch.releasing) e.stopPropagation();
  }, true);

  document.addEventListener('keydown', function (e) {
    if (!headerSearchInput(e.target) || !isLibrary() || e.altKey || e.ctrlKey || e.metaKey) return;
    var term = e.target.value.trim();
    if (!term || ['Enter', 'Escape', 'Tab', 'ArrowUp', 'ArrowDown'].indexOf(e.key) < 0) return;
    e.stopPropagation();
    if (e.key === 'Enter') {
      e.preventDefault();
      clearHeaderSearch();
      navigate('/add/search?term=' + encodeURIComponent(term));
    } else if (e.key === 'Escape') {
      e.preventDefault();
      clearHeaderSearch();
    }
  }, true);

  // Leaving the Library ends the search.
  function decorateHeaderSearch() {
    if (!isLibrary()) {
      if (headerSearch.term) {
        clearTimeout(headerSearch.timer);
        clearHeaderSearch();
      }
    }
    applyArtistFilters();
  }

  // Selected release is the rules pick (and the server's check of downloaded files agrees).
  function onRulesPick(a) {
    var v = data.verdicts[a.id];
    var r = selectedRelease(a);
    return !!(v && v.preferredReleaseId && r && r.id === v.preferredReleaseId && !data.mismatch[a.id]);
  }

  function albumHidden(a, filters) {
    return filters.some(function (f) {
      switch (f.key) {
        case 'unmonitored': return !a.monitored;
        case 'matching': return onRulesPick(a);
        case 'auto': return managed(a);
        case 'complete': return isComplete(stats(a));
        case 'playlist': return !!data.playlistOnly[a.id];
      }
      return false;
    });
  }

  function setAttr(el, name, on) {
    if (on && !el.hasAttribute(name)) el.setAttribute(name, '');
    else if (!on && el.hasAttribute(name)) el.removeAttribute(name);
  }

  // Hides filtered album rows of Lidarr's tables; unknown albums stay visible. Returns how many are hidden.
  // hideTables: also hide a table whose rows are all hidden (artist page sections).
  // A hidden row is never selected: Wanted's Search Selected must not search what isn't shown.
  function hideRows(rows, hideTables) {
    var filters = activeHideFilters();
    var tables = [];
    var hidden = 0;
    rows.forEach(function (tr) {
      var a = filters.length ? albumOfRow(tr) : null;
      var hide = !!(a && albumHidden(a, filters));
      setAttr(tr, 'data-av-hide', hide);
      if (hide) {
        hidden++;
        var cb = tr.querySelector('td input[type="checkbox"]:not(.av-auto)');
        // Lidarr's CheckInput toggles on its label's click (clicking the input itself is undone).
        if (cb && cb.checked) (cb.closest('label') || cb).click();
      }
      var t = tr.closest('table');
      if (hideTables && t && tables.indexOf(t) < 0) tables.push(t);
    });
    tables.forEach(function (t) {
      var all = Array.prototype.slice.call(t.querySelectorAll('tbody tr')).filter(function (tr) {
        return tr.querySelector('td a[href*="/album/"]');
      });
      setAttr(t, 'data-av-hide', all.length > 0 && all.every(function (tr) { return tr.hasAttribute('data-av-hide'); }));
    });
    return hidden;
  }

  // How many albums the filters hide on this page (artist page: also those in collapsed sections).
  var hiddenCount = { albums: 0, wanted: 0 };

  function hiddenHere(page) {
    if (page !== 'artist') return hiddenCount[page] || 0;
    var filters = activeHideFilters(page);
    var fid = pathFid('artist');
    if (!filters.length || !fid || !data.albums) return 0;
    return artistAlbums(fid).filter(function (a) { return albumHidden(a, filters); }).length;
  }

  var HIDE_ICONS = {
    monitored: '<svg viewBox="0 0 384 512"><path fill="currentColor" d="M0 48C0 21.5 21.5 0 48 0h288c26.5 0 48 21.5 48 48v464L192 400 0 512z"/></svg>',
    unmonitored: '<svg viewBox="0 0 384 512"><path d="M48 40h288v420L192 366 48 460z" fill="none" stroke="currentColor" stroke-width="56" stroke-linejoin="round"/></svg>',
    matching: '<svg viewBox="0 0 576 512"><path fill="currentColor" d="M316.9 18c-5.3-11-16.5-18-28.8-18s-23.4 7-28.8 18L194.9 150.3 51.3 171.5c-12 1.8-22 10.2-25.7 21.7s-.7 24.2 7.9 32.7L137.8 329 113.2 474.7c-2 12 3 24.2 12.9 31.3s23 8 33.8 2.3l128.3-68.5 128.3 68.5c10.8 5.7 23.9 4.9 33.8-2.3s14.9-19.3 12.9-31.3L438.5 329 542.7 225.9c8.6-8.5 11.7-21.2 7.9-32.7s-13.7-19.9-25.7-21.7L381.2 150.3 316.9 18z"/></svg>',
    auto: '<svg viewBox="0 0 24 24"><rect x="1.5" y="1.5" width="21" height="21" rx="4" fill="none" stroke="currentColor" stroke-width="2.6"/>' +
      '<path fill="currentColor" d="M10.3 5.5h3.4l4.6 13h-3l-1-3h-4.6l-1 3h-3zm.2 7.6h3l-1.5-4.6z"/></svg>',
    // The Playlists sidebar icon (PL_ICONS.playlists).
    playlist: '<svg viewBox="0 0 512 512"><path fill="currentColor" d="M32 64h320v56H32zm0 112h320v56H32zm0 112h192v56H32zm416-232v260a76 76 0 1 1-56-73V56z"/></svg>',
    complete: '<svg viewBox="0 0 512 512"><path fill="currentColor" d="M256 512A256 256 0 1 0 256 0a256 256 0 1 0 0 512zM369 209L241 337c-9.4 9.4-24.6 9.4-33.9 0l-64-64c-9.4-9.4-9.4-24.6 0-33.9s24.6-9.4 33.9 0l47 47L335 175c9.4-9.4 24.6-9.4 33.9 0s9.4 24.6 0 33.9z"/></svg>'
  };

  var HIDE_COUNT_TIP = {
    artist: 'Albums of this artist hidden by these filters',
    albums: 'Albums hidden by these filters (on top of the Filter menu)',
    wanted: 'Albums on this page hidden by these filters'
  };

  // One toggle icon per filter in Lidarr's header bar, right of the search box (pages with album lists).
  function decorateHideIcons() {
    var page = hidePage();
    var box = document.querySelector('.av-hfilters');
    var wrap = page && q('ArtistSearchInput-wrapper');
    if (!wrap || !wrap.parentNode) { if (box) box.remove(); return; }
    needAlbums(); // whether release rules apply (the ★ and A icons), also on an empty page
    if (!box) {
      ensureStyle();
      box = document.createElement('div');
      box.className = 'av-hfilters';
      box.addEventListener('click', function (e) {
        var b = e.target.closest('[data-av-hidef]');
        var pg = hidePage();
        if (!b || !pg) return;
        e.preventDefault();
        var k = b.getAttribute('data-av-hidef');
        if (prefs.hide[k]) delete prefs.hide[k]; else prefs.hide[k] = true;
        savePrefs();
        if (pg === 'albums') renderContent();
        sync();
      });
    }
    if (box.previousSibling !== wrap) wrap.parentNode.insertBefore(box, wrap.nextSibling);
    applyLibraryHide();
    var on = prefs.hide;
    var shown = hideFiltersHere();
    var library = page === 'library';
    // Library: Lidarr's filter does the hiding, so no count.
    var active = library ? 0 : activeHideFilters().length;
    var hidden = active ? hiddenHere(page) : 0;
    var key = JSON.stringify([page, shown.map(function (f) { return f.key + (on[f.key] ? 1 : 0); }), active ? hidden : -1]);
    if (box.getAttribute('data-av-key') === key) return;
    box.setAttribute('data-av-key', key);
    box.innerHTML = '<span class="av-hf-label">Hide</span>' + shown.map(function (f) {
      var isOn = !!on[f.key];
      return '<button type="button" class="av-hf' + (isOn ? ' av-hf-on' : '') + '" data-av-hidef="' + f.key + '" aria-pressed="' + isOn + '"' +
        ' title="' + esc((library ? f.libraryTip : f.tip) + (isOn ? '\nOn: click to show them again.' : '\nClick to hide them.') +
        '\nApplies on every page with these icons.') + '">' + HIDE_ICONS[f.key] + '</button>';
    }).join('') + (active ? '<span class="av-hf-count" title="' + esc(HIDE_COUNT_TIP[page]) + '">' + esc(hidden + ' hidden') + '</span>' : '');
  }

  function decorateArtistPage() {
    if (!isArtistPage()) { artistPagePath = null; return; }
    var rows = albumRows();
    if (!rows.length) return;
    ensureStyle();

    // Hide Rating (cell and header) right away, without waiting for album data.
    // The early stylesheet already does this in browsers with :has(); this covers the rest.
    var starCls = cls('StarRating-starRating');
    if (starCls) rows.forEach(function (tr) {
      var cells = Array.prototype.slice.call(tr.cells).filter(notOurCell);
      var ratingIdx = cells.findIndex(function (c) { return c.querySelector('.' + starCls); });
      if (ratingIdx < 0) return;
      cells[ratingIdx].classList.add('av-hide-cell');
      var head = headRow(tr);
      var ths = head ? Array.prototype.slice.call(head.cells).filter(notOurCell) : [];
      if (ths[ratingIdx]) ths[ratingIdx].classList.add('av-hide-cell');
    });

    // Fresh data when arriving on an artist page (cached for 60s by loadAlbums).
    if (artistPagePath !== relPath()) {
      artistPagePath = relPath();
      loadAlbums().then(schedule);
      if (!data.albums) return;
    }
    if (!data.albums) return;

    var statusCls = cls('AlbumRow-status');
    var missing = false;

    rows.forEach(function (tr) {
      var link = tr.querySelector('td a[href*="/album/"]');
      var album = albumOfRow(tr);
      if (!album) { missing = true; return; }

      var cells = Array.prototype.slice.call(tr.cells).filter(notOurCell);
      var head = headRow(tr);
      var ths = head ? Array.prototype.slice.call(head.cells).filter(notOurCell) : [];

      // Release cell goes before Status (or before the last cell, the search actions).
      var idx = statusCls ? cells.findIndex(function (c) { return c.classList.contains(statusCls); }) : -1;
      if (idx < 0) idx = cells.length - 1;
      var td = tr.querySelector('td.av-artist-rel');
      if (!td) td = document.createElement('td');
      if (td.nextSibling !== cells[idx]) tr.insertBefore(td, cells[idx]);

      var v = data.verdicts[album.id];
      var cur = selectedRelease(album);
      var key = JSON.stringify([album.id, cur && cur.id, (album.releases || []).length, v || null,
        data.mismatch[album.id] || null, !!releaseBusy[album.id], releasePending[album.id]]);
      // Not while its picker is focused: replacing it would close it. Redone once it loses focus.
      var act = document.activeElement;
      var picking = act && act.tagName === 'SELECT' && td.contains(act);
      if (td.getAttribute('data-av-key') !== key && !picking) {
        var tpl = document.createElement('template');
        tpl.innerHTML = '<table><tbody><tr>' + releaseCell(album, true) + '</tr></tbody></table>';
        var fresh = tpl.content.querySelector('td');
        var cellCls = lidarrCellClass(cells);
        td.className = fresh.className + ' av-artist-rel' + (cellCls ? ' ' + cellCls : '');
        td.title = fresh.title;
        td.innerHTML = fresh.innerHTML;
        td.setAttribute('data-av-key', key);
      }

      // Download indicator in the search button, like Lidarr's search spinner; a failed
      // download (or a row without the button) gets a chip after the title.
      var sbtn = rowSearchButton(tr);
      placeDl(link.parentNode, sbtn && dlButton(sbtn, album.id) ? 0 : album.id);
      var ibtn = rowInteractiveButton(tr);
      if (ibtn) queueLock(ibtn, album.id);

      if (head && ths[idx]) {
        var th = head.querySelector('th.av-artist-relh');
        if (!th) {
          th = document.createElement('th');
          th.className = 'av-artist-relh ' + (ths[1] ? ths[1].className : '');
          th.textContent = 'Release';
        }
        if (th.nextSibling !== ths[idx]) head.insertBefore(th, ths[idx]);
      }

      // Auto Release checkbox, left of the Release cell.
      if (data.rulesActive) placeAutoCell(tr, album, td, 'av-artist-auto', head && head.querySelector('th.av-artist-relh'));
    });

    hideRows(rows, true);

    // An album we don't know yet (e.g. just added): reload, at most every 30s.
    if (missing && !data.loading && Date.now() - artistReloadAt > 30000) {
      artistReloadAt = Date.now();
      loadAlbums(true).then(schedule);
    }
  }

  // Release dropdowns outside our own view (artist page): staged like in our album list, applied
  // with the ✓ button next to them.
  document.addEventListener('change', function (e) {
    var sel = e.target;
    if (!sel || !sel.matches || !sel.matches('.av-rel-select') || sel.closest('#av-root') || sel.classList.contains('av-edit-proxy')) return;
    stageRelease(sel);
  });

  document.addEventListener('click', function (e) {
    var ok = e.target && e.target.closest && e.target.closest('[data-release-confirm]');
    if (!ok || ok.closest('#av-root')) return;
    e.preventDefault();
    var albumId = Number(ok.getAttribute('data-release-confirm'));
    if (releasePending[albumId] !== undefined && !releaseBusy[albumId]) {
      setRelease(albumId, releasePending[albumId], ok.parentNode.querySelector('.av-rel-select'));
    }
  });

  // Lidarr's Edit Album dialog (album page and artist page) has a native <select name="releases">
  // whose option values are MusicBrainz release ids; Manual Import's "Select Album Release" dialog
  // has one <select> per album, named by album id, with release ids as option values. React owns
  // that select, so we hide it and show our own release picker in its place (the same options as
  // everywhere else), which passes the choice on to Lidarr's select. A note under it explains the
  // release chosen.
  var editRelLoadAt = 0;

  function decorateEditRelease() {
    var sels = Array.prototype.slice.call(document.querySelectorAll('select[name="releases"], .av-edit-rel, [class*="Modal"] td select'))
      .filter(function (s) { return !s.closest('#av-root') && (s.name === 'releases' || /^\d+$/.test(s.name)); });
    if (!sels.length) return;
    ensureStyle();
    if (!data.albums) {
      if (!data.loading && Date.now() - editRelLoadAt > 30000) { editRelLoadAt = Date.now(); loadAlbums().then(schedule); }
      return;
    }

    // A stand-in whose select React replaced.
    Array.prototype.slice.call(document.querySelectorAll('select.av-edit-proxy')).forEach(function (p) {
      var prev = p.previousElementSibling;
      if (!prev || prev.tagName !== 'SELECT' || sels.indexOf(prev) < 0) p.remove();
    });

    sels.forEach(function (sel) {
      var opts = Array.prototype.slice.call(sel.options);
      var importing = sel.name !== 'releases'; // Manual Import: name = album id, values = release ids
      var relKey = importing ? function (r) { return String(r.id); } : function (r) { return r.foreignReleaseId; };
      var vals = opts.map(function (o) { return o.value; });
      var album = importing ? byId(Number(sel.name)) : albumByReleaseFid(vals);
      if (album && importing && !vals.every(function (x) { return album.releases.some(function (r) { return relKey(r) === x; }); })) album = null;
      var v = album && data.verdicts[album.id];
      var note = sel.parentNode.querySelector(':scope > .av-relnote');
      if (!album) {
        // Album unknown (just added): Lidarr's own select; reload once in a while.
        if (!data.loading && Date.now() - editRelLoadAt > 30000) { editRelLoadAt = Date.now(); loadAlbums(true).then(schedule); }
        if (note) note.remove();
        unproxyRelease(sel);
        return;
      }

      var byFid = {};
      album.releases.forEach(function (r) { byFid[relKey(r)] = r; });
      var proxy = proxyRelease(sel, album, byFid[sel.value], importing);
      if (!v) { if (note) note.remove(); return; }
      var failing = {};
      (v.failingReleaseIds || []).forEach(function (id) { failing[id] = true; });
      var pick = relById(album, v.preferredReleaseId);
      var noMatch = !!(pick && failing[pick.id]);

      var chosen = byFid[sel.value];
      var kind, text;
      var savedRel = selectedRelease(album);
      var target = pick, targetLabel = 'Use rules pick'; // what the note's button switches to
      if (!chosen || !pick) { kind = ''; text = ''; }
      else if (!managed(album) && savedRel && chosen.id === savedRel.id) {
        // Auto Release off: this is the user's fixed release, not a problem.
        kind = '';
        text = '📌 Fixed release (Automatically Switch Release off): the rules leave it alone.' +
          (chosen.id !== pick.id ? ' Rules pick: ' + releaseOption(album, pick) + '.' : '');
      }
      else if (importing && !managed(album) && savedRel) {
        // Manual Import of a fixed album onto another release: that one becomes the fixed release.
        kind = 'av-rel-warn';
        text = 'Not the fixed release: ' + releaseOption(album, savedRel) + '. Importing makes this the fixed release.';
        target = savedRel;
        targetLabel = 'Use fixed release';
      }
      else if (chosen.id === pick.id) {
        kind = noMatch ? 'av-rel-fallback' : 'av-rel-pick';
        text = noMatch
          ? fallbackWhy(album) + ' This is their pick.'
          : '★ This is the rules pick.';
      } else {
        kind = noMatch ? 'av-rel-fallback' : failing[chosen.id] ? 'av-rel-bad' : 'av-rel-warn';
        text = noMatch
          ? fallbackWhy(album) + ' Their pick: ' + releaseOption(album, pick) + '.'
          : failing[chosen.id]
            ? '✗ Fails Must Contain / Must Not Contain. Rules pick: ' + releaseOption(album, pick) + '.'
            : 'Passes your filters, but the rules pick: ' + releaseOption(album, pick) + '.';
        if (!importing && stats(album).have > 0 && savedRel && chosen.id === savedRel.id) {
          // Lidarr locks this dropdown while the album has files.
          var wm = wrongRelease(album);
          text += filesFit(album, savedRel, pick) && wm && wm.downloaded && !wm.canMove
            ? '\nThe rules pick lacks the songs of ' + plural(wm.unmatched, 'file') + ', so the rules don\'t switch it. Choosing it yourself ' +
              '(release dropdown on the artist page or in Albums) moves the other files; those go to Unmapped Files.'
            : filesFit(album, savedRel, pick)
            ? (sel.disabled
              ? '\nLidarr locks this dropdown while the album has files. Switch with the release dropdown on the artist page or in Albums; the files move along.'
              : '\nSame songs: the files move along.')
            : '\nThe rules pick ' + misfitText(savedRel, pick) + ', so the files can\'t move to it' +
              (sel.disabled ? '. Lidarr locks this dropdown while the album has files.' : '.');
        }
      }
      ['av-rel-bad', 'av-rel-warn', 'av-rel-pick', 'av-rel-fallback'].forEach(function (k) { proxy.classList.toggle(k, k === kind); });

      var key = JSON.stringify([kind, text, target && relKey(target), sel.disabled]);
      if (!text) { if (note) note.remove(); return; }
      if (!note) {
        note = document.createElement('div');
        sel.parentNode.appendChild(note);
      }
      if (note.getAttribute('data-av-key') === key) return;
      note.setAttribute('data-av-key', key);
      note.className = 'av-relnote ' + kind;
      note.textContent = text;
      if (chosen && target && chosen.id !== target.id && !sel.disabled) {
        var btn = document.createElement('button');
        btn.type = 'button';
        btn.textContent = targetLabel;
        btn.setAttribute('data-av-pick', relKey(target));
        note.appendChild(btn);
      }
    });
  }

  // Our picker in place of Lidarr's select (hidden, still the one React reads). chosen: the release
  // Lidarr's select is on.
  function proxyRelease(sel, album, chosen, importing) {
    var proxy = sel.nextElementSibling;
    if (!proxy || !proxy.classList.contains('av-edit-proxy')) {
      proxy = document.createElement('select');
      proxy.className = 'av-rel-select av-edit-proxy';
      sel.parentNode.insertBefore(proxy, sel.nextSibling);
    }
    sel.classList.add('av-edit-rel', 'av-lidarr-hidden');
    proxy.setAttribute('data-av-album', album.id);
    proxy.setAttribute('data-av-import', importing ? '1' : '');
    var sr = selectedRelease(album);
    var key = JSON.stringify([album.id, chosen && chosen.id, sr && sr.id, managed(album), (album.releases || []).length,
      data.verdicts[album.id] || null]);
    // Not while it is open: replacing the options would close it.
    if (proxy.getAttribute('data-av-key') !== key && document.activeElement !== proxy) {
      proxy.innerHTML = releaseOptionsHtml(album, chosen ? chosen.id : null);
      proxy.setAttribute('data-av-key', key);
    }
    if (proxy.disabled !== sel.disabled) proxy.disabled = sel.disabled;
    return proxy;
  }

  function unproxyRelease(sel) {
    var proxy = sel.nextElementSibling;
    if (proxy && proxy.classList.contains('av-edit-proxy')) proxy.remove();
    sel.classList.remove('av-edit-rel', 'av-lidarr-hidden');
  }

  // Set the React-controlled select through the native setter so React sees it.
  function setLidarrSelect(sel, value) {
    Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(sel, value);
    sel.dispatchEvent(new Event('change', { bubbles: true }));
    schedule();
  }

  document.addEventListener('change', function (e) {
    var proxy = e.target;
    if (!proxy || !proxy.matches || !proxy.matches('select.av-edit-proxy')) return;
    var sel = proxy.previousElementSibling;
    var album = byId(Number(proxy.getAttribute('data-av-album')));
    var r = album && relById(album, Number(proxy.value));
    if (!sel || !r) return;
    if (proxy.getAttribute('data-av-import')) chooseImportRelease(sel, album, r);
    else setLidarrSelect(sel, r.foreignReleaseId);
  });

  // Manual Import's Select Album Release. Lidarr's handler (the select's change) turns Auto Release
  // off on import, also for the rules pick; for that we do its steps ourselves and keep it on.
  function chooseImportRelease(sel, album, r) {
    var v = data.verdicts[album.id];
    var p = managed(album) && v && v.preferredReleaseId === r.id && reactProps(sel, function (x) {
      return hasImportActions(x) && x.importIdsByAlbum && typeof x.onModalClose === 'function';
    });
    var ids = p && p.importIdsByAlbum[album.id];
    if (!ids || !ids.length) { setLidarrSelect(sel, String(r.id)); return; }
    miUseRelease(p, album.id, r.id, ids);
    p.onModalClose(true);
  }

  // "Use rules pick".
  document.addEventListener('click', function (e) {
    var btn = e.target && e.target.closest && e.target.closest('.av-relnote button[data-av-pick]');
    if (!btn) return;
    var sel = btn.closest('.av-relnote').parentNode.querySelector('select.av-edit-rel');
    if (!sel) return;
    var proxy = sel.nextElementSibling;
    var album = proxy && proxy.getAttribute('data-av-import') && byId(Number(proxy.getAttribute('data-av-album')));
    var r = album && relById(album, Number(btn.getAttribute('data-av-pick')));
    if (r) chooseImportRelease(sel, album, r);
    else setLidarrSelect(sel, btn.getAttribute('data-av-pick'));
  });

  document.addEventListener('change', function (e) {
    if (e.target && e.target.matches && e.target.matches('select.av-edit-rel')) schedule();
  });

  // Release Rules (AlbumManager) settings: put each Score field to the right of its setting
  // (Track Count, Prefer Latin Script), and explain above the rule fields how the release is picked.
  // Lidarr renders one form group per field, so we make the form a two-column grid and pair the
  // groups. Data attributes, not classes, because React rewrites className on re-render but leaves
  // unknown attributes alone.
  // The Score fields; each belongs to the form group right before it.
  var RULE_SCORES = ['trackCountScore', 'latinScore'];

  var RULES_ORDER = [
    'Filters: releases passing Must Contain and Must Not Contain. If none, those passing Must Not Contain; if none, all (Track Count then counts as Most common).',
    'Score: Preferred terms + Track Count score + Latin score, summed over all rules for the artist.',
    'Downloaded files: releases with as many tracks as the files\' release.',
    'Latin-script title (Prefer Latin Script).',
    'Track Count (from the most specific rule: tagged before untagged).',
    'Official status, then the current release, then the earliest date.'
  ];

  function rulesInfo(form) {
    var box = form.querySelector(':scope > .av-rr-info');
    if (box) return;
    box = document.createElement('div');
    box.className = 'av-rr-info';
    box.innerHTML = '<b>How the release is picked</b> (each step only breaks ties left by the steps above)<ol>' +
      RULES_ORDER.map(function (t) { return '<li>' + esc(t) + '</li>'; }).join('') + '</ol>' +
      'The rules manage only albums with <b>Automatically Switch Release</b> on (Auto Release in the album lists). ' +
      'Choosing a release other than the rules pick turns it off.';
    // Above the rule fields (after Name, triggers and Tags): the group labelled with our first field.
    var groups = Array.prototype.slice.call(form.querySelectorAll(':scope > [class*="FormGroup-group"]'));
    var first = groups.filter(function (g) {
      var l = g.querySelector('label');
      return l && l.textContent.trim() === 'Must Contain';
    })[0] || groups[0];
    form.insertBefore(box, first || form.firstChild);
  }

  // Lidarr's help texts for these notification fields, as they apply to a rule (English UI). The
  // text node's value is changed, so React keeps its node.
  var RULE_FIELD_HELP = {
    'Notification Triggers': 'Tick On Artist Add to turn the rule on. It never sends notifications.',
    'Tags': 'Limits the rule to artists with one of these tags. Without tags it applies to all artists.'
  };

  function ruleFieldHelp(form) {
    Array.prototype.forEach.call(form.querySelectorAll(':scope > [class*="FormGroup-group"]'), function (g) {
      var label = g.querySelector('label');
      var text = label && RULE_FIELD_HELP[label.textContent.trim()];
      var help = text && g.querySelector('[class*="FormInputHelpText"]');
      if (help && help.textContent !== text) setFirstText(help, text);
    });
  }

  function decorateRulesForm() {
    RULE_SCORES.forEach(function (name) {
      var score = document.querySelector('input[name="' + name + '"]');
      if (!score) return;
      // Track Count is an EnhancedSelectInput (no name attribute), so locate groups by
      // Lidarr's FormGroup class rather than by the setting's input.
      var gScore = score.closest('[class*="FormGroup-group"]');
      var gMain = gScore && gScore.previousElementSibling;
      var form = gScore && gScore.parentElement;
      if (!gMain || !form) return;
      ensureStyle();
      if (!form.hasAttribute('data-av-rr-form')) form.setAttribute('data-av-rr-form', '');
      rulesInfo(form);
      ruleFieldHelp(form);
      if (gMain.getAttribute('data-av-rr') !== 'main') gMain.setAttribute('data-av-rr', 'main');
      if (gScore.getAttribute('data-av-rr') !== 'score') gScore.setAttribute('data-av-rr', 'score');
      var tip = 'Added to the score of matching releases. 0 = only breaks ties.';
      if (score.title !== tip) score.title = tip;
    });
  }

  // Settings → Connect: Lidarr's "More Info" links for Release Rules (AlbumManager) point to its own wiki
  // (built from the implementation name), which doesn't know the plugin. Point them at the README.
  var WIKI_RULES = 'wiki.servarr.com/lidarr/supported#releaserules';

  function decorateRulesLinks() {
    if (!REPO_URL || !/^\/settings\/connect/.test(relPath())) return;
    var href = REPO_URL + '#release-rules';
    Array.prototype.forEach.call(document.querySelectorAll('a[href*="' + WIKI_RULES + '"]'), function (a) {
      if (a.getAttribute('href') !== href) a.setAttribute('href', href);
    });
  }

  // Lidarr's Edit Album dialog: "Automatically Switch Release" is what Auto Release means here.
  function decorateAutoSwitch() {
    if (!data.rulesActive) return;
    Array.prototype.forEach.call(document.querySelectorAll('input[name="anyReleaseOk"]'), function (input) {
      var group = input.closest('[class*="FormGroup-group"]');
      var host = group && (input.closest('[class*="FormInputGroup"]') || input.parentNode);
      if (!host || host.querySelector(':scope > .av-auto-note')) return;
      ensureStyle();
      var note = document.createElement('div');
      note.className = 'av-auto-note';
      note.textContent = 'With the release rules: On = they choose this album\'s release. ' +
        'Off = the release stays fixed; Lidarr imports only that release. ' +
        'Saving a release other than the rules pick turns this off.';
      host.appendChild(note);
    });
  }

  // ---------------------------------------------------------------- staying in sync with Lidarr

  // Lidarr's own UI changes albums too (Edit Album, monitor toggles, imports, refreshes). We listen
  // to its SignalR messages and its API writes, and reload our album list (at most every 10s) when
  // they touch albums. Coming back to the tab after a minute also reloads.
  var reloadTimer = 0;
  var lastAutoReload = 0;

  // A release dropdown or one of our dialogs is in use: re-rendering now would close it.
  function uiBusy() {
    var act = document.activeElement;
    return !!((act && act.tagName === 'SELECT' && (act.closest('#av-root') || act.classList.contains('av-rel-select'))) ||
      document.querySelector('.av-modal-bg'));
  }

  function invalidate() {
    data.tracksLoadedAt = 0;
    // During the first load: load again once it ends, since its answer may predate the change.
    if (!data.albums) {
      if (data.loading) loadAlbums(true).then(schedule);
      return;
    }
    if (reloadTimer) return;
    // A big library takes a while to load: then less often (while Lidarr refreshes, changes keep coming).
    var every = Math.max(10000, 5 * (data.loadMs || 0));
    reloadTimer = setTimeout(function run() {
      if (uiBusy()) {
        reloadTimer = setTimeout(run, 5000);
        return;
      }
      reloadTimer = 0;
      lastAutoReload = Date.now();
      loadAlbums(true).then(schedule);
    }, Math.max(2000, lastAutoReload + every - Date.now()));
  }

  // Lidarr's "album updated" messages carry the album with its releases. Use them right away, so a
  // release the rules select (e.g. for a just-added artist, while Lidarr is still adding its albums)
  // shows without waiting for the next reload. Kept for a minute, so a load that was already running
  // when the message came can't bring back the old release (see loadAlbums).
  var hubAlbums = {}; // albumId -> { album, at }

  // find(id): the album in dst (data.albums: byId; a list just loaded: its own index).
  function applyHubAlbum(src, dst, find) {
    var a = find(src.id);
    if (!a) {
      // A new album: only messages built with its artist (album edited/updated) are complete enough.
      if (src.artist) dst.push(src);
      return;
    }
    a.releases = src.releases;
    if (typeof src.anyReleaseOk === 'boolean') a.anyReleaseOk = src.anyReleaseOk;
    if (typeof src.monitored === 'boolean') a.monitored = src.monitored;
    if (src.statistics) a.statistics = src.statistics;
    data.rev++;
  }

  function onHubAlbum(action, res) {
    if (action !== 'updated' || !res || !res.id || !Array.isArray(res.releases) ||
        res.releases.filter(function (r) { return r.monitored; }).length !== 1) return;
    hubAlbums[res.id] = { album: res, at: Date.now() };
    if (!data.albums) return;
    applyHubAlbum(res, data.albums, byId);
    // Refreshing an artist (or the library) sends one message per album, for as long as it runs:
    // redraw at most once a second.
    if (hubRender) return;
    hubRender = setTimeout(function () {
      hubRender = 0;
      hubRenderAt = Date.now();
      render();
      schedule();
    }, Math.max(50, hubRenderAt + 1000 - Date.now()));
  }
  var hubRender = 0, hubRenderAt = 0;

  // Called by loadAlbums with the list it got: re-apply messages that came after it started.
  function reapplyHubAlbums(albums, startedAt) {
    var now = Date.now();
    var index = null;
    function find(id) {
      if (!index) { index = {}; albums.forEach(function (a) { index[a.id] = a; }); }
      return index[id];
    }
    Object.keys(hubAlbums).forEach(function (id) {
      var u = hubAlbums[id];
      if (now - u.at > 60000) delete hubAlbums[id];
      else if (u.at >= startedAt) applyHubAlbum(u.album, albums, find);
    });
  }

  var HUB_RESOURCES = { album: true, artist: true, track: true, trackfile: true };

  function onHubMessage(e) {
    if (typeof e.data !== 'string' || e.data.indexOf('receiveMessage') < 0) return;
    e.data.split('\x1e').forEach(function (rec) {
      if (!rec) return;
      var m;
      try { m = JSON.parse(rec); } catch (x) { return; }
      if (m.type !== 1 || m.target !== 'receiveMessage' || !m.arguments) return;
      var msg = m.arguments[0] || {};
      var name = String(msg.name || '').toLowerCase();
      var res = (msg.body && msg.body.resource) || {};
      if (/^queue\b/.test(name)) queueSoon();
      if (name === 'album') onHubAlbum(msg.body && msg.body.action, msg.body && msg.body.resource);
      if (HUB_RESOURCES[name] ||
          (name === 'command' && res.status === 'completed' && /^(ApplyReleaseRules|ManualImport|DownloadedAlbumsScan)$/.test(res.name || ''))) {
        invalidate();
      }
    });
  }

  // Lidarr creates its SignalR WebSocket after the app has loaded, i.e. after this script runs.
  var hubSeenAt = Date.now();

  function hookWebSocket() {
    var Orig = window.WebSocket;
    if (!Orig || Orig.__avHooked) return;
    function Hooked(url, protocols) {
      var ws = protocols === undefined ? new Orig(url) : new Orig(url, protocols);
      try {
        if (/\/signalr\//i.test(String(url))) {
          ws.addEventListener('message', function (e) { hubSeenAt = Date.now(); onHubMessage(e); });
        }
      } catch (e) { /* ignore */ }
      return ws;
    }
    Hooked.prototype = Orig.prototype;
    ['CONNECTING', 'OPEN', 'CLOSING', 'CLOSED'].forEach(function (k) { Hooked[k] = Orig[k]; });
    Hooked.__avHooked = true;
    window.WebSocket = Hooked;
  }

  // Lidarr's API calls go through XMLHttpRequest (jQuery). Not /release: that's grabbing a search
  // result, which changes the queue (it has its own updates), not the albums.
  function hookXhr() {
    var proto = XMLHttpRequest.prototype;
    var open = proto.open, send = proto.send;
    proto.open = function (method, url) {
      if (/^GET$/i.test(method) && /\/api\/v1\/history\?/.test(String(url))) onLidarrHistoryRequest(this, String(url));
      if (/^GET$/i.test(method) && /\/api\/v1\/release\?(.*&)?albumId=/.test(String(url))) {
        var xhr = this;
        isLidarrSearch = xhr;
        xhr.addEventListener('loadend', function () { if (isLidarrSearch === xhr) isLidarrSearch = null; });
      }
      this.__avWrite = /^(POST|PUT|DELETE)$/i.test(method) &&
        /\/api\/v1\/(album|artist|trackfile|track|manualimport)\b/i.test(String(url));
      return open.apply(this, arguments);
    };
    proto.send = function () {
      if (this.__avWrite) {
        this.addEventListener('loadend', function () { if (this.status >= 200 && this.status < 300) invalidate(); });
      }
      return send.apply(this, arguments);
    };
  }

  document.addEventListener('visibilitychange', function () {
    if (document.visibilityState === 'visible' && data.albums && Date.now() - data.loadedAt > 60000) invalidate();
    if (document.visibilityState === 'visible' && Date.now() - queueLoadedAt > 15000) queueSoon();
  });

  // ---------------------------------------------------------------- notifications and dialogs

  function toast(text, kind) {
    ensureStyle();
    var host = document.getElementById('av-toasts');
    if (!host) {
      host = document.createElement('div');
      host.id = 'av-toasts';
      document.body.appendChild(host);
    }
    var t = document.createElement('div');
    t.className = 'av-toast' + (kind ? ' av-toast-' + kind : '');
    t.textContent = text;
    t.title = 'Click to dismiss';
    t.addEventListener('click', function () { t.remove(); });
    host.appendChild(t);
    setTimeout(function () { t.remove(); }, kind === 'error' || kind === 'warn' ? 15000 : 7000);
  }

  // One of our dialogs, styled like Lidarr's. o.title: text; o.body, o.foot: HTML (buttons from
  // actionButton). Escape, a click on the backdrop and the "cancel" button close it and call
  // o.onCancel(); the other buttons call o.onAction(action, dlg), any other click inside
  // o.onClick(event, dlg). Nothing closes it while dlg.busy is set. o.focus: selectors tried in order
  // for the element to focus (then the cancel button).
  function openDialog(o) {
    ensureStyle();
    var overlay = document.createElement('div');
    overlay.className = 'av-modal-bg';
    overlay.innerHTML =
      '<div class="av-modal" role="dialog" aria-modal="true">' +
        '<div class="av-modal-head"><span>' + esc(o.title) + '</span><button type="button" class="av-modal-x" data-action="cancel" aria-label="Close">×</button></div>' +
        '<div class="av-modal-body">' + o.body + '</div>' +
        '<div class="av-modal-foot">' + o.foot + '</div>' +
      '</div>';
    document.body.appendChild(overlay);
    var dlg = {
      el: overlay,
      busy: false,
      close: function () {
        overlay.remove();
        document.removeEventListener('keydown', onKey, true);
      }
    };
    function cancel() {
      if (dlg.busy) return;
      dlg.close();
      if (o.onCancel) o.onCancel();
    }
    function onKey(e) { if (e.key === 'Escape') cancel(); }
    document.addEventListener('keydown', onKey, true);
    overlay.addEventListener('click', function (e) {
      if (dlg.busy) return;
      if (e.target === overlay) { cancel(); return; }
      var b = e.target.closest && e.target.closest('[data-action]');
      if (!b) { if (o.onClick) o.onClick(e, dlg); return; }
      if (b.disabled) return;
      if (b.getAttribute('data-action') === 'cancel') cancel();
      else if (o.onAction) o.onAction(b.getAttribute('data-action'), dlg);
    });
    var focus = (o.focus || []).concat('.av-modal-foot [data-action="cancel"]')
      .map(function (s) { return overlay.querySelector(s); }).filter(Boolean)[0];
    if (focus) focus.focus();
    return dlg;
  }

  // ---------------------------------------------------------------- album lookups for Lidarr's pages

  var fidIndex = { list: null, len: 0, map: {} };

  function albumByFid(fid) {
    var list = data.albums;
    if (!list || !fid) return null;
    if (fidIndex.list !== list || fidIndex.len !== list.length) {
      fidIndex = { list: list, len: list.length, map: {} };
      list.forEach(function (a, i) { fidIndex.map[a.foreignAlbumId] = i; });
    }
    var a = list[fidIndex.map[fid]];
    return a && a.foreignAlbumId === fid ? a : null;
  }

  // The album one of these MusicBrainz release ids belongs to (Edit Album's release select).
  var relFidIndex = { list: null, len: 0, rev: -1, map: {} };

  function albumByReleaseFid(fids) {
    var list = data.albums;
    if (!list) return null;
    if (relFidIndex.list !== list || relFidIndex.len !== list.length || relFidIndex.rev !== data.rev) {
      relFidIndex = { list: list, len: list.length, rev: data.rev, map: {} };
      list.forEach(function (a, i) { (a.releases || []).forEach(function (r) { relFidIndex.map[r.foreignReleaseId] = i; }); });
    }
    for (var i = 0; i < fids.length; i++) {
      var a = list[relFidIndex.map[fids[i]]];
      if (a && (a.releases || []).some(function (r) { return r.foreignReleaseId === fids[i]; })) return a;
    }
    return null;
  }

  function fidFrom(href, kind) {
    var s = String(href || '').split('/' + kind + '/')[1];
    return s ? decodeURIComponent(s.replace(/[/?#].*$/, '')) : '';
  }

  function pathFid(kind) {
    var m = new RegExp('^/' + kind + '/([^/]+)/?$').exec(relPath());
    return m ? decodeURIComponent(m[1]) : '';
  }

  function artistAlbums(fid) {
    return (data.albums || []).filter(function (a) { return a.artist && a.artist.foreignArtistId === fid; });
  }

  // Table rows of Lidarr's pages that link to an album (artist page, Wanted). Found by that link,
  // since Lidarr ships two "TableRow-row" class variants.
  function albumRows() {
    return Array.prototype.slice.call(document.querySelectorAll('tbody tr')).filter(function (tr) {
      return notOurs(tr) && tr.querySelector('td a[href*="/album/"]');
    });
  }

  function albumOfRow(tr) {
    var link = tr && tr.querySelector('td a[href*="/album/"]');
    return link ? albumByFid(fidFrom(link.getAttribute('href'), 'album')) : null;
  }

  function wrongOf(albums) {
    return albums.filter(function (a) { return a && wrongRelease(a); });
  }

  // Load the album list for a page that needs it. After a failure again in 2s, 4s … at most 30s,
  // also when nothing on the page changes in between.
  var needLoad = { at: 0, wait: 0, timer: 0 };

  function needAlbums() {
    if (data.albums) { needLoad.wait = 0; return true; }
    if (!data.loading && Date.now() >= needLoad.at) {
      needLoad.at = Date.now() + 30000;
      loadAlbums().then(function () {
        if (!data.albums) {
          needLoad.wait = Math.min(30000, needLoad.wait ? needLoad.wait * 2 : 2000);
          needLoad.at = Date.now() + needLoad.wait;
          clearTimeout(needLoad.timer);
          needLoad.timer = setTimeout(schedule, needLoad.wait + 50);
        }
        schedule();
      });
    }
    return false;
  }

  // ---------------------------------------------------------------- wrong-release dialog

  // Shows albums on a release the rules don't pick and offers to switch them. opts.search: a search
  // is about to run (then "Search anyway" is offered); opts.onDone: run it.
  function releaseDialog(albums, opts) {
    opts = opts || {};
    ensureStyle();
    var single = albums.length === 1;
    var info = albums.map(function (a) {
      var m = wrongRelease(a);
      return { a: a, cur: relById(a, m.current), pick: relById(a, m.preferred) };
    });
    var withFiles = info.filter(function (x) { return stats(x.a).have > 0; });
    // Files that can't follow (another track count), files of which some lack their song in the pick
    // (same track count; switching by hand moves the others), and files that all move along.
    var unmap = withFiles.filter(function (x) { return x.cur && x.pick && !filesFit(x.a, x.cur, x.pick); });
    var partial = withFiles.filter(function (x) { return unmap.indexOf(x) < 0 && !wrongRelease(x.a).canMove; });
    var remap = withFiles.length - unmap.length - partial.length;

    // One album whose files don't fit the pick: offer to remove them and switch.
    if (single && unmap.length === 1 && !opts.search) {
      setRelease(info[0].a.id, info[0].pick.id, null);
      return;
    }

    // Several albums go through Apply Release Rules, which leaves those whose files can't all follow.
    var stuck = single ? unmap.length : unmap.length + partial.length;
    var nothingToDo = stuck === albums.length;

    // Titles link to the album page, where an album can be switched by hand.
    var list = info.slice(0, 8).map(function (x) {
      return '<li><a href="' + esc(urlBase + '/album/' + x.a.foreignAlbumId) + '" data-dlg-nav="/album/' + esc(x.a.foreignAlbumId) + '"><b>' +
        esc(x.a.title) + '</b></a> <span class="av-meta">— ' + esc(artistName(x.a)) + '</span><br>' +
        esc(x.cur ? releaseOption(x.a, x.cur) : '?') + ' → <span class="av-dlg-pick">★ ' + esc(x.pick ? releaseOption(x.a, x.pick) : '?') + '</span></li>';
    }).join('') + (albums.length > 8 ? '<li>… and ' + (albums.length - 8) + ' more</li>' : '');

    var who = single ? 'This album uses' : plural(albums.length, 'album') + (opts.search ? ' you are about to search for use' : ' use');
    var intro = who + ' a release your rules don\'t pick.' +
      (opts.search ? ' Lidarr matches downloads against the selected release, so the search could get the wrong edition.' : '');
    var notes = [];
    if (single && unmap.length) {
      notes.push('It can\'t be switched: the rules pick ' + misfitText(unmap[0].cur, unmap[0].pick) + ', so the files can\'t move to it.');
    } else if (single && partial.length) {
      var n = wrongRelease(partial[0].a).unmatched;
      notes.push('The rules pick lacks the songs of ' + plural(n, 'file') + ': the other files move to it, ' +
        (n === 1 ? 'that one goes' : 'those go') + ' to Unmapped Files (still on disk).');
    } else if (stuck) {
      notes.push(nothingToDo
        ? 'None of them can be switched: the rules pick has another track count or lacks some of their songs.'
        : stuck + ' of them keep their current release: the rules pick has another track count or lacks some of their songs.');
    }
    if (remap) {
      notes.push(single
        ? 'Same songs: its files move along.'
        : remap + ' with files: the files move along (same songs).');
    }

    var dlg = openDialog({
      title: 'Wrong release',
      body: '<p>' + esc(intro) + '</p><ul>' + list + '</ul>' +
        (notes.length ? '<p class="av-dlg-note">' + esc(notes.join('\n')) + '</p>' : '') +
        '<p class="av-dlg-status" hidden></p>',
      foot: actionButton('cancel', nothingToDo && !opts.search ? 'Close' : 'Cancel', 'default') +
        (opts.search ? actionButton('anyway', 'Search Anyway', nothingToDo ? 'primary' : 'default') : '') +
        (nothingToDo ? '' : actionButton('fix', 'Use Rules Pick' + (opts.search ? ' & Search' : ''), 'primary')),
      focus: ['[data-action="fix"]', '[data-action="anyway"]'],
      onClick: function (e) {
        var nav = e.target.closest && e.target.closest('[data-dlg-nav]');
        if (!nav || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
        e.preventDefault();
        dlg.close();
        navigate(nav.getAttribute('data-dlg-nav'));
      },
      onAction: function (act) {
        if (act === 'anyway') { dlg.close(); if (opts.onDone) opts.onDone(); }
        if (act === 'fix') fix();
      }
    });
    var status = dlg.el.querySelector('.av-dlg-status');

    function fix() {
      dlg.busy = true;
      dlg.el.querySelectorAll('[data-action]').forEach(function (x) { x.disabled = true; });
      status.hidden = false;
      status.className = 'av-dlg-status';
      status.textContent = 'Switching releases…';
      // One album: switch it directly and report what happened. Several: the plugin's command,
      // which leaves albums whose files can't follow alone (its message names them).
      var kind = 'ok';
      var job = single
        ? postRelease(info[0].a.id, info[0].pick.id)
          .then(function (res) { return releaseOutcome(info[0].a.id, info[0].pick.id, res); })
          .then(function (o) { kind = o.kind; return o.text; })
        : api('POST', '/command', { name: 'ApplyReleaseRules', albumIds: albums.map(function (a) { return a.id; }) })
          .then(function (r) { return r.json(); })
          .then(function (cmd) { return waitForCommand(cmd.id); })
          .then(function (cmd) { return (cmd.message || 'Release rules applied') + '.'; });
      job.then(function (msg) {
        dlg.busy = false;
        dlg.close();
        toast(msg, /kept \d+ on their current release/.test(msg) ? 'warn' : kind);
        data.tracksLoadedAt = 0;
        loadAlbums(true).then(schedule);
        if (opts.onDone) opts.onDone();
      }, function (err) {
        dlg.busy = false;
        dlg.el.querySelectorAll('[data-action]').forEach(function (x) { x.disabled = false; });
        status.className = 'av-dlg-status av-err';
        status.textContent = 'Failed: ' + (err.message || err);
      });
    }
  }

  // "Fix…" buttons and ⚠ marks we add to Lidarr's pages: data-av-fix = album ids.
  document.addEventListener('click', function (e) {
    var t = e.target && e.target.closest && e.target.closest('[data-av-fix]');
    if (!t) return;
    e.preventDefault();
    e.stopPropagation();
    var albums = wrongOf(t.getAttribute('data-av-fix').split(',').map(Number).map(byId));
    if (albums.length) releaseDialog(albums);
  });

  // ---------------------------------------------------------------- search buttons

  // Lidarr's toolbar buttons are recognised by their icon and how many buttons with the same icon come
  // before them, so this works in every UI language and if Lidarr reorders a toolbar:
  //   album page: Search Album = magnifying-glass#0, Interactive Search = user#0
  //   artist page: Search Monitored = magnifying-glass#0, Interactive Search = user#0
  //   Wanted: Search Selected = magnifying-glass#0, Search All = magnifying-glass#1
  // Search clicks are noticed in the capture phase, before React sees them.
  function isDisabledBtn(b) {
    return b.disabled || b.getAttribute('aria-disabled') === 'true' || /isDisabled/.test(b.className);
  }

  function iconOf(el) {
    var svg = el && el.querySelector('svg:not(.av-arc)');
    return svg ? svg.getAttribute('data-icon') || '' : '';
  }

  function toolbarRole(tb) {
    var bar = tb.closest('.' + cls('PageToolbar-toolbar'));
    if (!bar) return '';
    var icon = iconOf(tb);
    var all = qa('PageToolbarButton-toolbarButton', bar);
    var n = 0;
    for (var i = 0; i < all.length && all[i] !== tb; i++) if (iconOf(all[i]) === icon) n++;
    return icon + '#' + n;
  }

  // The Lidarr toolbar button a click landed on, with its role; null for anything else.
  function toolbarHit(el) {
    var tbCls = cls('PageToolbarButton-toolbarButton');
    var tb = tbCls && el.closest('.' + tbCls);
    if (!tb || !notOurs(tb) || isDisabledBtn(tb)) return null;
    return { el: tb, role: toolbarRole(tb) };
  }

  function findToolbarButton(role) {
    var bar = q('PageToolbar-toolbar');
    return bar ? qa('PageToolbarButton-toolbarButton', bar).filter(function (b) { return toolbarRole(b) === role; })[0] || null : null;
  }

  // Monitored albums below their quality profile's cutoff (Lidarr's Wanted → Cutoff Unmet).
  // complete: false when Lidarr returned only part of the list.
  function cutoffUnmet() {
    return api('GET', '/wanted/cutoff?page=1&pageSize=10000&monitored=true&includeArtist=false')
      .then(function (r) { return r.json(); })
      .then(function (j) {
        var ids = {};
        (j.records || []).forEach(function (x) { ids[x.id] = true; });
        return { ids: ids, complete: (j.records || []).length >= (j.totalRecords || 0) };
      });
  }

  // The albums a search button searches for (function, may return a promise), or null.
  function searchTarget(el) {
    var cell = el.closest('td[class*="AlbumSearchCell"]');
    if (cell) {
      var btn = el.closest('button, a');
      var album = albumOfRow(cell.closest('tr'));
      if (!btn || !cell.contains(btn) || !album) return null;
      return function () { return [album]; };
    }
    var hit = toolbarHit(el);
    if (!hit) return null;
    var path = relPath();
    if (pathFid('album') && (hit.role === 'magnifying-glass#0' || hit.role === 'user#0')) {
      return function () { var a = albumByFid(pathFid('album')); return a ? [a] : []; };
    }
    if (/^\/wanted\//.test(path) && hit.role === 'magnifying-glass#0') {
      return function () {
        return albumRows().filter(function (tr) {
          var cb = tr.querySelector('input[type="checkbox"]');
          return cb && cb.checked;
        }).map(albumOfRow).filter(Boolean);
      };
    }
    if (/^\/wanted\/missing/.test(path) && hit.role === 'magnifying-glass#1') {
      return function () {
        return (data.albums || []).filter(function (a) { return a.monitored && !isComplete(stats(a)); });
      };
    }
    if (/^\/wanted\/cutoffunmet/.test(path) && hit.role === 'magnifying-glass#1') {
      return function () {
        return cutoffUnmet().then(function (c) { return (data.albums || []).filter(function (a) { return c.ids[a.id]; }); });
      };
    }
    return null;
  }

  // What happens to wrong-release albums before a search: the plugin switches them to the rules' release
  // first (server side: SearchReleaseGuard / interactive search hook), so the search just goes ahead.
  function noteBeforeSearch(albums) {
    var bad = wrongOf(albums || []);
    if (!bad.length) return;
    // The rules switch albums with files only when every file's song is in their pick (server: filesCanMove).
    var stuck = bad.filter(function (a) {
      var m = wrongRelease(a);
      return m.downloaded && !m.canMove;
    });
    var moving = bad.filter(function (a) { return stuck.indexOf(a) < 0; });
    function names(list) {
      return list.slice(0, 3).map(function (a) { return '"' + a.title + '"'; }).join(', ') + (list.length > 3 ? ' and ' + (list.length - 3) + ' more' : '');
    }
    if (moving.length) {
      toast('Before searching, ' + names(moving) + (moving.length === 1 ? ' is' : ' are') + ' switched to the rules pick' +
        (moving.length === 1 ? ': ' + releaseOption(moving[0], relById(moving[0], wrongRelease(moving[0]).preferred)) : '') + '.', 'ok');
    }
    if (stuck.length) {
      toast(names(stuck) + (stuck.length === 1 ? ' keeps its' : ' keep their') + ' current release for this search: the files ' +
        'can\'t move to the rules pick (other track count or songs).', 'warn');
    }
    setTimeout(invalidate, 3000);
  }

  // Artist page "Search Monitored": Lidarr runs
  // one artist-wide search (just the artist name), which on Soulseek mostly finds unrelated folders.
  // Run an album search per album instead (the same search as Search Album), for the monitored albums
  // that need something: missing tracks or files below the quality cutoff (Lidarr doesn't upgrade past
  // the cutoff), and not already in the download queue. Lidarr's own search stays available as the
  // "Search Artist" button next to it.
  var bypassArtistSearch = false;

  document.addEventListener('click', function (e) {
    if (bypassArtistSearch || !e.target || !e.target.closest || !data.albums || !pathFid('artist')) return;
    var hit = toolbarHit(e.target);
    if (!hit || hit.role !== 'magnifying-glass#0') return;
    var monitored = artistAlbums(pathFid('artist')).filter(function (a) { return a.monitored; });
    if (!monitored.length) return; // let Lidarr say there's nothing to search
    e.preventDefault();
    e.stopPropagation();
    if (e.stopImmediatePropagation) e.stopImmediatePropagation();
    cutoffUnmet().catch(function () { return null; }).then(function (cut) {
      // Without the cutoff list, complete albums are searched too (as Lidarr would).
      var need = monitored.filter(function (a) { return !isComplete(stats(a)) || !cut || !cut.complete || cut.ids[a.id]; });
      var albums = need.filter(function (a) { return !data.queue[a.id]; });
      var done = monitored.length - need.length, queued = need.length - albums.length;
      var skipped = [done ? plural(done, 'album') + ' complete (all files meet the quality cutoff)' : '', queued ? plural(queued, 'album') + ' already in the download queue' : '']
        .filter(Boolean).join(' and ');
      if (!albums.length) {
        toast('Nothing to search: ' + skipped + '.', 'warn');
        return;
      }
      noteBeforeSearch(albums);
      return api('POST', '/command', { name: 'AlbumSearch', albumIds: albums.map(function (a) { return a.id; }) })
        .then(function () {
          toast('Searching ' + plural(albums.length, 'album') + ', one album search each.' + (skipped ? ' Skipped ' + skipped + '.' : '') +
            ' Progress: System → Tasks.', 'ok');
        });
    }).catch(function (err) { toast('Could not start the search: ' + (err.message || err), 'error'); });
  }, true);

  // Artist page "Interactive Search": Lidarr's
  // artist-wide interactive search also queries just the artist name. Offer the artist's albums
  // instead; each opens that album's own Interactive Search. The artist-wide search stays available
  // from the dialog.
  var bypassArtistInteractive = false;
  var openInteractive = null; // { fid, at }: open this album's Interactive Search once its page is there

  document.addEventListener('click', function (e) {
    if (bypassArtistInteractive || !e.target || !e.target.closest || !data.albums || !pathFid('artist')) return;
    var hit = toolbarHit(e.target);
    if (!hit || hit.role !== 'user#0') return;
    var albums = artistAlbums(pathFid('artist'));
    if (!albums.length) return;
    e.preventDefault();
    e.stopPropagation();
    if (e.stopImmediatePropagation) e.stopImmediatePropagation();
    interactivePicker(albums, hit.el);
  }, true);

  function interactivePicker(albums, button) {
    // Monitored albums that need something first, then the other monitored ones, then unmonitored;
    // newest first within each group.
    function group(a) { return !a.monitored ? 2 : isComplete(stats(a)) ? 1 : 0; }
    var list = albums.slice().sort(function (x, y) {
      return group(x) - group(y) || (releaseTime(y) || 0) - (releaseTime(x) || 0);
    });
    var rows = list.map(function (a) {
      var st = stats(a);
      var t = releaseTime(a);
      var meta = [t !== null ? new Date(t).getUTCFullYear() : '', a.albumType, st.have + ' / ' + st.total + ' tracks', a.monitored ? '' : 'unmonitored']
        .filter(Boolean).join(' · ');
      // In the download queue: not searched again (as its own Search and Interactive Search buttons).
      var queued = isActiveDl(dlState(a.id));
      return '<li class="av-pick-row"><div class="av-pick-main"><b>' + esc(a.title) + '</b> ' + dlChip(a.id).replace(' data-av-queue', '') +
        '<div class="av-meta">' + esc(meta) + '</div></div>' +
        '<button type="button" class="av-abtn ' + cls('Button-button') + ' ' + cls('Button-default') + '" data-pick-album="' + esc(a.foreignAlbumId) + '"' +
        (queued ? ' disabled title="' + esc(QUEUE_LOCK_TIP) + '"' : '') + '>Search</button></li>';
    }).join('');
    openDialog({
      title: 'Interactive Search: which album?',
      body: '<p class="av-dlg-note">Lidarr\'s artist-wide search looks only for the artist name, which on Soulseek mostly finds ' +
          'unrelated folders. Choose an album to search for it.</p>' +
        '<ul class="av-pick-list">' + rows + '</ul>',
      foot: actionButton('cancel', 'Cancel', 'default') + actionButton('artist', 'Whole Artist (artist name only)', 'default'),
      focus: ['[data-pick-album]:not([disabled])'],
      onClick: function (e, dlg) {
        var pick = e.target.closest && e.target.closest('[data-pick-album]');
        if (!pick || pick.disabled) return;
        dlg.close();
        openInteractive = { fid: pick.getAttribute('data-pick-album'), at: Date.now() };
        navigate('/album/' + openInteractive.fid);
      },
      onAction: function (act, dlg) {
        dlg.close();
        if (act === 'artist' && button && document.contains(button)) {
          bypassArtistInteractive = true;
          try { button.click(); } finally { bypassArtistInteractive = false; }
        }
      }
    });
  }

  // Artist page: Lidarr's own search (the artist's name only), beside Search Monitored.
  function decorateArtistSearch() {
    var ours = document.querySelector('.av-artist-search');
    var theirs = pathFid('artist') ? findToolbarButton('magnifying-glass#0') : null;
    if (!theirs || !notOurs(theirs)) {
      if (ours) ours.remove();
      return;
    }
    if (!ours) {
      ensureStyle();
      ours = theirs.cloneNode(true);
      ours.classList.add('av-artist-search');
      // Copied while Lidarr's was greyed out (page still loading): never greyed out itself, the click
      // looks at Lidarr's.
      ours.removeAttribute('disabled');
      Array.prototype.slice.call(ours.classList).forEach(function (c) { if (/isDisabled/.test(c)) ours.classList.remove(c); });
      var svg = ours.querySelector('svg');
      if (svg) svg.classList.remove('fa-spin');
      setFirstText(ours, 'Search Artist');
      ours.title = 'Lidarr\'s own search: the artist\'s name only';
      ours.addEventListener('click', function (e) {
        e.preventDefault();
        var btn = findToolbarButton('magnifying-glass#0');
        if (!btn || isDisabledBtn(btn)) return;
        bypassArtistSearch = true;
        try { btn.click(); } finally { bypassArtistSearch = false; }
      });
    }
    if (ours.previousSibling !== theirs) theirs.parentNode.insertBefore(ours, theirs.nextSibling);
  }

  // After picking an album: open its Interactive Search once the album page's toolbar is there.
  function openPendingInteractive() {
    if (!openInteractive) return;
    if (Date.now() - openInteractive.at > 15000) { openInteractive = null; return; }
    if (pathFid('album') !== openInteractive.fid) return;
    var a = albumByFid(openInteractive.fid);
    if (a && isActiveDl(dlState(a.id))) { openInteractive = null; return; } // in the queue: not searched
    var btn = findToolbarButton('user#0');
    if (!btn || isDisabledBtn(btn)) return;
    openInteractive = null;
    btn.click();
  }

  // Wanted's "Search All" first asks for confirmation: say what happens once the user confirms.
  var pendingSearchAll = null; // { target, at }

  document.addEventListener('click', function (e) {
    if (!e.target || !e.target.closest) return;
    if (!data.albums || !data.rulesActive) return;
    var target = searchTarget(e.target);
    if (!target) return;
    var hit = toolbarHit(e.target);
    if (hit && /^\/wanted\//.test(relPath()) && hit.role === 'magnifying-glass#1') {
      pendingSearchAll = { target: target, at: Date.now() };
      return;
    }
    Promise.resolve(target()).then(noteBeforeSearch, function () {});
  }, true);

  // The confirmation's last footer button is "Search"; anything else (Cancel, close) drops it.
  document.addEventListener('click', function (e) {
    if (!pendingSearchAll || !e.target || !e.target.closest) return;
    var footerCls = cls('ModalFooter-modalFooter');
    var footer = footerCls && e.target.closest('.' + footerCls);
    var btn = e.target.closest('button');
    if (!footer || !btn) return;
    var p = pendingSearchAll;
    pendingSearchAll = null;
    var buttons = footer.querySelectorAll('button');
    if (btn !== buttons[buttons.length - 1] || Date.now() - p.at > 120000) return;
    Promise.resolve(p.target()).then(noteBeforeSearch, function () {});
  }, true);

  // ---------------------------------------------------------------- headers, Wanted, artist index

  // The row of labels in an album/artist page header. Its container has no class of its own in
  // current Lidarr builds, so go by the labels' class.
  function labelBox(prefix) {
    var c = cls(prefix + '-detailsLabel');
    if (!c) return null;
    var label = Array.prototype.slice.call(document.querySelectorAll('.' + c)).filter(function (l) {
      return notOurs(l) && !l.classList.contains('av-hdr');
    })[0];
    return label ? label.parentElement : null;
  }

  function headerSlot(box, slot) {
    return box.querySelector(':scope > .av-hdr[data-av-slot="' + (slot || 'rel') + '"]');
  }

  function dropHeaderLabel(box, slot) {
    var el = headerSlot(box, slot);
    if (el) el.remove();
  }

  function headerLabel(box, prefix, kind, key, tip, html, slot) {
    var el = headerSlot(box, slot);
    if (el && el.getAttribute('data-av-key') === key) return;
    ensureStyle();
    if (!el) {
      el = document.createElement('span');
      el.setAttribute('data-av-slot', slot || 'rel');
      // The release label comes first, the download label after it.
      var dl = slot === 'dl' ? null : headerSlot(box, 'dl');
      box.insertBefore(el, dl);
    }
    el.className = ['av-hdr', slot && slot !== 'rel' ? 'av-hdr-' + slot : '', cls('Label-label'), cls('Label-large'), cls('Label-' + kind), cls(prefix + '-detailsLabel')].filter(Boolean).join(' ');
    el.setAttribute('data-av-key', key);
    el.setAttribute('data-av-kind', kind);
    el.title = tip;
    el.innerHTML = html;
  }

  // Album page: the selected release and whether it's the rules pick, next to Lidarr's labels.
  function decorateAlbumHeader() {
    var fid = pathFid('album');
    var box = fid && labelBox('AlbumDetails');
    if (!box) return;
    if (!needAlbums()) return;
    var a = albumByFid(fid);
    albumDlLabel(box, a);
    var v = a && data.verdicts[a.id];
    var r = a && selectedRelease(a);
    if (!v || !r) {
      dropHeaderLabel(box, 'rel');
      return;
    }
    var w = wrongRelease(a);
    var fixed = !managed(a);
    var rulesPick = relById(a, v.preferredReleaseId);
    var onPick = rulesPick && rulesPick.id === r.id;
    var fallback = !w && !fixed && (v.failingReleaseIds || []).indexOf(r.id) >= 0;
    var kind = w ? 'warning' : fallback || fixed ? 'default' : 'success';
    var state = w ? '⚠ Not the rules pick' : fixed ? '📌 Fixed release' : fallback ? '★ Fallback pick' : '★ Rules pick';
    var tip = w ? mismatchText(a)
      : (fixed ? 'Auto Release is off: the release stays fixed. The rules leave it alone, and Lidarr imports only this release.' +
          (rulesPick && !onPick ? ' Rules pick: ' + releaseOption(a, rulesPick) + '.' : onPick ? ' It is also the rules pick.' : '')
        : fallback ? fallbackWhy(a)
        : 'This is the rules pick.') + '\n\n' + releaseTooltip(a, r);
    var html = '<span>Release: ' + esc(releaseText(r) || r.title) + '</span><span>' + esc(state) + '</span>' +
      (w ? '<button type="button" data-av-fix="' + a.id + '">Use rules pick…</button>'
        : fixed ? '<button type="button" data-av-manage="' + a.id + '" title="Turn Auto Release on: the release rules manage this album' +
          (rulesPick && !onPick ? ' and switch it to their pick if the files can move along' : '') + '.">Let the rules manage it</button>' : '');
    headerLabel(box, 'AlbumDetails', kind, JSON.stringify([a.id, r.id, kind, tip, !!autoBusy[a.id]]), tip, html);
  }

  // Artist page: how many of the artist's albums are on the wrong release.
  function decorateArtistHeader() {
    var fid = pathFid('artist');
    var box = fid && labelBox('ArtistDetails');
    if (!box) return;
    if (!needAlbums()) return;
    var albums = artistAlbums(fid);
    artistDlLabel(box, albums);
    var checked = albums.filter(function (a) { return data.verdicts[a.id]; });
    if (!checked.length) {
      dropHeaderLabel(box, 'rel');
      return;
    }
    var bad = wrongOf(albums);
    var kind = bad.length ? 'warning' : 'success';
    var tip = bad.length
      ? 'Not on the rules pick:\n' + bad.slice(0, 15).map(function (a) {
        return '• ' + a.title + (stats(a).have ? ' (downloaded)' : '');
      }).join('\n') + (bad.length > 15 ? '\n… and ' + (bad.length - 15) + ' more' : '')
      : plural(checked.length, 'album') + ' checked against your release rules.';
    var html = bad.length
      ? '<span>⚠ ' + esc(plural(bad.length, 'album')) + ' on the wrong release</span><button type="button" data-av-fix="' +
        bad.map(function (a) { return a.id; }).join(',') + '">Fix…</button>'
      : '<span>★ All releases match your release rules</span>';
    headerLabel(box, 'ArtistDetails', kind, JSON.stringify([kind, tip]), tip, html);
  }

  // Album page: "Downloading 45%" / "Import failed" … while the album is in the download queue.
  function albumDlLabel(box, a) {
    var st = a && dlState(a.id);
    if (!st) { dropHeaderLabel(box, 'dl'); return; }
    var d = st.main;
    var kind = d.kind === 'failed' ? 'danger' : d.kind === 'importFailed' || d.warn ? 'warning' : d.kind === 'queued' ? 'default' : 'info';
    var text = dlText(d) +
      (d.kind === 'downloading' && timeLeft(d.item.timeleft) ? ' · ' + timeLeft(d.item.timeleft) + ' left' : '') + (d.warn ? ' ⚠' : '');
    var tip = dlTip(st);
    headerLabel(box, 'AlbumDetails', kind, JSON.stringify(['dl', kind, text, tip]), tip,
      '<span data-av-queue>' + dlIcon(d.kind) + ' ' + esc(text) + '</span>', 'dl');
    headerSlot(box, 'dl').setAttribute('data-av-queue', '');
  }

  // Artist page: how many of the artist's albums are in the download queue.
  function artistDlLabel(box, albums) {
    var states = albums.map(function (a) { var st = dlState(a.id); return st && { a: a, st: st }; }).filter(Boolean);
    if (!states.length) { dropHeaderLabel(box, 'dl'); return; }
    var bad = states.filter(function (x) { return dlFailed(x.st.main.kind); });
    var kind = bad.length ? 'warning' : 'info';
    var text = plural(states.length, 'album') + ' in the download queue' + (bad.length ? ' · ⚠ ' + bad.length + ' failed' : '');
    var tip = states.map(function (x) { return '• ' + x.a.title + ': ' + dlText(x.st.main); }).join('\n') + '\n\nClick to open Activity → Queue.';
    headerLabel(box, 'ArtistDetails', kind, JSON.stringify(['dl', kind, text, tip]), tip, '<span>' + ARC + ' ' + esc(text) + '</span>', 'dl');
    headerSlot(box, 'dl').setAttribute('data-av-queue', '');
  }

  // Album page track list: Lidarr's queue items are per album, so its track Status shows "missing"
  // while the album downloads. Missing tracks of a queued album get the download icon instead.
  function decorateAlbumTracks() {
    var fid = pathFid('album');
    var statusCls = fid && cls('TrackRow-status');
    if (!statusCls) return;
    var cells = Array.prototype.slice.call(document.querySelectorAll('td.' + statusCls)).filter(notOurs);
    if (!cells.length || !needAlbums()) return;
    ensureStyle();
    var a = albumByFid(fid);
    cells.forEach(function (td) {
      var box = td.firstElementChild && td.firstElementChild.tagName === 'DIV' ? td.firstElementChild : td;
      // The "missing" marker: an icon in a titled span (a downloaded track shows its quality label).
      var missing = Array.prototype.slice.call(box.children).filter(function (c) {
        return c.tagName === 'SPAN' && !c.classList.contains('av-dl-ext') && c.title && c.querySelector('svg');
      })[0];
      placeDl(box, missing && a ? a.id : 0, missing, true);
    });
  }

  // Album page toolbar: "Search Album" (the first button) is where Lidarr shows its search spinner;
  // "Interactive Search" doesn't search while the album is in the download queue (queueLock).
  function decorateAlbumToolbar() {
    var fid = pathFid('album');
    var section = fid && q('PageToolbarSection-left');
    var c = section && cls('PageToolbarButton-toolbarButton');
    if (!c) return;
    var btn = findToolbarButton('magnifying-glass#0') || section.querySelector('button.' + c);
    if (btn && !(btn.hasAttribute('data-av-dlbtn') || btn.querySelector(':scope > svg[data-icon="magnifying-glass"], :scope > svg.fa-spin'))) btn = null;
    var ibtn = findToolbarButton('user#0');
    if ((!btn && !ibtn) || !needAlbums()) return;
    var a = albumByFid(fid);
    if (btn) dlButton(btn, a && a.id, true);
    if (ibtn) queueLock(ibtn, a && a.id);
  }

  // ---------------------------------------------------------------- album page Manual Import

  // Lidarr has Manual Import on the artist page only (its dialog can't be built from outside React).
  // The album page gets a "Manual Import" button after History: it goes to the artist page and opens
  // Lidarr's own dialog there, pointed at the album's folder instead of the artist's, and comes back
  // to the album page when the dialog closes.
  var albumImport = null; // { artistFid, folder, back, at, inst }

  function decorateAlbumImportButton() {
    var fid = pathFid('album');
    var section = fid && q('PageToolbarSection-left');
    var c = section && cls('PageToolbarButton-toolbarButton');
    if (!c || section.querySelector('.av-mi-btn')) return;
    var mine = Array.prototype.slice.call(section.querySelectorAll('.' + c)).filter(notOurs);
    // After History (clock icon); the icon is Interactive Search's, which Lidarr's Manual Import uses.
    var hist = mine.filter(function (b) { return /^(clock-rotate-left|history)$/.test(iconOf(b)); })[0];
    var user = findToolbarButton('user#0');
    if (!hist || !user) return;
    var b = hist.cloneNode(true);
    b.classList.add('av-mi-btn');
    b.removeAttribute('disabled');
    b.removeAttribute('aria-disabled');
    b.className = b.className.replace(/\S*isDisabled\S*/g, '').trim();
    b.title = "Manual Import of this album's folder";
    var icon = b.querySelector('svg');
    var uicon = user.querySelector('svg:not(.av-arc)');
    if (icon && uicon) icon.replaceWith(uicon.cloneNode(true));
    var labelCls = cls('PageToolbarButton-label');
    var label = labelCls && b.querySelector('.' + labelCls);
    if (label) label.textContent = 'Manual Import';
    b.addEventListener('click', function (e) {
      e.preventDefault();
      e.stopPropagation();
      startAlbumImport(fid);
    }, true);
    hist.parentNode.insertBefore(b, hist.nextSibling);
  }

  // The album's folder: where its files are, else the artist folder's subfolder named like the album
  // (files gone from Lidarr but still on disk), else the artist folder.
  function albumFolder(album) {
    var artistPath = (album.artist && album.artist.path || '').replace(/[\\/]+$/, '');
    var dir = function (p) { return p.replace(/[\\/][^\\/]*$/, ''); };
    return api('GET', '/trackfile?albumId=' + album.id).then(function (r) { return r.json(); }).then(function (files) {
      var dirs = {};
      (files || []).forEach(function (f) { if (f.path) dirs[dir(f.path)] = (dirs[dir(f.path)] || 0) + 1; });
      var best = Object.keys(dirs).sort(function (x, y) { return dirs[y] - dirs[x]; })[0];
      if (best) return best;
      if (!artistPath) return '';
      return api('GET', '/filesystem?path=' + encodeURIComponent(artistPath + '/') + '&includeFiles=false')
        .then(function (r) { return r.json(); })
        .then(function (fs) {
          var norm = function (s) { return (s || '').toLowerCase().replace(/[^a-z0-9]+/g, ''); };
          var t = norm(album.title);
          var hit = (fs.directories || []).filter(function (d) { return t && norm(d.name).indexOf(t) >= 0; })
            .sort(function (x, y) { return x.name.length - y.name.length; })[0];
          return hit ? hit.path.replace(/[\\/]+$/, '') : artistPath;
        }, function () { return artistPath; });
    });
  }

  function startAlbumImport(fid) {
    var a = albumByFid(fid);
    if (!a) { toast('Album not loaded yet, try again in a moment.', 'error'); return; }
    api('GET', '/album/' + a.id).then(function (r) { return r.json(); }).then(function (album) {
      var artistFid = album.artist && album.artist.foreignArtistId;
      if (!artistFid) throw new Error('no artist');
      return albumFolder(album).then(function (folder) {
        if (!folder) throw new Error('no folder');
        albumImport = { artistFid: artistFid, folder: folder, back: '/album/' + fid, at: Date.now() };
        navigate('/artist/' + artistFid);
      });
    }).catch(function (e) { toast('Manual Import: ' + (e && e.message || e), 'error'); });
  }

  // On the artist page: find Lidarr's ArtistDetails component, have its render give the Manual Import
  // dialog the album folder, and open it. Its own render is put back when the dialog closes.
  function openPendingAlbumImport() {
    var p = albumImport;
    if (!p || p.inst) return;
    if (Date.now() - p.at > 15000) { albumImport = null; return; }
    if (pathFid('artist') !== p.artistFid) return;
    var el = q('PageToolbar-toolbar');
    var inst = el && reactInstance(el, function (s) { return typeof s.onInteractiveImportPress === 'function'; });
    if (!inst) return;
    var orig = inst.render;
    p.inst = inst;
    var close = function () {
      if (albumImport !== p) return;
      albumImport = null;
      delete inst.render; // back to the class's own render
      if (pathFid('artist') === p.artistFid) navigate(p.back);
    };
    inst.render = function () {
      return mapImportModal(orig.call(this), function (props) {
        var onClose = props.onModalClose;
        return Object.assign({}, props, {
          folder: p.folder,
          onModalClose: function () { var r = onClose && onClose.apply(this, arguments); close(); return r; }
        });
      });
    };
    inst.onInteractiveImportPress();
  }

  // The React class component instance that rendered a DOM node, found by test(instance).
  function reactInstance(el, test) {
    var key = Object.keys(el).filter(function (k) {
      return k.indexOf('__reactFiber$') === 0 || k.indexOf('__reactInternalInstance$') === 0;
    })[0];
    for (var f = key && el[key], i = 0; f && i < 60; f = f.return, i++) {
      var s = f.stateNode;
      if (s && typeof s === 'object' && !(s instanceof Node) && test(s)) return s;
    }
    return null;
  }

  // Copy of a React element tree with the Manual Import modal's props changed (the element whose
  // props have showFilterExistingFiles and folder); everything else is reused as it is.
  function mapImportModal(node, change) {
    if (Array.isArray(node)) {
      var changed = false;
      var out = node.map(function (n) { var m = mapImportModal(n, change); if (m !== n) changed = true; return m; });
      return changed ? out : node;
    }
    if (!node || typeof node !== 'object' || !node.props) return node;
    var props = node.props;
    if ('showFilterExistingFiles' in props && 'folder' in props) return Object.assign({}, node, { props: change(props) });
    if (props.children === undefined) return node;
    var kids = mapImportModal(props.children, change);
    return kids === props.children ? node : Object.assign({}, node, { props: Object.assign({}, props, { children: kids }) });
  }

  // ---------------------------------------------------------------- Activity → History by album

  // By default (and after "Show Albums" in the History toolbar) Lidarr's table (one row per track) is
  // hidden and ours lists one row per album and event (the plugin's history-albums endpoint groups
  // and pages them: see HistoryAlbumsService). Rows open to show their tracks. Lidarr's filter and
  // sort direction carry over: its own history requests are watched (hookXhr), and each one (filter,
  // sort, Refresh, new events) reloads ours. The pager is built like Lidarr's, with its icons, plus
  // the albums per page (also set by a change of Lidarr's own page size, in its Options).
  var hist = { query: '', pageSize: prefs.historyPageSize, lidarrPageSize: 0, page: 1, data: null, loading: false, startedQ: '', startedAt: 0,
    seq: 0, error: '', open: {}, icons: {}, lidarrTypes: null, pagerIcons: {}, pageSelect: false, timer: 0 };
  var HIST_PAGE_SIZES = [20, 50, 100, 250];

  // Lidarr's own event wording (HistoryEventTypeCell).
  var HIST_TITLES = {
    grabbed: 'Album grabbed from indexer and sent to download client',
    downloadFailed: 'Album download failed',
    trackFileImported: 'Track downloaded successfully and picked up from download client',
    downloadImported: 'Download completed and successfully imported',
    albumImportIncomplete: 'Download completed but not all tracks imported',
    trackFileDeleted: 'Track file deleted',
    trackFileRenamed: 'Track file renamed',
    trackFileRetagged: 'Track file tags updated',
    downloadIgnored: 'Album download ignored',
    artistFolderImported: 'Artist folder imported'
  };

  // Until Lidarr's own row shows the icon for an event (then that one is used: see harvestHistIcons).
  var HIST_ICONS = (function () {
    var dl = '<path d="M12 3v11M7 10l5 5 5-5M4 17v3h16v-3" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"/>';
    var cloud = '<path d="M7 18a5 5 0 0 1-.6-10A6.5 6.5 0 0 1 19 9.5a4.3 4.3 0 0 1-1 8.5z" fill="currentColor"/>' +
      '<path d="M12 9.5v6M9.5 13l2.5 2.6 2.5-2.6" fill="none" stroke="var(--pageBackground,#202020)" stroke-width="2" stroke-linecap="round"/>';
    var svg = function (body, color) {
      return '<svg viewBox="0 0 24 24" width="14" height="14"' + (color ? ' style="color:' + color + '"' : '') + '>' + body + '</svg>';
    };
    return {
      grabbed: svg(cloud),
      downloadFailed: svg(cloud, 'var(--dangerColor,#f05050)'),
      trackFileImported: svg(dl),
      downloadImported: svg(dl),
      albumImportIncomplete: svg(dl, 'var(--warningColor,#ffa500)'),
      trackFileDeleted: svg('<path fill="currentColor" d="M8.5 2h7l1 2.5H21v3H3v-3h4.5zM4.5 9h15l-1.3 12.2a2 2 0 0 1-2 1.8H7.8a2 2 0 0 1-2-1.8z"/>'),
      trackFileRenamed: svg('<path fill="currentColor" d="M5 2h9l5 5v15H5zm8 1.5V8h4.5z"/>'),
      trackFileRetagged: svg('<path fill="currentColor" d="M2 3v8l10.5 10.5 9-9L11 2H3zm4.5 2.5a2 2 0 1 1 0 4 2 2 0 0 1 0-4z"/>'),
      downloadIgnored: svg('<circle cx="12" cy="12" r="9" fill="none" stroke="currentColor" stroke-width="2.6"/><path d="M8 8l8 8M16 8l-8 8" stroke="currentColor" stroke-width="2.6"/>')
    };
  })();

  // Lidarr's request for its history table: keep its filter and sort; a new filter starts at page 1.
  function onLidarrHistoryRequest(xhr, url) {
    var u;
    try { u = new URL(url, location.href); } catch (e) { return; }
    if (!/\/api\/v1\/history$/.test(u.pathname) || u.searchParams.has('albumId') || u.searchParams.has('artistId')) return;
    var lidarrPage = Number(u.searchParams.get('page')) || 1;
    var lidarrSize = Number(u.searchParams.get('pageSize')) || 0;
    if (hist.lidarrPageSize && lidarrSize && lidarrSize !== hist.lidarrPageSize) histPageSize(lidarrSize);
    hist.lidarrPageSize = lidarrSize || hist.lidarrPageSize;
    ['page', 'pageSize', 'includeArtist', 'includeAlbum', 'includeTrack'].forEach(function (k) { u.searchParams.delete(k); });
    var query = u.searchParams.toString();
    if (query !== hist.query) { hist.query = query; hist.page = 1; }
    // Its answer: which event each of its rows shows, to borrow their icons (harvestHistIcons).
    xhr.addEventListener('load', function () {
      try { if (lidarrPage === 1) hist.lidarrTypes = (JSON.parse(xhr.responseText).records || []).map(function (r) { return r.eventType; }); } catch (e) { /* ignore */ }
    });
    if (prefs.historyTracks) return;
    var at = Date.now();
    clearTimeout(hist.timer);
    hist.timer = setTimeout(function () { loadHist(at); }, 300);
  }

  // since: not when the same request started after that time (the page opened, then Lidarr's own
  // request came).
  function loadHist(since) {
    var params = new URLSearchParams(hist.query);
    var q = 'page=' + hist.page + '&pageSize=' + hist.pageSize + '&sortDirection=' + (params.get('sortDirection') || 'descending') +
      (params.get('eventType') ? '&eventType=' + encodeURIComponent(params.get('eventType')) : '');
    if (since && hist.startedQ === q && hist.startedAt >= since) return;
    var seq = ++hist.seq;
    hist.loading = true;
    hist.startedQ = q;
    hist.startedAt = Date.now();
    renderHist();
    pluginApi('history-albums?' + q)
      .then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (j) {
        if (seq !== hist.seq) return;
        hist.data = j;
        hist.page = j.page;
        hist.error = '';
      }, function (e) {
        if (seq === hist.seq) hist.error = e.message || String(e);
      })
      .then(function () {
        if (seq !== hist.seq) return;
        hist.loading = false;
        renderHist();
      });
  }

  // Lidarr's icons, from its (hidden) first page: its rows in the order of its answer.
  function harvestHistIcons(container) {
    var types = hist.lidarrTypes;
    if (!container || !types) return;
    var rows = container.querySelectorAll('tbody > tr');
    var added = false;
    for (var i = 0; i < rows.length && i < types.length; i++) {
      var td = rows[i].cells[0], svg = td && td.querySelector('svg');
      if (svg && td.title && !hist.icons[types[i]]) { hist.icons[types[i]] = { svg: svg.outerHTML, title: td.title }; added = true; }
    }
    var pager = q('TablePager-pager');
    if (pager) {
      pager.querySelectorAll('svg[data-icon]').forEach(function (svg) {
        if (!hist.pagerIcons[svg.getAttribute('data-icon')]) { hist.pagerIcons[svg.getAttribute('data-icon')] = svg.outerHTML; added = true; }
      });
    }
    if (added) renderHist();
  }

  function histIcon(type) {
    var own = hist.icons[type];
    return '<span class="av-h-icon" title="' + esc(own ? own.title : HIST_TITLES[type] || type) + '">' +
      (own ? own.svg : HIST_ICONS[type] || HIST_ICONS.downloadImported) + '</span>';
  }

  // Dates as Lidarr shows them (Settings → UI: date and time formats, relative dates).
  var uiConfig = null;
  function loadUiConfig() {
    if (uiConfig) return;
    uiConfig = { shortDateFormat: 'MMM D YYYY', longDateFormat: 'dddd, MMMM D YYYY', timeFormat: 'h(:mm)a', showRelativeDates: true };
    api('GET', '/config/ui').then(function (r) { return r.json(); })
      .then(function (c) { uiConfig = c; renderHist(); }, function () { /* keep the defaults */ });
  }

  // The moment.js tokens Lidarr's format settings use.
  function formatMoment(d, fmt) {
    var en = 'en-US';
    var h = d.getHours(), m = d.getMinutes();
    var pad = function (n) { return (n < 10 ? '0' : '') + n; };
    var tokens = {
      YYYY: d.getFullYear(), MMMM: d.toLocaleDateString(en, { month: 'long' }), MMM: d.toLocaleDateString(en, { month: 'short' }),
      MM: pad(d.getMonth() + 1), M: d.getMonth() + 1, DD: pad(d.getDate()), D: d.getDate(),
      dddd: d.toLocaleDateString(en, { weekday: 'long' }), ddd: d.toLocaleDateString(en, { weekday: 'short' }),
      HH: pad(h), H: h, hh: pad(h % 12 || 12), h: h % 12 || 12, mm: pad(m), ss: pad(d.getSeconds()), a: h < 12 ? 'am' : 'pm', A: h < 12 ? 'AM' : 'PM'
    };
    return fmt.replace(/YYYY|MMMM|MMM|MM|M|DD|D|dddd|ddd|HH|H|hh|h|mm|ss|a|A/g, function (t) { return tokens[t]; });
  }

  function formatTimeLidarr(d) {
    return formatMoment(d, uiConfig.timeFormat.replace('(:mm)', d.getMinutes() ? ':mm' : ''));
  }

  function histDate(iso) {
    var d = new Date(iso);
    if (isNaN(d)) return { text: '', title: '' };
    loadUiConfig();
    var day = new Date(d); day.setHours(0, 0, 0, 0);
    var today = new Date(); today.setHours(0, 0, 0, 0);
    var ago = Math.round((today - day) / 86400000);
    var text = !uiConfig.showRelativeDates ? formatMoment(d, uiConfig.shortDateFormat)
      : ago === 0 ? formatTimeLidarr(d) : ago === 1 ? 'Yesterday' : ago > 1 && ago < 7 ? formatMoment(d, 'dddd')
      : formatMoment(d, uiConfig.shortDateFormat);
    return { text: text, title: formatMoment(d, uiConfig.longDateFormat) + ' ' + formatMoment(d, uiConfig.timeFormat.replace('(:mm)', ':mm')) };
  }

  function histQuality(names) {
    return (names || []).filter(Boolean)
      .map(function (n) { return '<span class="' + cls('Label-label') + ' ' + cls('Label-default') + ' ' + cls('Label-small') + '">' + esc(n) + '</span>'; })
      .join(' ');
  }

  // Lidarr's pager (TablePager): first, previous, "page / pages" (a click turns it into a select),
  // next, last, and the record count.
  function histPager(d) {
    var pages = d.totalPages || 1, page = d.page || 1;
    var icon = function (name, text) { return hist.pagerIcons[name] || '<span class="av-h-pgtxt">' + text + '</span>'; };
    var link = function (to, name, text, off) {
      return '<button type="button" class="' + cls('TablePager-pageLink') + ' ' + cls('Link-link') +
        (off ? ' ' + cls('TablePager-disabledPageButton') + ' isDisabled" disabled' : '" data-h-page="' + to + '"') +
        ' aria-label="' + text + '">' + icon(name, text) + '</button>';
    };
    var number = hist.pageSelect
      ? '<select class="' + cls('TablePager-pageSelect') + ' ' + cls('SelectInput-select') + ' ' + cls('Input-input') + '" data-h-pagesel>' +
        Array.apply(null, Array(pages)).map(function (x, i) {
          return '<option value="' + (i + 1) + '"' + (i + 1 === page ? ' selected' : '') + '>' + (i + 1) + '</option>';
        }).join('') + '</select>'
      : '<button type="button" class="' + cls('Link-link') + '" data-h-pagenum>' + page + ' / ' + pages + '</button>';
    return '<div class="' + cls('TablePager-pager') + ' av-h-pager">' +
      '<div class="' + cls('TablePager-loadingContainer') + '">' + (hist.loading ? ARC : '') + '</div>' +
      '<div class="' + cls('TablePager-controlsContainer') + '"><div class="' + cls('TablePager-controls') + '">' +
        link(1, 'backward-fast', '«', page <= 1) + link(page - 1, 'backward', '‹', page <= 1) +
        '<div class="' + cls('TablePager-pageNumber') + '">' + number + '</div>' +
        link(page + 1, 'forward', '›', page >= pages) + link(pages, 'forward-fast', '»', page >= pages) +
      '</div></div>' +
      '<div class="' + cls('TablePager-recordsContainer') + ' av-h-recs">' +
        '<select class="' + cls('TablePager-pageSelect') + ' ' + cls('SelectInput-select') + ' ' + cls('Input-input') + ' av-h-size" data-h-size title="Albums per page">' +
          HIST_PAGE_SIZES.concat(HIST_PAGE_SIZES.indexOf(hist.pageSize) < 0 ? [hist.pageSize] : []).sort(function (a, b) { return a - b; })
            .map(function (n) { return '<option value="' + n + '"' + (n === hist.pageSize ? ' selected' : '') + '>' + n + ' per page</option>'; }).join('') +
        '</select>' +
        '<div class="' + cls('TablePager-records') + ' av-h-total">Total records: ' + d.totalRecords + '</div></div>' +
    '</div>';
  }

  function renderHist() {
    var host = document.getElementById('av-hist');
    if (!host) return;
    var d = hist.data;
    var cell = cls('TableRowCell-cell'), row = cls('TableRow-row'), th = cls('TableHeaderCell-headerCell');
    if (!d) {
      host.innerHTML = '<div class="av-message">' + (hist.error ? 'Unable to load history: ' + esc(hist.error) : 'Loading…') + '</div>';
      return;
    }
    if (!d.records.length) {
      host.innerHTML = '<div class="av-message">No history found</div>';
      return;
    }
    var link = function (path, text) {
      return '<a class="' + [cls('Link-link'), cls('Link-to')].filter(Boolean).join(' ') + '" href="' + esc(urlBase + path) + '" data-nav="' + esc(path) + '" title="' + esc(text) + '">' + esc(text) + '</a>';
    };
    var rows = d.records.map(function (g) {
      var al = g.album || {}, ar = g.artist || {};
      var date = histDate(g.date);
      var open = !!hist.open[g.id];
      var single = g.trackCount === 1 && g.items.filter(function (x) { return x.trackTitle; })[0];
      var what = g.trackCount > 1 ? plural(g.trackCount, 'track') : single ? esc(single.trackTitle) : '';
      var canOpen = g.items.length > 1 || !!g.sourceTitle;
      var out = '<tr class="' + row + ' av-h-group' + (open ? ' av-h-open' : '') + '"' + (canOpen ? ' data-h-key="' + g.id + '"' : '') +
        (g.sourceTitle ? ' title="' + esc(g.sourceTitle) + '"' : '') + '>' +
        '<td class="' + cell + ' av-h-ic">' + histIcon(g.eventType) + '</td>' +
        '<td class="' + cell + '">' + (ar.foreignArtistId ? link('/artist/' + ar.foreignArtistId, ar.artistName) : esc(ar.artistName || '')) + '</td>' +
        '<td class="' + cell + '">' + (al.foreignAlbumId ? link('/album/' + al.foreignAlbumId, al.title) : esc(al.title || '')) + '</td>' +
        '<td class="' + cell + (g.trackCount > 1 ? ' av-h-count' : '') + '">' + what + '</td>' +
        '<td class="' + cell + '">' + histQuality(g.qualities) + '</td>' +
        '<td class="' + cell + ' av-h-date" title="' + esc(date.title) + '">' + esc(date.text) + '</td>' +
        '<td class="' + cell + ' av-h-tog">' + (canOpen ? '<span class="av-h-chev">' + (open ? '▾' : '▸') + '</span>' : '') + '</td></tr>';
      if (open) {
        out += g.items.map(function (x) {
          var dd = histDate(x.date);
          return '<tr class="' + row + ' av-h-item"><td class="' + cell + ' av-h-ic">' + histIcon(x.eventType) + '</td>' +
            '<td class="' + cell + '" colspan="3">' + (x.trackTitle ? esc(x.trackTitle) : '<span class="av-h-src">' + esc(x.sourceTitle || '') + '</span>') + '</td>' +
            '<td class="' + cell + '">' + histQuality([x.quality]) + '</td>' +
            '<td class="' + cell + ' av-h-date" title="' + esc(dd.title) + '">' + esc(dd.text) + '</td><td class="' + cell + '"></td></tr>';
        }).join('');
      }
      return out;
    }).join('');
    host.innerHTML =
      '<div class="av-h-scroll"><table class="' + cls('Table-table') + ' av-h-table"><thead><tr>' +
        ['', 'Artist', 'Album Title', 'Tracks', 'Quality', 'Date', ''].map(function (h) { return '<th class="' + th + '">' + h + '</th>'; }).join('') +
      '</tr></thead><tbody>' + rows + '</tbody></table></div>' + histPager(d);
    var sel = host.querySelector('[data-h-pagesel]');
    if (sel) sel.focus();
  }

  // Albums per page: the first album shown stays on the page.
  function histPageSize(size) {
    size = Math.max(1, Math.min(250, Math.round(size) || 20));
    if (size === hist.pageSize) return;
    var first = (hist.page - 1) * hist.pageSize;
    hist.pageSize = prefs.historyPageSize = size;
    savePrefs();
    hist.page = Math.floor(first / size) + 1;
    if (!prefs.historyTracks && document.getElementById('av-hist')) loadHist();
  }

  function histGo(page) {
    hist.pageSelect = false;
    if (!hist.data || page < 1 || page > hist.data.totalPages || page === hist.page) { renderHist(); return; }
    hist.page = page;
    loadHist();
    var body = q('PageContentBody-contentBody');
    if (body) body.scrollTop = 0;
  }

  function onHistClick(e) {
    var nav = e.target.closest('[data-nav]');
    if (nav) {
      if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
      e.preventDefault();
      navigate(nav.getAttribute('data-nav'));
      return;
    }
    var pg = e.target.closest('[data-h-page]');
    if (pg) { histGo(Number(pg.getAttribute('data-h-page'))); return; }
    if (e.target.closest('[data-h-pagenum]')) { hist.pageSelect = true; renderHist(); return; }
    var tr = e.target.closest('tr[data-h-key]');
    if (!tr || (window.getSelection && String(window.getSelection()))) return;
    var key = tr.getAttribute('data-h-key');
    if (hist.open[key]) delete hist.open[key]; else hist.open[key] = true;
    renderHist();
  }

  var HIST_BTN_ICONS = {
    albums: '<svg viewBox="0 0 512 512"><path fill="currentColor" fill-rule="evenodd" d="' +
      'M256 16a240 240 0 1 0 0 480 240 240 0 1 0 0-480zm0 176a64 64 0 1 1 0 128 64 64 0 1 1 0-128zm0 40a24 24 0 1 0 0 48 24 24 0 1 0 0-48z"/></svg>',
    tracks: '<svg viewBox="0 0 24 24"><path d="M3 5h3M9 5h12M3 12h3M9 12h12M3 19h3M9 19h12" stroke="currentColor" stroke-width="2.8" stroke-linecap="round"/></svg>'
  };

  function decorateHistory() {
    var view = document.getElementById('av-hist');
    var btn = document.getElementById('av-hist-btn');
    if (relPath() !== '/activity/history') {
      if (view) view.remove();
      return;
    }
    var section = q('PageToolbarSection-left');
    var bcls = cls('PageToolbarButton-toolbarButton');
    if (!section || !bcls) return;
    ensureStyle();
    var on = !prefs.historyTracks;
    var label = on ? 'Show Tracks' : 'Show Albums';
    if (!btn || btn.parentNode !== section) {
      if (btn) btn.remove();
      var sep = section.querySelector(':scope > .av-hist-sep');
      if (!sep) {
        sep = document.createElement('div');
        sep.className = 'av-hist-sep';
        section.appendChild(sep);
      }
      btn = document.createElement('button');
      btn.type = 'button';
      btn.id = 'av-hist-btn';
      btn.className = bcls + ' ' + cls('Link-link');
      btn.addEventListener('click', function () {
        prefs.historyTracks = !prefs.historyTracks;
        savePrefs();
        if (!prefs.historyTracks) loadHist();
        schedule();
      });
      section.appendChild(btn);
    }
    if (btn.getAttribute('data-on') !== String(on)) {
      btn.setAttribute('data-on', String(on));
      btn.title = on ? 'Show each track (Lidarr\'s list)' : 'Show one row per album and event';
      btn.innerHTML = '<span class="av-hist-icon">' + HIST_BTN_ICONS[on ? 'tracks' : 'albums'] + '</span>' +
        '<div class="' + cls('PageToolbarButton-labelContainer') + '"><div class="' + cls('PageToolbarButton-label') + '">' + label + '</div></div>';
    }

    var container = q('Table-tableContainer');
    var pager = q('TablePager-pager');
    [container, pager].forEach(function (el) { if (el) el.classList.toggle('av-lidarr-hidden', on); });
    // Ours loads while Lidarr's does.
    if (on && !hist.data && !hist.loading) loadHist();
    // Lidarr shows no table (loading, or "No history found"): neither do we.
    if (!on || !container) {
      if (view) view.remove();
      return;
    }
    if (!view || view.nextElementSibling !== container) {
      if (!view) {
        view = document.createElement('div');
        view.id = 'av-hist';
        view.addEventListener('click', onHistClick);
        view.addEventListener('change', function (e) {
          if (e.target.matches('[data-h-pagesel]')) histGo(Number(e.target.value));
          if (e.target.matches('[data-h-size]')) histPageSize(Number(e.target.value));
        });
        view.addEventListener('focusout', function (e) {
          if (e.target.matches('[data-h-pagesel]')) setTimeout(function () { if (hist.pageSelect) { hist.pageSelect = false; renderHist(); } }, 0);
        });
      }
      container.parentNode.insertBefore(view, container);
      renderHist();
    }
    harvestHistIcons(container);
  }

  // Wanted → Missing / Cutoff Unmet: ⚠ before the album title of wrong-release rows.
  function decorateWanted() {
    if (!/^\/wanted\//.test(relPath())) return;
    var rows = albumRows();
    hiddenCount.wanted = 0;
    if (!rows.length || !needAlbums()) return;
    ensureStyle();
    if (hidePage() === 'wanted') hiddenCount.wanted = hideRows(rows, false);
    rows.forEach(function (tr) {
      var link = tr.querySelector('td a[href*="/album/"]');
      var a = albumOfRow(tr);
      var sbtn = rowSearchButton(tr);
      var spinning = sbtn ? dlButton(sbtn, a && a.id) : false;
      placeDl(link.parentNode, a && !spinning ? a.id : 0);
      var ibtn = rowInteractiveButton(tr);
      if (ibtn) queueLock(ibtn, a && a.id);
      // Auto Release checkbox, left of the search buttons (header: left of Lidarr's last column).
      var searchCell = rowSearchCell(tr);
      if (searchCell && data.rulesActive) {
        var head = headRow(tr);
        var lastTh = head && Array.prototype.slice.call(head.cells).filter(notOurCell).pop();
        placeAutoCell(tr, a, searchCell, 'av-wanted-auto', lastTh);
      }
      var mark = link.parentNode.querySelector(':scope > .av-wmark');
      if (!a || !wrongRelease(a)) { if (mark) mark.remove(); return; }
      if (!mark) {
        mark = document.createElement('span');
        mark.className = 'av-wmark';
        mark.textContent = '⚠';
        link.parentNode.insertBefore(mark, link);
      }
      if (mark.getAttribute('data-av-fix') !== String(a.id)) mark.setAttribute('data-av-fix', String(a.id));
      var tip = mismatchText(a) + '\n\nClick to switch to the rules pick.';
      if (mark.title !== tip) mark.title = tip;
    });
  }

  // Library (artist view): wrong-release count per artist on posters, banners, overview and table.
  var wrongCounts = { albums: null, verdicts: null, mismatch: null, rev: 0, counts: {} };

  function wrongCountsByArtist() {
    if (wrongCounts.albums !== data.albums || wrongCounts.verdicts !== data.verdicts || wrongCounts.mismatch !== data.mismatch ||
        wrongCounts.rev !== data.rev) {
      var counts = {};
      (data.albums || []).forEach(function (a) {
        if (a.artist && wrongRelease(a)) counts[a.artist.foreignArtistId] = (counts[a.artist.foreignArtistId] || 0) + 1;
      });
      wrongCounts = { albums: data.albums, verdicts: data.verdicts, mismatch: data.mismatch, rev: data.rev, counts: counts };
    }
    return wrongCounts.counts;
  }

  // Artist foreign id -> titles of its albums in the download queue (and how many failed).
  function queuedByArtist() {
    var out = {};
    Object.keys(data.queue).forEach(function (id) {
      var a = byId(Number(id));
      var st = a && a.artist && dlState(a.id);
      if (!st) return;
      var e = out[a.artist.foreignArtistId] = out[a.artist.foreignArtistId] || { n: 0, failed: 0, lines: [] };
      e.n++;
      if (dlFailed(st.main.kind)) e.failed++;
      e.lines.push('• ' + a.title + ': ' + dlText(st.main));
    });
    return out;
  }

  function indexDlBadge(host, link, overlay, q) {
    var badge = host.querySelector(':scope > .av-ibadge-dl');
    if (!q) { if (badge) badge.remove(); return; }
    if (!badge) {
      badge = document.createElement('span');
      badge.className = 'av-ibadge av-ibadge-dl' + (overlay ? ' av-ibadge-over' : '');
      badge.setAttribute('data-av-queue', '');
      if (overlay) host.appendChild(badge); else host.insertBefore(badge, link);
    }
    badge.classList.toggle('av-ibadge-dlbad', q.failed === q.n);
    var html = (q.failed === q.n ? '⚠' : ARC) + ' ' + q.n + (q.failed && q.failed < q.n ? ' ⚠' : '');
    if (badge.__avHtml !== html) { badge.__avHtml = html; badge.innerHTML = html; }
    var tip = plural(q.n, 'album') + ' in the download queue:\n' + q.lines.join('\n') + '\n\nClick to open Activity → Queue.';
    if (badge.title !== tip) badge.title = tip;
  }

  function decorateArtistIndex() {
    if (!isLibrary() || isOurView()) return;
    var links = Array.prototype.slice.call(document.querySelectorAll('a[href*="/artist/"]')).filter(function (l) {
      return notOurs(l) && (/ArtistIndex(Poster|Banner|Overview)-link/.test(l.className) || l.closest('[class*="ArtistIndexRow-"]'));
    });
    if (!links.length || !needAlbums()) return;
    ensureStyle();
    var counts = wrongCountsByArtist();
    var queued = queuedByArtist();
    links.forEach(function (link) {
      var overlay = /ArtistIndex(Poster|Banner|Overview)-link/.test(link.className);
      var host = overlay ? link : link.parentNode;
      var fid = fidFrom(link.getAttribute('href'), 'artist');
      indexDlBadge(host, link, overlay, queued[fid]);
      var badge = host.querySelector(':scope > .av-ibadge:not(.av-ibadge-dl)');
      var n = counts[fid] || 0;
      if (!n) { if (badge) badge.remove(); return; }
      if (!badge) {
        badge = document.createElement('span');
        badge.className = 'av-ibadge' + (overlay ? ' av-ibadge-over' : '');
        if (overlay) host.appendChild(badge); else host.insertBefore(badge, link);
      }
      var text = '⚠ ' + n;
      if (badge.textContent !== text) badge.textContent = text;
      var tip = plural(n, 'album') + ' not on the rules pick';
      if (badge.title !== tip) badge.title = tip;
    });
  }

  // ---------------------------------------------------------------- Manual Import summary

  // Props of the React component that rendered a DOM node (walks up the fiber tree until test()
  // accepts the props). Read-only; used where Lidarr keeps the data out of the DOM.
  function reactProps(el, test) {
    var key = Object.keys(el).filter(function (k) {
      return k.indexOf('__reactFiber$') === 0 || k.indexOf('__reactInternalInstance$') === 0;
    })[0];
    for (var f = key && el[key], i = 0; f && i < 25; f = f.return, i++) {
      var props = f.memoizedProps;
      if (props && typeof props === 'object' && test(props)) return props;
    }
    return null;
  }

  // Manual Import: files that don't match their track or the target release (the server's
  // import-fit check), per request; the answer comes in later and redraws.
  var fitCache = {};
  var fitCount = 0;

  function fitFor(targetId, rows) {
    var files = rows.filter(function (x) { return (x.p.tracks || []).length; }).map(function (x) {
      var tags = x.p.audioTags || {};
      return { id: x.p.id, trackIds: x.p.tracks.map(function (t) { return t.id; }),
        title: tags.title || '', recordingId: tags.recordingMBId || '', ms: tagMs(tags.duration) };
    });
    if (!files.length) return {};
    var key = JSON.stringify([targetId || 0, files]);
    var c = fitCache[key];
    if (!c) {
      if (++fitCount > 100) { fitCache = {}; fitCount = 1; }
      c = fitCache[key] = { byId: null };
      pluginApi('import-fit', { targetReleaseId: targetId || 0, files: files }).then(okOrThrow)
        .then(function (r) { return r.json(); })
        .then(function (list) {
          var byId = {};
          list.forEach(function (x) { byId[x.id] = x.issues; });
          c.byId = byId;
          schedule();
        })
        .catch(function () { c.byId = {}; });
    }
    return c.byId || {};
  }

  // An audio tag length ("00:03:55.1230000", TimeSpan) in ms.
  function tagMs(s) {
    var m = /^(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)$/.exec(s || '');
    return m ? Math.round((((Number(m[1] || 0) * 24 + Number(m[2])) * 60 + Number(m[3])) * 60 + Number(m[4])) * 1000) : 0;
  }

  function mmss(ms) {
    var s = Math.round(ms / 1000);
    return Math.floor(s / 60) + ':' + ('0' + s % 60).slice(-2);
  }

  function fitText(issues, p, label) {
    var tags = p.audioTags || {};
    var ms = tagMs(tags.duration);
    return issues.map(function (i) {
      var t = i.medium + 'x' + i.number + ' "' + i.title + '"' + (i.ms ? ' (' + mmss(i.ms) + ')' : '');
      if (i.scope === 'track') {
        return i.kind === 'song'
          ? '⚠ Another song than track ' + t + ': the file\'s tags say "' + tags.title + '"' + (ms ? ' (' + mmss(ms) + ')' : '') + '.'
          : '⚠ Another version than track ' + t + ': the file is ' + mmss(ms) + '.';
      }
      return i.kind === 'missing'
        ? '⚠ ' + label.charAt(0).toUpperCase() + label.slice(1) + ' has no track with this song.'
        : '⚠ Another version than on ' + label + ', track ' + t + (ms ? ': the file is ' + mmss(ms) : '') + '.';
    }).join('\n');
  }

  // The row's Tracks cell ("1x14"), found by its text.
  function miTracksCell(tr, p) {
    var want = (p.tracks || []).map(function (t) { return t.mediumNumber + 'x' + t.trackNumber; }).sort().join(',');
    if (!want) return null;
    for (var i = 0; i < tr.children.length; i++) {
      var cell = tr.children[i];
      var mark = cell.querySelector('.av-mi-fit');
      var text = cell.textContent.replace(mark ? mark.textContent : '', '');
      if (text.split(',').map(function (x) { return x.trim(); }).sort().join(',') === want) return cell;
    }
    return null;
  }

  // ⚠ after the track numbers of a file that doesn't match; the reasons in its tooltip.
  function miMarkRow(tr, p, issues, label) {
    var mark = tr.querySelector('.av-mi-fit');
    var text = issues && issues.length ? fitText(issues, p, label) : '';
    var cell = text && miTracksCell(tr, p);
    if (!cell) { if (mark) mark.remove(); return; }
    if (!mark || mark.parentNode !== cell) {
      if (mark) mark.remove();
      mark = document.createElement('span');
      mark.className = 'av-mi-fit';
      mark.textContent = '⚠';
      cell.appendChild(mark);
    }
    if (mark.title !== text) mark.title = text;
  }

  // Manual Import: per album, the release the import will use, its track count and how many of
  // its tracks the selected files cover (from each row's props: album, albumReleaseId, tracks),
  // and the files that don't match.
  var miReloadAt = 0;

  function decorateManualImport() {
    var box = document.querySelector('[class*="InteractiveImportModalContent-filterContainer"]');
    if (!box) return;
    var body = box.parentNode;
    var groups = {};
    var order = [];
    Array.prototype.slice.call(body.querySelectorAll('tbody tr')).forEach(function (tr) {
      var p = reactProps(tr, function (x) { return 'albumReleaseId' in x && 'isSelected' in x; });
      if (!p || !p.album) return;
      var g = groups[p.album.id];
      if (!g) {
        g = groups[p.album.id] = { album: p.album, release: null, files: 0, tracks: {}, noTrack: 0, rows: [] };
        order.push(p.album.id);
      }
      g.rows.push({ tr: tr, p: p });
      if (p.isSelected) {
        g.files++;
        (p.tracks || []).forEach(function (t) { g.tracks[t.id] = true; });
        if (!(p.tracks || []).length) g.noTrack++;
        if (p.albumReleaseId) g.release = p.albumReleaseId;
      } else if (!g.release && p.albumReleaseId) {
        g.release = p.albumReleaseId;
      }
    });

    var panel = box.querySelector(':scope > .av-mi');
    if (!order.length) { if (panel) panel.remove(); return; }
    ensureStyle();
    needAlbums(); // for the rules markers; the summary itself works without
    // Albums added since our list was loaded: reload (at most every 30s) to get their verdicts.
    if (data.albums && order.some(function (id) { return !byId(id); }) && !data.loading && Date.now() - miReloadAt > 30000) {
      miReloadAt = Date.now();
      loadAlbums(true).then(schedule);
    }
    var html = order.map(function (id) {
      var g = groups[id];
      var known = byId(id);
      var releases = (g.album.releases && g.album.releases.length ? g.album.releases : known && known.releases) || [];
      var r = releases.filter(function (x) { return x.id === g.release; })[0];
      var need = r ? r.trackCount : 0;
      var have = Object.keys(g.tracks).length;
      var kind = !g.files ? '' : !need ? 'av-mi-warn' : have === need && !g.noTrack ? 'av-mi-ok' : have > need ? 'av-mi-bad' : 'av-mi-warn';
      var v = data.verdicts[id];
      var pick = v && releases.filter(function (x) { return x.id === v.preferredReleaseId; })[0];
      var fixed = known && !managed(known) ? selectedRelease(known) : null;
      var target = fixed || (known && managed(known) && pick) || null;
      g.fit = fitFor(target ? target.id : 0, g.rows);
      g.fitLabel = fixed ? 'the fixed release' : 'the rules pick';
      var bad = g.rows.filter(function (x) { return x.p.isSelected && g.fit[x.p.id]; }).length;
      var rules = !r ? '' : known && !managed(known)
        ? (!fixed || fixed.id === r.id
          ? ' <span class="av-mi-pick" title="Auto Release is off: Lidarr imports only this release.">📌 fixed release</span>'
          : ' <span class="av-mi-notpick" title="' + esc('Fixed release (Auto Release off): ' + releaseOption(known, fixed) +
            '.\nLidarr imports only the fixed release, so it rejects these files ("Album release not requested"). ' +
            'Importing them anyway makes this release the fixed release.\n"Use fixed release" puts the files on the fixed release.') +
            '">⚠ not the fixed release</span>' +
            '<button type="button" data-av-album="' + id + '" data-av-release="' + fixed.id + '">Use fixed release</button>')
        : !v ? ''
        : r.id === v.preferredReleaseId ? ' <span class="av-mi-pick">★ rules pick</span>'
        : ' <span class="av-mi-notpick" title="' + esc('Rules pick: ' + (pick ? releaseOption(known || g.album, pick) : '?') +
          '.\nChoosing this release in "Select Album Release" turns Auto Release off, and the plugin keeps it. ' +
          'Otherwise the album switches to the rules pick after the import if the files fit it (same number of tracks, every file\'s song).' +
          (pick ? '\n"Use rules pick" puts the files on the rules pick; Auto Release stays on.' : '')) +
          '">⚠ not the rules pick</span>' +
          (pick ? '<button type="button" data-av-album="' + id + '" data-av-release="' + pick.id + '">Use rules pick</button>' : '');
      return '<div class="av-mi-row ' + kind + '"><b>' + esc(g.album.title) + '</b> — ' +
        (r ? 'Release: ' + esc(releaseOption(g.album, r)) + rules : 'no release selected') +
        '<span class="av-mi-count">' + (need ? have + ' / ' + need + ' tracks' : have + ' tracks') + ' selected' +
        (g.noTrack ? ', ' + plural(g.noTrack, 'file') + ' without a track' : '') + '</span>' +
        (bad ? ' <span class="av-mi-notpick" title="The reasons: ⚠ in the Tracks column.">⚠ ' +
          (bad === 1 ? '1 file doesn\'t' : bad + ' files don\'t') + ' match</span>' : '') + '</div>';
    }).join('');
    if (!panel) {
      panel = document.createElement('div');
      panel.className = 'av-mi';
      box.insertBefore(panel, box.firstChild);
    }
    if (panel.getAttribute('data-av-key') !== html) {
      panel.setAttribute('data-av-key', html);
      panel.innerHTML = html;
    }
    order.forEach(function (id) {
      var g = groups[id];
      g.rows.forEach(function (x) { miMarkRow(x.tr, x.p, g.fit[x.p.id], g.fitLabel); });
    });
  }

  // Manual Import: put an album's files on a release the way Lidarr's "Select Album Release" does
  // (p: props of a Lidarr component given its interactive import actions), except that the rules
  // pick of a managed album keeps Auto Release on. Lidarr's own choice turns it off on import
  // (for a fixed album's fixed release it is off already).
  function miUseRelease(p, albumId, releaseId, ids) {
    var album = byId(albumId);
    var v = data.verdicts[albumId];
    var keep = !!(album && v && managed(album) && v.preferredReleaseId === releaseId);
    ids.forEach(function (id) {
      p.updateInteractiveImportItem({ id: id, albumReleaseId: releaseId, disableReleaseSwitching: !keep, tracks: [], rejections: [] });
    });
    p.saveInteractiveImportItem({ ids: ids });
    schedule();
  }

  function hasImportActions(x) {
    return typeof x.updateInteractiveImportItem === 'function' && typeof x.saveInteractiveImportItem === 'function';
  }

  // "Use rules pick" / "Use fixed release" in the summary: every file of the album.
  document.addEventListener('click', function (e) {
    var btn = e.target && e.target.closest && e.target.closest('.av-mi button[data-av-release]');
    if (!btn) return;
    var p = reactProps(btn.closest('.av-mi').parentNode, function (x) { return hasImportActions(x) && Array.isArray(x.items); });
    if (!p) return;
    var albumId = Number(btn.getAttribute('data-av-album'));
    var ids = p.items.filter(function (i) { return i.album && i.album.id === albumId; }).map(function (i) { return i.id; });
    if (ids.length) miUseRelease(p, albumId, Number(btn.getAttribute('data-av-release')), ids);
  });

  // ---------------------------------------------------------------- Interactive Search: files

  // The album's selected release above the results, and per result (that lists its files: slskd
  // through Tubifarry) its audio files against that release: how many, and how many of the
  // release's track titles appear in the file names; plus the folder the files are in. Fetched
  // when the results change (the server records the file lists while Lidarr checks the results).
  var isFiles = {};
  var isReloadAt = 0;

  // ---- Interactive Search: own search words. Lidarr asks the indexers for "<artist> <album>"; the
  // words can be changed here (more of them for fewer results). The results replace Lidarr's in its
  // own list (Redux section "releases", as its fetch handler fills it) and are grabbed as usual.
  var isTerm = null;          // { albumId, artist, album, albumOnly, used, busy }
  var isLidarrSearch = null;  // Lidarr's own GET /release?albumId= while it runs
  var isTermSeq = 0;

  function isTermDefaults(album) {
    return { artist: artistName(album), album: album.title || '' };
  }

  function isTermSearch(albumId, artist, albumText, albumOnly) {
    var store = getLidarrStore();
    if (!store) { toast('Search: Lidarr\'s page state was not found.', 'error'); return; }
    artist = artist.trim();
    albumText = albumText.trim();
    if (!albumText || (!albumOnly && !artist)) {
      toast(albumOnly ? 'Enter an album to search for.' : 'Enter an artist and an album to search for.', 'warn');
      return;
    }
    if (isLidarrSearch) { try { isLidarrSearch.abort(); } catch (e) { /* ignore */ } isLidarrSearch = null; }
    var seq = ++isTermSeq;
    isTerm = { albumId: albumId, artist: artist, album: albumText, albumOnly: !!albumOnly, used: true, busy: true };
    isFiles = {};
    store.dispatch({ type: 'base/set', payload: { section: 'releases', isFetching: true } });
    schedule();
    pluginApi('release-search?albumId=' + encodeURIComponent(albumId) +
      '&artist=' + encodeURIComponent(artist) + '&album=' + encodeURIComponent(albumText) +
      (albumOnly ? '&albumOnly=1' : ''))
      .then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (items) {
        if (seq !== isTermSeq) return;
        store.dispatch({ type: 'base/update', payload: { section: 'releases', data: items } });
        store.dispatch({ type: 'base/set', payload: { section: 'releases', isFetching: false, isPopulated: true, error: null } });
      }, function (e) {
        if (seq !== isTermSeq) return;
        store.dispatch({ type: 'base/set', payload: { section: 'releases', isFetching: false } });
        toast('Search failed: ' + (e.message || e), 'error');
      })
      .then(function () {
        if (seq !== isTermSeq || !isTerm) return;
        isTerm.busy = false;
        schedule();
      });
  }

  // The search-words row at the top of the panel (built once per window, so typing isn't reset).
  function isTermRow(panel, album) {
    var row = panel.querySelector(':scope > .av-is-term');
    if (!isTerm || isTerm.albumId !== album.id) {
      var d = isTermDefaults(album);
      isTerm = { albumId: album.id, artist: d.artist, album: d.album, albumOnly: prefs.isAlbumOnly, used: false, busy: false };
      if (row) row.remove();
      row = null;
      // Album only is on: Lidarr's own search (artist + album) is replaced right away.
      if (prefs.isAlbumOnly) isTermSearch(album.id, d.artist, d.album, true);
    }
    if (!row) {
      row = document.createElement('div');
      row.className = 'av-is-term';
      row.innerHTML =
        '<input type="text" class="av-is-artist" placeholder="Artist" title="Artist words sent to the indexers">' +
        '<input type="text" class="av-is-album" placeholder="Album" title="Album words sent to the indexers (add words such as the year or FLAC for fewer results)">' +
        '<label class="av-is-only" title="Search by the album name alone, without the artist. Stays on for the next searches until you switch it off.">' +
          '<input type="checkbox" class="av-is-onlybox"> Album only</label>' +
        '<button type="button" class="av-is-go" title="Search the indexers with these words">Search</button>' +
        '<button type="button" class="av-is-reset" title="Search again with the artist and album as in your library (Album only stays as it is)">Reset</button>' +
        '<span class="av-is-used"></span>';
      var a = row.querySelector('.av-is-artist'), b = row.querySelector('.av-is-album');
      var only = row.querySelector('.av-is-onlybox');
      a.value = isTerm.artist;
      b.value = isTerm.album;
      only.checked = !!isTerm.albumOnly;
      a.disabled = only.checked;
      only.addEventListener('change', function () {
        a.disabled = only.checked;
        prefs.isAlbumOnly = only.checked;
        savePrefs();
      });
      var go = function () { isTermSearch(album.id, a.value, b.value, only.checked); };
      row.querySelector('.av-is-go').addEventListener('click', go);
      row.querySelector('.av-is-reset').addEventListener('click', function () {
        var d = isTermDefaults(byId(album.id) || album);
        a.value = d.artist;
        b.value = d.album;
        go();
      });
      [a, b].forEach(function (input) {
        input.addEventListener('keydown', function (e) {
          if (e.key === 'Enter') { e.preventDefault(); go(); }
          e.stopPropagation();
        });
      });
      panel.insertBefore(row, panel.firstChild);
    }
    var busy = !!isTerm.busy;
    row.querySelectorAll('button').forEach(function (btn) { if (btn.disabled !== busy) btn.disabled = busy; });
    var used = row.querySelector('.av-is-used');
    var text = busy ? 'Searching…' : !isTerm.used ? ''
      : 'Results for: ' + (isTerm.albumOnly ? isTerm.album + ' (album only)' : isTerm.artist + ' – ' + isTerm.album);
    if (used.textContent !== text) used.textContent = text;
  }

  // A failed request is tried again after 15s (or when the results change), not on every redraw.
  function searchFiles(albumId, rows) {
    var c = isFiles[albumId];
    if (c && (c.loading || (c.rows === rows && !(c.failedAt && Date.now() - c.failedAt > 15000)))) return c.res;
    if (!rows) { if (c) c.rows = 0; return c ? c.res : null; }
    c = isFiles[albumId] = { rows: rows, loading: true, failedAt: 0, res: c ? c.res : null };
    pluginApi('search-files?albumId=' + albumId).then(okOrThrow)
      .then(function (r) { return r.json(); })
      .then(function (j) { c.res = j; }, function (e) {
        c.failedAt = Date.now();
        if (window.console) console.warn('[AlbumManager] search files', e);
      })
      .then(function () { c.loading = false; schedule(); });
    return c.res;
  }

  function isBadge(item, res) {
    var need = item.disc ? item.discTracks : res.trackCount;
    var kind = item.files !== need ? 'bad' : item.matched === need ? 'ok' : 'warn';
    var text = item.files + (item.files === 1 ? ' file' : ' files') +
      (kind === 'bad' ? ' ✗' : kind === 'ok' ? ' ✓' : ' · ' + item.matched + '/' + need + ' titles') +
      (item.disc ? ' (disc ' + item.disc + ')' : '');
    var tip = ['Folder: ' + item.folder,
      plural(item.files, 'audio file') + ((item.formats || []).length ? ' (' + item.formats.join(', ') + ')' : '') +
        '; the selected release has ' + plural(res.trackCount, 'track') +
        (res.media.length > 1 ? ' (' + res.media.join(' + ') + ' on ' + res.media.length + ' discs)' : '') + '.'];
    if (item.disc) tip.push('A folder of one disc: compared with disc ' + item.disc + ' (' + plural(item.discTracks, 'track') + ').');
    tip.push(item.matched + ' of ' + need + ' track titles found in the file names.');
    if (item.missing.length) tip.push('Not found:\n  ' + item.missing.join('\n  ') + (need - item.matched > item.missing.length ? '\n  …' : ''));
    if (item.extra.length) tip.push('Files without a track of the release:\n  ' + item.extra.join('\n  '));
    return { kind: kind, text: text, tip: tip.join('\n\n') };
  }

  // The cell showing the result's title (Lidarr gives it no class of its own).
  function isTitleCell(tr, title) {
    for (var i = 0; i < tr.children.length; i++) {
      var link = tr.children[i].querySelector('a');
      if (link && link.textContent === title) return tr.children[i];
    }
    for (var j = 0; j < tr.children.length; j++) {
      if (tr.children[j].textContent.indexOf(title) >= 0) return tr.children[j];
    }
    return null;
  }

  function isMarkRow(tr, p, item, res) {
    var badge = tr.querySelector('.av-is-files');
    var folder = tr.querySelector('.av-is-folder');
    var cell = item && isTitleCell(tr, p.title);
    if (!cell) {
      if (badge) badge.remove();
      if (folder) folder.remove();
      return;
    }
    var b = isBadge(item, res);
    if (!badge || badge.parentNode !== cell) {
      if (badge) badge.remove();
      badge = document.createElement('span');
      cell.insertBefore(badge, cell.firstChild);
    }
    var cls = 'av-is-files av-is-' + b.kind;
    if (badge.className !== cls) badge.className = cls;
    if (badge.textContent !== b.text) badge.textContent = b.text;
    if (badge.title !== b.tip) badge.title = b.tip;
    var parts = (item.folder || '').split('/').filter(Boolean);
    var shown = parts.slice(-2).join(' / ');
    if (!shown) { if (folder) folder.remove(); return; }
    if (!folder || folder.parentNode !== cell) {
      if (folder) folder.remove();
      folder = document.createElement('span');
      folder.className = 'av-is-folder';
      cell.appendChild(folder);
    }
    if (folder.textContent !== shown) folder.textContent = shown;
    if (folder.title !== item.folder) folder.title = item.folder;
  }

  function decorateInteractiveSearch() {
    var box = q('InteractiveSearch-filterMenuContainer');
    var panel = box && box.querySelector(':scope > .av-is');
    var sp = box && reactProps(box, function (x) { return x.searchPayload && typeof x.searchPayload === 'object'; });
    var albumId = sp && sp.searchPayload.albumId;
    if (!albumId) {
      if (panel) panel.remove();
      // Closed: the next search of the same album fetches its files again, even with as many results.
      // A search still running answers into nothing.
      if (!box) { isFiles = {}; isTerm = null; isTermSeq++; }
      return;
    }
    ensureStyle();
    var trs = Array.prototype.slice.call(box.parentNode.querySelectorAll('tbody tr'));
    var res = searchFiles(albumId, trs.length);
    if (!needAlbums()) return;
    var album = byId(albumId);
    if (!album) return;
    var sel = selectedRelease(album);
    // The rules select their pick when the search starts: get the album's new release.
    if (res && res.releaseId && (!sel || sel.id !== res.releaseId) && !data.loading && Date.now() - isReloadAt > 30000) {
      isReloadAt = Date.now();
      loadAlbums(true).then(schedule);
    }
    var r = (res && res.releaseId && relById(album, res.releaseId)) || sel;
    var v = data.verdicts[albumId];
    var listed = 0;
    trs.forEach(function (tr) {
      var p = reactProps(tr, function (x) { return 'guid' in x && 'rejections' in x; });
      var item = p && res && res.releaseId ? res.results[p.guid] : null;
      if (item) listed++;
      isMarkRow(tr, p, item, res);
    });
    var media = res && r && res.releaseId === r.id && res.media.length > 1 ? ' — tracks per disc: ' + res.media.join(' + ') : '';
    var html = !r ? '<div class="av-is-rel">No release selected</div>'
      : '<div class="av-is-rel">Selected release: <b>' + esc(releaseOption(album, r)) + '</b>' +
        (!managed(album) ? ' <span class="av-is-pick" title="Auto Release is off: Lidarr imports only this release.">📌 fixed release</span>'
          : v && v.preferredReleaseId === r.id ? ' <span class="av-is-pick">★ rules pick</span>'
          : v ? ' <span class="av-is-notpick">⚠ not the rules pick</span>' : '') +
        media + '</div>' +
        (listed ? '<div class="av-is-note">Badge before a title: the result\'s audio files, ✓ when their number and the titles in their names match the release (hover for details); below: its folder.</div>' : '');
    if (!panel) {
      panel = document.createElement('div');
      panel.className = 'av-is';
      panel.innerHTML = '<div class="av-is-info"></div>';
      box.insertBefore(panel, box.firstChild);
    }
    isTermRow(panel, album);
    var info = panel.querySelector(':scope > .av-is-info');
    if (info.getAttribute('data-av-key') !== html) {
      info.setAttribute('data-av-key', html);
      info.innerHTML = html;
    }
  }

  // ---------------------------------------------------------------- Unmapped Files: rescan

  // Like Lidarr's "Add Missing" (RescanFolders, skipping files that are already matched), but
  // without adding new artists: unmapped files are only matched against the existing library.
  var RESCAN_ICON = '<path fill="none" stroke="currentColor" stroke-width="56" stroke-linecap="round" d="M432 256a176 176 0 1 1-52-125"/>' +
    '<path fill="currentColor" d="M456 40v176H280z"/>';
  var rescanBusy = false;

  function decorateUnmapped() {
    if (relPath() !== '/unmapped') return;
    var bar = q('PageToolbar-toolbar');
    var tpl = bar && qa('PageToolbarButton-toolbarButton', bar).filter(function (b) { return !b.classList.contains('av-rescan'); })[0];
    if (!tpl) return;
    var btn = bar.querySelector('.av-rescan');
    if (!btn) {
      ensureStyle();
      btn = tpl.cloneNode(true);
      btn.classList.add('av-rescan');
      btn.removeAttribute('disabled');
      Array.prototype.slice.call(btn.classList).forEach(function (c) { if (/isDisabled/.test(c)) btn.classList.remove(c); });
      var svg = btn.querySelector('svg');
      if (svg) {
        svg.setAttribute('viewBox', '0 0 512 512');
        svg.innerHTML = RESCAN_ICON;
      }
      setFirstText(btn, 'Rescan Unmapped');
      btn.title = 'Match the unmapped files to the albums in your library again (doesn\'t add artists)';
      btn.addEventListener('click', function (e) {
        e.preventDefault();
        rescanUnmapped(btn);
      });
      tpl.parentNode.insertBefore(btn, tpl);
    }
    btn.classList.toggle('av-busy-btn', rescanBusy);
  }

  function unmappedCount() {
    return api('GET', '/trackfile?unmapped=true').then(function (r) { return r.json(); }).then(function (f) { return f.length; });
  }

  function rescanUnmapped(btn) {
    if (rescanBusy) return;
    rescanBusy = true;
    btn.classList.add('av-busy-btn');
    var before = 0;
    unmappedCount()
      .then(function (n) {
        before = n;
        return api('POST', '/command', { name: 'RescanFolders', filter: 'matched', addNewArtists: false });
      })
      .then(function (r) { return r.json(); })
      .then(function (cmd) { return waitForCommand(cmd.id, 600); })
      .then(unmappedCount)
      .then(function (after) {
        var matched = before - after;
        toast('Rescan finished: ' + (matched > 0 ? plural(matched, 'file') + ' matched, ' : 'no new matches, ') +
          plural(after, 'unmapped file') + ' left.', 'ok');
        invalidate();
      })
      .catch(function (e) { toast('Rescan failed: ' + (e.message || e), 'error'); })
      .then(function () {
        rescanBusy = false;
        var b = document.querySelector('.av-rescan');
        if (b) b.classList.remove('av-busy-btn');
      });
  }

  // ---------------------------------------------------------------- System → Plugins: restart

  // Plugin installs, updates and removals take effect after a restart; Lidarr only offers it in the
  // header's menu. Restarts like that menu (POST /system/restart), then reloads the page once Lidarr
  // is back (its start time changed), so the new plugin code runs in the browser too.
  var restartBusy = false;

  function decoratePlugins() {
    if (relPath() !== '/system/plugins') return;
    var install = qa('SpinnerButton-button').filter(function (b) {
      return !b.classList.contains('av-restart') && b.textContent.trim() === 'Install';
    })[0];
    if (!install) return;
    var btn = install.parentNode.querySelector('.av-restart');
    if (!btn) {
      ensureStyle();
      btn = install.cloneNode(true);
      btn.classList.add('av-restart');
      var primary = cls('Button-primary'), plain = cls('Button-default');
      if (primary && plain) {
        btn.classList.remove(primary);
        btn.classList.add(plain);
      }
      setFirstText(btn, 'Restart Lidarr');
      btn.title = 'Restart Lidarr to apply plugin installs, updates and removals';
      btn.addEventListener('click', function (e) {
        e.preventDefault();
        confirmRestart();
      });
      install.parentNode.insertBefore(btn, install.nextSibling);
    }
    if (btn.disabled !== restartBusy) btn.disabled = restartBusy;
    var spin = cls('SpinnerButton-isSpinning');
    if (spin && btn.classList.contains(spin) !== restartBusy) btn.classList.toggle(spin, restartBusy);
  }

  function confirmRestart() {
    if (restartBusy) return;
    openDialog({
      title: 'Restart Lidarr',
      body: '<p>Restart Lidarr now? Running tasks such as searches and imports stop; this page reloads ' +
        'when Lidarr is back.</p>',
      foot: actionButton('cancel', 'Cancel', 'default') + actionButton('restart', 'Restart', 'danger'),
      focus: ['[data-action="restart"]'],
      onAction: function (action, dlg) {
        dlg.close();
        if (action === 'restart') restartLidarr();
      }
    });
  }

  function restartLidarr() {
    restartBusy = true;
    decoratePlugins();
    var startedAt = null;
    var deadline = Date.now() + 5 * 60 * 1000;
    function status() {
      return api('GET', '/system/status').then(function (r) { return r.json(); });
    }
    function fail(text) {
      restartBusy = false;
      decoratePlugins();
      toast('Restart: ' + text, 'error');
    }
    function poll() {
      if (Date.now() > deadline) { fail('Lidarr isn\'t back after 5 minutes; reload the page once it is.'); return; }
      status()
        .then(function (s) {
          if (s.startTime !== startedAt) location.reload();
          else setTimeout(poll, 2000);
        })
        .catch(function () { setTimeout(poll, 2000); });
    }
    status()
      .then(function (s) {
        startedAt = s.startTime;
        return api('POST', '/system/restart');
      })
      .then(function () {
        toast('Lidarr is restarting…', 'ok');
        setTimeout(poll, 3000);
      })
      .catch(function (e) { fail(e.message || String(e)); });
  }

  // ---------------------------------------------------------------- playlists page
  //
  // Library → Playlists (/playlists, /playlists/<Spotify id>): the playlists the "Spotify Playlists
  // (AlbumManager)" import lists sync, song by song, and where each song stands in the library
  // (PlaylistService on the server). Lidarr has no such route, so its "not found" page is hidden and
  // this page shown in its place, as the Albums view does on the Library.

  var PL_STATUS = {
    onDisk: ['Downloaded', 'ok', 'A file in the library has this song.'],
    missing: ['Missing', 'missing', 'The album is in Lidarr, this track has no file yet.'],
    notInLibrary: ['Not in Lidarr', 'none', 'The artist or the album isn\'t in Lidarr.'],
    unmapped: ['No match', 'bad', 'Lidarr\'s metadata has no match for the Spotify album or artist.'],
    unavailable: ['Unavailable', 'off', 'A local file, or a track Spotify no longer offers.']
  };
  var PL_ORDER = ['onDisk', 'missing', 'notInLibrary', 'unmapped', 'unavailable'];
  var PL_ICONS = {
    playlists: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M32 64h320v56H32zm0 112h320v56H32zm0 112h192v56H32zm416-232v260a76 76 0 1 1-56-73V56z"/></svg>',
    // Font Awesome icons as Lidarr's bundle has them (borrowIcon only finds them on the Library page).
    sync: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M105.1 202.6c7.7-21.8 20.2-42.3 37.8-59.8c62.5-62.5 163.8-62.5 226.3 0L386.3 160 352 160c-17.7 0-32 14.3-32 32s14.3 32 32 32l111.5 0c0 0 0 0 0 0l.4 0c17.7 0 32-14.3 32-32l0-112c0-17.7-14.3-32-32-32s-32 14.3-32 32l0 35.2L414.4 97.6c-87.5-87.5-229.3-87.5-316.8 0C73.2 122 55.6 150.7 44.8 181.4c-5.9 16.7 2.9 34.9 19.5 40.8s34.9-2.9 40.8-19.5zM39 289.3c-5 1.5-9.8 4.2-13.7 8.2c-4 4-6.7 8.8-8.1 14c-.3 1.2-.6 2.5-.8 3.8c-.3 1.7-.4 3.4-.4 5.1L16 432c0 17.7 14.3 32 32 32s32-14.3 32-32l0-35.1 17.6 17.5c0 0 0 0 0 0c87.5 87.4 229.3 87.4 316.7 0c24.4-24.4 42.1-53.1 52.9-83.8c5.9-16.7-2.9-34.9-19.5-40.8s-34.9 2.9-40.8 19.5c-7.7 21.8-20.2 42.3-37.8 59.8c-62.5 62.5-163.8 62.5-226.3 0l-.1-.1L125.6 352l34.4 0c17.7 0 32-14.3 32-32s-14.3-32-32-32L48.4 288c-1.6 0-3.2 .1-4.8 .3s-3.1 .5-4.6 1z"/></svg>',
    refresh: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M463.5 224l8.5 0c13.3 0 24-10.7 24-24l0-128c0-9.7-5.8-18.5-14.8-22.2s-19.3-1.7-26.2 5.2L413.4 96.6c-87.6-86.5-228.7-86.2-315.8 1c-87.5 87.5-87.5 229.3 0 316.8s229.3 87.5 316.8 0c12.5-12.5 12.5-32.8 0-45.3s-32.8-12.5-45.3 0c-62.5 62.5-163.8 62.5-226.3 0s-62.5-163.8 0-226.3c62.2-62.2 162.7-62.5 225.3-1L327 183c-6.9 6.9-8.9 17.2-5.2 26.2s12.5 14.8 22.2 14.8l119.5 0z"/></svg>',
    edit: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M352 320c88.4 0 160-71.6 160-160c0-15.3-2.2-30.1-6.2-44.2c-3.1-10.8-16.4-13.2-24.3-5.3l-76.8 76.8c-3 3-7.1 4.7-11.3 4.7L336 192c-8.8 0-16-7.2-16-16l0-57.4c0-4.2 1.7-8.3 4.7-11.3l76.8-76.8c7.9-7.9 5.4-21.2-5.3-24.3C382.1 2.2 367.3 0 352 0C263.6 0 192 71.6 192 160c0 19.1 3.4 37.5 9.5 54.5L19.9 396.1C7.2 408.8 0 426.1 0 444.1C0 481.6 30.4 512 67.9 512c18 0 35.3-7.2 48-19.9L297.5 310.5c17 6.2 35.4 9.5 54.5 9.5zM80 408a24 24 0 1 1 0 48 24 24 0 1 1 0-48z"/></svg>',
    back: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M512 256A256 256 0 1 0 0 256a256 256 0 1 0 512 0zM215 127c9.4-9.4 24.6-9.4 33.9 0s9.4 24.6 0 33.9l-71 71L392 232c13.3 0 24 10.7 24 24s-10.7 24-24 24l-214.1 0 71 71c9.4 9.4 9.4 24.6 0 33.9s-24.6 9.4-33.9 0L103 273c-9.4-9.4-9.4-24.6 0-33.9L215 127z"/></svg>',
    search: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M416 208c0 45.9-14.9 88.3-40 122.7L502.6 457.4c12.5 12.5 12.5 32.8 0 45.3s-32.8 12.5-45.3 0L330.7 376c-34.4 25.2-76.8 40-122.7 40C93.1 416 0 322.9 0 208S93.1 0 208 0S416 93.1 416 208zM208 352a144 144 0 1 0 0-288 144 144 0 1 0 0 288z"/></svg>',
    sort: '<svg viewBox="0 0 320 512" width="1em" height="1em"><path fill="currentColor" d="M137.4 41.4c12.5-12.5 32.8-12.5 45.3 0l128 128c9.2 9.2 11.9 22.9 6.9 34.9s-16.6 19.8-29.6 19.8L32 224c-12.9 0-24.6-7.8-29.6-19.8s-2.2-25.7 6.9-34.9l128-128zm0 429.3l-128-128c-9.2-9.2-11.9-22.9-6.9-34.9s16.6-19.8 29.6-19.8l256 0c12.9 0 24.6 7.8 29.6 19.8s2.2 25.7-6.9 34.9l-128 128c-12.5 12.5-32.8 12.5-45.3 0z"/></svg>',
    filter: '<svg viewBox="0 0 512 512" width="1em" height="1em"><path fill="currentColor" d="M3.9 54.9C10.5 40.9 24.5 32 40 32l432 0c15.5 0 29.5 8.9 36.1 22.9s4.6 30.5-5.2 42.5L320 320.9 320 448c0 12.1-6.8 23.2-17.7 28.6s-23.8 4.3-33.5-3l-64-48c-8.1-6-12.8-15.5-12.8-25.6l0-79.1L9 97.3C-.7 85.4-2.8 68.8 3.9 54.9z"/></svg>'
  };

  var pl = { overview: null, detail: null, detailId: null, wanted: false, songs: null, loading: false, again: false, error: null, loadedAt: 0, busy: {}, timer: 0, path: '' };

  function isPlaylistsPage() {
    return /^\/playlists(\/|$)/.test(relPath());
  }

  // Wanted → Playlist Songs (/wanted/playlists): the songs of all playlists that aren't downloaded,
  // on the same page frame as the playlists (pl.wanted).
  function isWantedSongsPage() {
    return /^\/wanted\/playlists\/?$/.test(relPath());
  }

  function isPlPage() {
    return isPlaylistsPage() || isWantedSongsPage();
  }

  // Prefs of the song table shown: a playlist's (pl…) or Wanted's (plw…).
  function plPref(name) {
    return (pl.wanted ? 'plw' : 'pl') + name;
  }

  function plPathId() {
    var m = relPath().match(/^\/playlists\/([^\/?#]+)/);
    return m ? decodeURIComponent(m[1]) : null;
  }

  // Sidebar: "Playlists" below Library (and our Albums), linking to /playlists.
  function ensurePlaylistsSidebarItem() {
    var sidebar = q('PageSidebar-sidebar');
    var itemCls = cls('PageSidebarItem-item');
    if (!sidebar || !itemCls) return;
    // After our Albums entry (ensureSidebarItem runs first), else after Library.
    var views = sidebar.querySelectorAll('.av-side-item[data-av-view]');
    var libLink = sidebar.querySelector('a[href="' + urlBase + '/"]:not(.av-side-link)');
    var anchor = views.length ? views[views.length - 1] : libLink && libLink.closest('.' + itemCls);
    var calLink = sidebar.querySelector('a[href$="/calendar"]');
    var template = calLink && calLink.closest('.' + itemCls);
    if (!anchor || !template) return;
    var item = sidebar.querySelector('.av-side-item[data-av-page="playlists"]');
    if (!item) {
      item = template.cloneNode(true);
      item.classList.add('av-side-item');
      item.setAttribute('data-av-page', 'playlists');
      var link = item.querySelector('a');
      link.classList.add('av-side-link');
      link.setAttribute('href', urlBase + '/playlists');
      var svg = link.querySelector('svg');
      if (svg) {
        var icon = PL_ICONS.playlists.match(/viewBox="([^"]+)"/)[1];
        svg.setAttribute('viewBox', icon);
        svg.innerHTML = PL_ICONS.playlists.replace(/^<svg[^>]*>|<\/svg>$/g, '');
      }
      setFirstText(link, 'Playlists');
      link.addEventListener('click', function (e) {
        if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
        e.preventDefault();
        if (relPath() !== '/playlists') navigate('/playlists');
      });
    }
    if (item.previousElementSibling !== anchor) anchor.parentNode.insertBefore(item, anchor.nextSibling);
    var on = isPlaylistsPage();
    var a = item.querySelector('a');
    var activeItem = cls('PageSidebarItem-isActiveItem');
    var activeParent = cls('PageSidebarItem-isActiveParentLink');
    var activeLink = cls('PageSidebarItem-isActiveLink');
    if (activeItem) item.classList.toggle(activeItem, on);
    if (activeParent) a.classList.toggle(activeParent, on);
    if (activeLink) a.classList.toggle(activeLink, on);
  }

  // Sidebar: "Playlist Songs" below Wanted's Missing and Cutoff Unmet. Lidarr shows Wanted's entries
  // only on its own Wanted pages (on ours it opens Library's): there they are put in as well.
  var WANTED_CHILDREN = [['/wanted/missing', 'Missing'], ['/wanted/cutoffunmet', 'Cutoff Unmet'], ['/wanted/playlists', 'Playlist Songs']];

  function ensureWantedSidebarChild() {
    var sidebar = q('PageSidebar-sidebar');
    var itemCls = cls('PageSidebarItem-item');
    var childCls = cls('PageSidebarItem-childLink');
    var linkCls = cls('PageSidebarItem-link');
    if (!sidebar || !itemCls || !childCls || !linkCls) return;
    var parentLink = Array.prototype.filter.call(sidebar.querySelectorAll('a[href="' + urlBase + '/wanted/missing"]'), function (a) {
      return !a.classList.contains(childCls) && !a.closest('.av-side-child');
    })[0];
    var item = parentLink && parentLink.closest('.' + itemCls);
    if (!item) return;
    var on = isWantedSongsPage();
    var activeItem = cls('PageSidebarItem-isActiveItem');
    var activeParent = cls('PageSidebarItem-isActiveParentLink');
    var activeLink = cls('PageSidebarItem-isActiveLink');
    var noIcon = cls('PageSidebarItem-noIcon');
    var lidarrOwn = item.querySelectorAll(':scope > .' + itemCls + ':not(.av-side-child) > a.' + childCls).length > 0;
    // Wanted open: Lidarr's entries (its pages) or all ours (our page); closed: none.
    var want = on && !lidarrOwn ? WANTED_CHILDREN : lidarrOwn ? WANTED_CHILDREN.slice(2) : [];
    var have = item.querySelectorAll(':scope > .av-side-child');
    // React adds Lidarr's entries after ours when Wanted opens: ours go back to the end.
    if (have.length !== want.length || (have.length && item.lastElementChild !== have[have.length - 1]) ||
        Array.prototype.some.call(have, function (el, i) { return el.getAttribute('data-av-path') !== want[i][0]; })) {
      Array.prototype.forEach.call(have, function (el) { el.remove(); });
      want.forEach(function (w) {
        var div = document.createElement('div');
        div.className = itemCls + ' av-side-child';
        div.setAttribute('data-av-path', w[0]);
        div.innerHTML = '<a class="' + [childCls, linkCls, cls('Link-link'), cls('Link-to')].filter(Boolean).join(' ') + '" href="' + esc(urlBase + w[0]) + '"><span class="' + (noIcon || '') + '">' + esc(w[1]) + '</span></a>';
        div.firstChild.addEventListener('click', function (e) {
          if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey) return;
          e.preventDefault();
          if (relPath() !== w[0]) navigate(w[0]);
        });
        item.appendChild(div);
      });
    }
    Array.prototype.forEach.call(item.querySelectorAll(':scope > .av-side-child > a'), function (a) {
      if (activeLink) a.classList.toggle(activeLink, on && a.getAttribute('href') === urlBase + '/wanted/playlists');
    });
    // On our page Wanted is the open entry; elsewhere Lidarr's own state is left alone.
    if (on || item.hasAttribute('data-av-act')) {
      if (on) item.setAttribute('data-av-act', ''); else item.removeAttribute('data-av-act');
      if (activeItem) item.classList.toggle(activeItem, on);
      if (activeParent) parentLink.classList.toggle(activeParent, on);
    }
  }

  function plButton(id, icon, label, tip) {
    return '<a id="' + id + '" class="av-pl-btn ' + cls('PageToolbarButton-toolbarButton') + '" title="' + esc(tip || label) + '">' +
      '<span class="av-pl-icon">' + PL_ICONS[icon] + '</span>' +
      '<div class="' + cls('PageToolbarButton-labelContainer') + '"><div class="' + cls('PageToolbarButton-label') + '">' + esc(label) + '</div></div></a>';
  }

  function plEnsureStyle() {
    if (document.getElementById('av-pl-style')) return;
    var sidebar = cls('PageSidebar-sidebarContainer');
    var hide = sidebar ? ':not(.' + sidebar + ')' : ':not(:first-child)';
    var css = [
      '.av-pl-on > :not(#av-pl-root)' + hide + '{display:none !important}',
      '#av-pl-root{display:flex;flex-direction:column;flex:1 1 auto;min-width:0;min-height:0;overflow:hidden;overflow:clip;color:var(--textColor,#ccc)}',
      '#av-pl-root .av-pl-toolbar{display:flex;justify-content:space-between;align-items:center;flex:0 0 auto;overflow-x:auto;overflow-y:hidden}',
      '#av-pl-root .av-pl-tb{display:flex;align-items:center}',
      '#av-pl-root .av-pl-btn{cursor:pointer;user-select:none}',
      '#av-pl-root .av-pl-btn.av-pl-busy{opacity:.5;pointer-events:none}',
      '#av-pl-root .av-pl-btn.av-pl-busy .av-pl-icon svg{animation:av-pl-spin 1s linear infinite}',
      '@keyframes av-pl-spin{to{transform:rotate(360deg)}}',
      '#av-pl-root .av-pl-icon{display:flex;justify-content:center;align-items:center;height:21px;font-size:21px}',
      '#av-pl-root .av-pl-sep{width:1px;height:40px;margin:0 10px;background:currentColor;opacity:.25}',
      '#av-pl-body{flex:1 0 1px;min-height:0;overflow-y:auto;overflow-x:hidden;padding:20px;scrollbar-width:thin;scrollbar-color:var(--scrollbarBackgroundColor) transparent}',
      '.av-pl-note{padding:15px;margin-bottom:20px;border:1px solid var(--borderColor,#555);border-radius:4px;background:var(--cardBackgroundColor,rgba(255,255,255,.03));line-height:1.6}',
      '.av-pl-note.av-pl-err{border-color:var(--dangerColor,#f05050)}',
      // Side by side where the page is wide enough: one card per row left most of it empty.
      '.av-pl-list{display:grid;grid-template-columns:repeat(auto-fill,minmax(min(100%,460px),1fr));gap:12px}',
      '.av-pl-fold{display:inline-flex;align-items:center;gap:8px;background:none;border:0;padding:0;color:inherit;font:inherit;cursor:pointer}',
      '.av-pl-fold svg{width:14px;height:14px;transition:transform 150ms}.av-pl-fold[aria-expanded="false"] svg{transform:rotate(-90deg)}',
      '.av-pl-fold:hover{color:var(--linkHoverColor,#5d9cec)}',
      '.av-pl-section{margin:26px 0 8px;font-weight:400}',
      '.av-pl-card{display:flex;gap:15px;align-items:center;padding:12px;border-radius:4px;background:var(--cardBackgroundColor,rgba(255,255,255,.04));',
      '  box-shadow:0 0 10px 1px var(--cardShadowColor,rgba(0,0,0,.15));cursor:pointer;color:inherit;text-decoration:none}',
      '.av-pl-card:hover{background:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.07))}',
      '.av-pl-cover{flex:0 0 auto;width:80px;height:80px;border-radius:3px;object-fit:cover;background:rgba(127,127,127,.2);display:flex;align-items:center;justify-content:center;font-size:32px;color:rgba(127,127,127,.6)}',
      '.av-pl-cover.av-pl-big{width:160px;height:160px;font-size:64px}',
      '.av-pl-main{flex:1 1 auto;min-width:0}',
      '.av-pl-title{font-size:18px;font-weight:300;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}',
      '.av-pl-big-title{font-size:30px;font-weight:300}',
      '.av-pl-monitor{background:none;border:0;padding:0;margin-right:10px;color:inherit;cursor:pointer;vertical-align:baseline}',
      '.av-pl-monitor svg{width:.75em;height:.9em}.av-pl-monitor:hover{color:var(--linkHoverColor,#5d9cec)}',
      '.av-pl-sub{font-size:13px;opacity:.7;margin-top:2px}',
      '.av-pl-bar{display:flex;height:8px;border-radius:4px;overflow:hidden;background:rgba(127,127,127,.2);margin:8px 0 6px;max-width:600px}',
      '.av-pl-bar > span{display:block;height:100%}',
      '.av-pl-st{display:inline-block;vertical-align:-3px}.av-pl-st svg{display:block;width:16px;height:16px}',
      '.av-pl-st-ok{color:var(--successColor,#27c24c)}.av-pl-st-missing{color:var(--warningColor,#ffa500)}',
      '.av-pl-st-none,.av-pl-st-busy{color:var(--primaryColor,#5d9cec)}.av-pl-st-bad{color:var(--dangerColor,#f05050)}',
      '.av-pl-st-off{color:var(--disabledColor,#999)}',
      '#av-pl-table .av-pl-stcell{overflow:visible}',
      '.av-pl-k-ok{background:var(--successColor,#27c24c)}',
      '.av-pl-k-missing{background:var(--warningColor,#ffa500)}',
      '.av-pl-k-none{background:var(--primaryColor,#5d9cec)}',
      '.av-pl-k-bad{background:var(--dangerColor,#f05050)}',
      '.av-pl-k-off{background:var(--disabledColor,#999)}',
      '.av-pl-counts{display:flex;flex-wrap:wrap;gap:4px 14px;font-size:13px}',
      '.av-pl-jf{font-size:13px;margin-top:4px;opacity:.85}',
      '.av-pl-jf.av-pl-jf-err{color:var(--dangerColor,#f05050);opacity:1}',
      '.av-pl-head{display:flex;gap:20px;align-items:flex-end;margin-bottom:20px}',
      '.av-pl-desc{margin-top:6px;font-size:14px;opacity:.8;max-width:800px}',
      '#av-pl-table-wrap{overflow-x:auto}',
      '#av-pl-table{width:100%;border-collapse:collapse;font-size:14px}',
      '#av-pl-table th{padding:8px;text-align:left;font-weight:bold;white-space:nowrap}',
      '#av-pl-table td{padding:8px;border-top:1px solid var(--borderColor,#555);line-height:1.5;white-space:nowrap;max-width:240px;overflow:hidden;text-overflow:ellipsis}',
      '#av-pl-table tbody tr:hover{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.05))}',
      '#av-pl-table .av-pl-num{text-align:right;width:1%;opacity:.7}',
      '#av-pl-table a{color:var(--linkColor,#5d9cec);text-decoration:none}',
      '#av-pl-table a:hover{text-decoration:underline}',
      '.av-pl-meta{opacity:.6;font-size:12px}',
      '#av-pl-root a.av-pl-link{color:var(--linkColor,#5d9cec);cursor:pointer;text-decoration:none}',
      '#av-pl-root a.av-pl-link:hover{text-decoration:underline}',
      '#av-pl-root .av-pl-alert{line-height:1.6}',
      '#av-pl-root .av-pl-btn.av-pl-active{color:var(--primaryColor,#5d9cec)}',
      '#av-pl-root .av-pl-btn.av-pl-disabled{opacity:.4;pointer-events:none}',
      '#av-pl-table th{cursor:pointer;user-select:none}',
      '.av-lk-bar{display:flex;gap:8px;margin:10px 0}',
      '.av-lk-bar input{flex:1;min-width:0}',
      '.av-lk-list{max-height:45vh;overflow-y:auto}',
      '.av-lk-row{display:block;width:100%;padding:8px;border:0;border-top:1px solid var(--borderColor,#555);background:none;color:inherit;text-align:left;font:inherit;cursor:pointer}',
      '.av-lk-row:hover{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.07))}',
      '.av-lk-close{color:var(--successColor,#27c24c)}',
      // The searches end the row, side by side; they stay in sight when the table is wider than the page.
      '#av-pl-table .av-pl-acts{position:sticky;right:0;width:1%;text-align:right;overflow:visible;background:var(--pageBackground,#202020)}',
      '.av-pl-songbtn{display:inline-block;background:none;border:0;padding:2px 6px;color:inherit;cursor:pointer;vertical-align:middle}',
      '.av-pl-songbtn svg{width:14px;height:14px;display:block}.av-pl-songbtn:hover{color:var(--linkHoverColor,#5d9cec)}',
      '.av-pl-songbtn:disabled{opacity:.35;cursor:default;color:inherit}',
      '#av-pl-table th .av-arrow{margin-left:6px;font-size:10px}',
      '.av-pl-shown{margin-bottom:8px;font-size:13px;color:var(--helpTextColor,#909293)}',
      '#av-plq{margin-bottom:20px}',
      '#av-plq:empty{display:none}',
      '#av-plq .av-plq-head{display:flex;align-items:baseline;gap:12px;margin-bottom:6px;font-size:16px}',
      '#av-plq .av-plq-head > a{margin-left:auto;font-size:13px}',
      '#av-plq .av-plq-head > .av-plq-rm ~ a{margin-left:0}',
      '#av-plq .av-plq-sel{width:20px}',
      '#av-plq .av-plq-wrap{overflow-x:auto}',
      '#av-plq .av-plq-table{width:100%;border-collapse:collapse;font-size:14px}',
      '#av-plq th{padding:8px;text-align:left;font-weight:bold;white-space:nowrap}',
      '#av-plq td{padding:8px;border-top:1px solid var(--borderColor,#555);line-height:1.5;white-space:nowrap;max-width:300px;overflow:hidden;text-overflow:ellipsis}',
      '#av-plq tbody tr:hover{background-color:var(--tableRowHoverBackgroundColor,rgba(255,255,255,.05))}',
      '#av-plq a{color:var(--linkColor,#5d9cec);text-decoration:none;cursor:pointer}',
      '#av-plq a:hover{text-decoration:underline}',
      '#av-plq .av-dl{color:#fff;max-width:280px}',
      '#av-plq .av-dl > span:last-child{overflow:hidden;text-overflow:ellipsis}',
      '#av-plq .av-plq-more{margin-top:6px;font-size:13px}',
      '.av-plf{display:flex;gap:20px;margin-bottom:16px}.av-plf-label{flex:0 0 110px;text-align:right;font-weight:bold;line-height:35px}',
      '.av-plf-field{flex:1;min-width:0}.av-plf-field select,.av-plf-field input[type=text]{box-sizing:border-box;width:100%;height:35px;padding:0 10px;' +
        'border:1px solid var(--inputBorderColor,#dde6e9);border-radius:4px;background:var(--inputBackgroundColor,#333);color:inherit}',
      '.av-tags{display:flex;flex-wrap:wrap;align-items:center;gap:4px;box-sizing:border-box;min-height:35px;padding:3px 6px;cursor:text;' +
        'border:1px solid var(--inputBorderColor,#dde6e9);border-radius:4px;background:var(--inputBackgroundColor,#333)}',
      '.av-tags .av-tag{display:inline-flex;align-items:center;gap:4px;margin:0}',
      '.av-tag-x{background:none;border:0;padding:0 0 0 2px;color:inherit;font-size:14px;line-height:1;cursor:pointer;opacity:.8}.av-tag-x:hover{opacity:1}',
      '.av-plf-field .av-tags .av-tags-in{flex:1 0 80px;min-width:80px;height:27px;border:0;outline:0;padding:0 4px;background:transparent;color:inherit}',
      '.av-plf-field input[type=checkbox]{width:20px;height:20px;margin:7px 0}.av-plf-help{margin-top:4px;font-size:13px;opacity:.7}',
      '@media (max-width:768px){.av-plf{flex-direction:column;gap:4px}.av-plf-label{flex:none;text-align:left;line-height:normal}}',
      '@media (max-width:768px){#av-pl-body{padding:10px}#av-pl-root .av-pl-btn > div{display:none}' +
        '.av-pl-head{flex-direction:column;align-items:flex-start}.av-pl-cover.av-pl-big{width:120px;height:120px}.av-pl-big-title{font-size:24px}}'
    ];
    var el = document.createElement('style');
    el.id = 'av-pl-style';
    el.textContent = css.join('\n');
    document.head.appendChild(el);
  }

  function plMount() {
    var main = q('Page-main');
    if (!main) return;
    ensureStyle();
    plEnsureStyle();
    var root = document.getElementById('av-pl-root');
    if (!root) {
      root = document.createElement('div');
      root.id = 'av-pl-root';
      root.className = cls('PageContent-content');
      root.innerHTML = '<div class="av-pl-toolbar ' + cls('PageToolbar-toolbar') + '"></div><div id="av-pl-body"></div>';
      root.addEventListener('click', plClick);
      main.appendChild(root);
      pl.path = '';
    } else if (root.parentNode !== main) {
      main.appendChild(root);
    }
    if (!main.classList.contains('av-pl-on')) main.classList.add('av-pl-on');
    plTitle();
    var path = relPath();
    if (path !== pl.path) {
      pl.path = path;
      pl.wanted = isWantedSongsPage();
      pl.detailId = pl.wanted ? null : plPathId();
      if (pl.detail && pl.detail.spotifyId !== pl.detailId) pl.detail = null;
      document.getElementById('av-pl-body').scrollTop = 0;
      plRender();
      plLoad();
    }
    if (!pl.timer) {
      // Keeps the counts current while the page is open (imports, syncs).
      pl.timer = setInterval(function () {
        var active = pl.wanted ? pl.songs && pl.songs.some(plSearching) : pl.detail && pl.detail.tracks.some(plSearching);
        if (!document.hidden && Date.now() - pl.loadedAt > (active ? 4000 : 25000)) plLoad();
      }, 5000);
    }
  }

  // Lidarr titles the page it thinks is shown ("MIA - Lidarr", its not-found page): ours instead.
  function plTitle() {
    var name = pl.wanted ? 'Playlist Songs' : pl.detailId ? (pl.detail && pl.detail.name) || 'Playlist' : 'Playlists';
    var suffix = / - [^-]+$/.exec(document.title);
    var title = name + (suffix ? suffix[0] : ' - Lidarr');
    if (document.title !== title) document.title = title;
  }

  function plUnmount() {
    var root = document.getElementById('av-pl-root');
    if (pl.timer) { clearInterval(pl.timer); pl.timer = 0; }
    if (root) root.remove();
    document.querySelectorAll('.av-pl-on').forEach(function (el) { el.classList.remove('av-pl-on'); });
    pl.path = '';
  }

  function plLoad() {
    // A load asked for while one runs (another playlist opened) follows it.
    if (pl.loading) { pl.again = true; return; }
    pl.loading = true;
    pl.again = false;
    var id = pl.detailId;
    var wanted = pl.wanted;
    if (wanted) {
      pluginApi('playlist-songs?kind=wanted').then(okOrThrow).then(function (r) { return r.json(); })
        .then(function (j) { pl.songs = j.songs; pl.error = null; })
        .catch(function (e) { pl.error = e.message || String(e); })
        .then(function () {
          pl.loading = false;
          pl.loadedAt = Date.now();
          if (pl.again || !pl.wanted) { if (isPlPage()) plLoad(); return; }
          if (isWantedSongsPage()) plRender();
        });
      return;
    }
    var calls = [pluginApi('playlists').then(okOrThrow).then(function (r) { return r.json(); })];
    if (id) calls.push(pluginApi('playlist?id=' + encodeURIComponent(id)).then(function (r) {
      if (r.status === 404) return null;
      return Promise.resolve(okOrThrow(r)).then(function (x) { return x.json(); });
    }));
    Promise.all(calls).then(function (res) {
      pl.overview = res[0];
      if (id === pl.detailId) pl.detail = id ? res[1] : null;
      pl.error = null;
    }).catch(function (e) {
      pl.error = e.message || String(e);
    }).then(function () {
      pl.loading = false;
      pl.loadedAt = Date.now();
      if (pl.again || id !== pl.detailId || pl.wanted) { if (isPlPage()) plLoad(); return; }
      if (isPlaylistsPage()) plRender();
    });
  }

  function plRender() {
    var root = document.getElementById('av-pl-root');
    if (!root) return;
    if (pl.wanted) { plRenderWanted(root); return; }
    var detail = !!pl.detailId;
    root.querySelector('.av-pl-toolbar').innerHTML =
      '<div class="av-pl-tb">' +
        (detail ? plButton('av-pl-back', 'back', 'Playlists', 'Back to all playlists') + '<div class="av-pl-sep"></div>' : '') +
        plButton('av-pl-sync', 'sync', 'Sync', detail ? 'Read this playlist from Spotify again' : 'Read the playlists from Spotify again') +
        plButton('av-pl-refresh', 'refresh', 'Refresh', 'Scan the music folders for new and deleted files, then update the songs here and in Jellyfin') +
        (detail ? plButton('av-pl-search', 'search', 'Search Missing', 'Download every song that is missing or not in Lidarr: each on its own from slskd, else the whole album through your indexers (keeping only the playlist songs of a playlist-only album). Albums not in Lidarr yet are added first, unmonitored.') : '') +
        // Nothing is downloaded for a "This Is" playlist, so it has nothing to set.
        (detail && pl.detail && !pl.detail.thisIs ? '<div class="av-pl-sep"></div>' + plButton('av-pl-edit', 'edit', 'Edit', 'Monitored, quality profile, root folder and tags of this playlist, or delete it') : '') +
      '</div>' +
      '<div class="av-pl-tb">' +
        (detail ? plButton('av-pl-sort', 'sort', 'Sort') + plButton('av-pl-filter', 'filter', 'Filter') : '') +
      '</div>';
    var searchBtn = root.querySelector('#av-pl-search');
    if (searchBtn && !(pl.detail && plmSearchable(pl.detail.tracks).length)) searchBtn.classList.add('av-pl-disabled');
    plRenderBody(root, detail ? plDetailHtml() : plOverviewHtml());
  }

  // Busy buttons, the filter's state, the title and the page body (keeping its scroll position).
  function plRenderBody(root, html) {
    var filterBtn = root.querySelector('#av-pl-filter');
    if (filterBtn) filterBtn.classList.toggle('av-pl-active', prefs[plPref('Filter')] !== 'all');
    Object.keys(pl.busy).forEach(function (k) {
      var b = root.querySelector('#av-pl-' + k);
      if (b && pl.busy[k]) b.classList.add('av-pl-busy');
    });
    plTitle();
    var body = document.getElementById('av-pl-body');
    var top = body.scrollTop;
    body.innerHTML = html;
    body.scrollTop = top;
  }

  function plRenderWanted(root) {
    var songs = pl.songs || [];
    root.querySelector('.av-pl-toolbar').innerHTML =
      '<div class="av-pl-tb">' +
        plButton('av-pl-search', 'search', 'Search Missing', 'Download every song of all playlists that is missing or not in Lidarr: each on its own from slskd, else the whole album through your indexers (keeping only the playlist songs of a playlist-only album). Albums not in Lidarr yet are added first, unmonitored.') +
      '</div>' +
      '<div class="av-pl-tb">' + plButton('av-pl-sort', 'sort', 'Sort') + plButton('av-pl-filter', 'filter', 'Filter') +
      '</div>';
    if (!plmSearchable(songs).length) root.querySelector('#av-pl-search').classList.add('av-pl-disabled');
    plRenderBody(root, plWantedHtml());
  }

  function plWantedHtml() {
    if (!pl.songs) {
      return pl.error ? plNote('Unable to load the playlist songs: ' + esc(pl.error), 'danger') : '<div class="av-message">Loading playlist songs…</div>';
    }
    var html = pl.error ? plNote('Unable to load the playlist songs: ' + esc(pl.error), 'danger') : '';
    if (!pl.songs.length) {
      return html + plNote('Every song of your playlists is downloaded (or Spotify doesn\'t offer it); "This Is" playlists count only when monitored. <a class="av-pl-link" data-nav="/playlists">Playlists</a>', 'info');
    }
    var counts = {};
    pl.songs.forEach(function (t) { counts[t.status] = (counts[t.status] || 0) + 1; });
    var shown = plFiltered(pl.songs);
    html += '<div class="av-pl-shown">' + plural(pl.songs.length, 'song') + ' of your playlists not downloaded: ' +
      PL_ORDER.filter(function (k) { return counts[k]; }).map(function (k) { return counts[k] + ' ' + PL_STATUS[k][0].replace(/^\w/, function (c) { return c.toLowerCase(); }); }).join(', ') +
      ' ("This Is" playlists only when monitored)' +
      (shown.length < pl.songs.length ? ' · ' + shown.length + ' shown · <a class="av-pl-link" data-pl-clear>Show all</a>' : '') + '</div>';
    if (!shown.length) return html + '<div class="av-message">No songs match the filter. <a class="av-pl-link" data-pl-clear>Show all</a></div>';
    return html + plTableHtml(shown);
  }

  function plCountsBar(counts, total) {
    if (!total) return '<div class="av-pl-bar"></div>';
    return '<div class="av-pl-bar">' + PL_ORDER.map(function (k) {
      var n = counts[k] || 0;
      return n ? '<span class="av-pl-k-' + PL_STATUS[k][1] + '" style="width:' + (100 * n / total) + '%" title="' + esc(PL_STATUS[k][0] + ': ' + n) + '"></span>' : '';
    }).join('') + '</div>';
  }

  function plCountsText(counts) {
    return '<div class="av-pl-counts">' + PL_ORDER.filter(function (k) { return counts[k]; }).map(function (k) {
      return '<span title="' + esc(PL_STATUS[k][0] + ': ' + PL_STATUS[k][2]) + '">' + plIcon(PL_STATUS[k][1]) + ' ' + counts[k] + '</span>';
    }).join('') + '</div>';
  }

  function plTotal(counts) {
    return Object.keys(counts || {}).reduce(function (s, k) { return s + counts[k]; }, 0);
  }

  function plAgo(iso) {
    if (!iso) return 'never';
    var s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return Math.round(s / 60) + ' min ago';
    if (s < 86400) return Math.round(s / 3600) + ' h ago';
    return Math.round(s / 86400) + ' days ago';
  }

  function plJellyfinLine(p, listHasJellyfin) {
    var j = p.jellyfin || {};
    if (!listHasJellyfin) return '';
    if (j.error) return '<div class="av-pl-jf av-pl-jf-err" title="' + esc(j.error) + '">Jellyfin: ' + esc(j.error) + '</div>';
    var unseen = j.notFound ? '<span title="Files on disk that Jellyfin doesn\'t list yet: not scanned yet, or a wrong path mapping in the list\'s settings.">' +
      plural(j.notFound, 'file') + ' not in Jellyfin yet</span>' : '';
    if (!j.playlistId) return '<div class="av-pl-jf">Jellyfin: ' + (unseen || 'made once a song is on disk') + '</div>';
    return '<div class="av-pl-jf">Jellyfin: ' + plural(j.tracks, 'track') + ', updated ' + esc(plAgo(j.syncedAt)) +
      (unseen ? ' · ' + unseen : '') + '</div>';
  }

  function plCover(p, big) {
    return p.imageUrl
      ? '<img class="av-pl-cover' + (big ? ' av-pl-big' : '') + '" src="' + esc(p.imageUrl) + '" alt="" loading="lazy" referrerpolicy="no-referrer">'
      : '<div class="av-pl-cover' + (big ? ' av-pl-big' : '') + '">♪</div>';
  }

  function plListHasJellyfin(listId) {
    var lists = (pl.overview && pl.overview.lists) || [];
    return lists.some(function (l) { return l.id === listId && l.jellyfin; });
  }

  function plOverviewHtml() {
    var o = pl.overview;
    if (!o) return pl.error ? plNote('Unable to load playlists: ' + esc(pl.error), 'danger') : '<div class="av-message">Loading playlists…</div>';
    var html = pl.error ? plNote('Unable to load playlists: ' + esc(pl.error), 'danger') : '';
    if (!o.lists.length) {
      html += plNote((o.playlists.length ? 'There is no Spotify Playlists (AlbumManager) list any more, so these playlists aren\'t synced.' : 'No playlists are synced yet.') + ' Add a <b>Spotify Playlists (AlbumManager)</b> list in ' +
        '<a class="av-pl-link" data-nav="/settings/importlists">Settings → Import Lists</a>: paste links to public playlists there ' +
        '(read with your own free Spotify app from developer.spotify.com), or sign in to Spotify and pick your playlists, ' +
        'and keep <i>Enable Automatic Add</i> on (that is what lets Lidarr sync it). Unlike Lidarr\'s own Spotify Playlists list, it adds the songs, not their whole albums. ' +
        'Turn off any of Lidarr\'s own Spotify Playlists lists for the same playlists.', o.playlists.length ? 'warning' : 'info');
      if (!o.playlists.length) return html;
    }
    var off = o.lists.filter(function (l) { return !l.enabled; });
    if (off.length) {
      html += plNote(esc(off.map(function (l) { return l.name; }).join(', ')) +
        ': <i>Enable Automatic Add</i> is off, so Lidarr doesn\'t sync ' + (off.length > 1 ? 'these lists' : 'this list') + '.', 'warning');
    }
    if (!o.playlists.length) {
      return html + '<div class="av-message">Nothing synced yet: press <b>Sync</b>.</div>';
    }
    if (!o.jellyfin) {
      html += plNote('To have these playlists in Jellyfin too, add an <b>Emby / Jellyfin</b> connection in ' +
        '<a class="av-pl-link" data-nav="/settings/connect">Settings → Connect</a> (with an API key from Jellyfin → Dashboard → API Keys). ' +
        'The playlist list\'s settings say which Jellyfin user gets them, and map paths when Jellyfin sees the music elsewhere.');
    }
    var sorted = o.playlists.slice().sort(function (a, b) { return byText(a.name || '', b.name || ''); });
    function cards(list) {
      return '<div class="av-pl-list">' + list.map(function (p) {
      var total = plTotal(p.counts);
      return '<a class="av-pl-card" href="' + esc(urlBase + '/playlists/' + encodeURIComponent(p.spotifyId)) + '" data-nav="/playlists/' + esc(encodeURIComponent(p.spotifyId)) + '">' +
        plCover(p) +
        '<div class="av-pl-main">' +
          '<div class="av-pl-title">' + plMonitorButton(p) + esc(p.name) + '</div>' +
          '<div class="av-pl-sub">' + plural(total, 'track') + (p.owner ? ' · by ' + esc(p.owner) : '') + ' · ' + (p.syncedAt || p.syncError ? 'read from Spotify ' + esc(plAgo(p.syncedAt)) : 'reading from Spotify…') +
            (o.lists.length > 1 && p.listName ? ' · ' + esc(p.listName) : '') + '</div>' +
          plCountsBar(p.counts, total) + plCountsText(p.counts) +
          (p.syncError ? '<div class="av-pl-jf av-pl-jf-err">Last sync failed: ' + esc(p.syncError) + '</div>' : '') +
          plJellyfinLine(p, plListHasJellyfin(p.listId)) +
        '</div></a>';
      }).join('') + '</div>';
    }
    var own = sorted.filter(function (p) { return !p.thisIs; });
    var thisIs = sorted.filter(function (p) { return p.thisIs; });
    html += cards(own);
    if (thisIs.length) {
      var folded = prefs.plThisIsFolded === true;
      html += '<h3 class="av-pl-section"><button type="button" class="av-pl-fold" data-pl-fold aria-expanded="' + !folded + '" title="' + (folded ? 'Show' : 'Hide') + ' them">' +
        '<svg viewBox="0 0 16 16" fill="currentColor"><path d="M2 5l6 6 6-6z"/></svg>"This Is" playlists of your followed artists (' + thisIs.length + ')</button></h3>' +
        (folded ? '' : '<div class="av-pl-shown">Spotify\'s own, found by the plugin. They are synced to Jellyfin as playlists of the songs you have, and shown on the artist\'s page by the Hide Tagged plugin. Their songs are downloaded only when you search them or monitor the playlist.</div>' +
        cards(thisIs));
    }
    return html;
  }

  // The album's name without "(Original Game Soundtrack)" and the like, and its first artist; for a
  // soundtrack just the name, as MusicBrainz often credits someone else.
  // The bookmark in front of a playlist's name, as on Lidarr's artists and albums.
  function plMonitorButton(p) {
    var tip = p.monitored ? 'Monitored: its songs are added and searched by themselves. Click to unmonitor.'
      : 'Unmonitored. Click to monitor: its songs, also new ones, are added and searched by themselves.';
    return '<button type="button" class="av-pl-monitor" data-pl-monitor="' + esc(p.spotifyId) + '" data-on="' + (p.monitored ? 1 : 0) +
      '" aria-pressed="' + !!p.monitored + '" title="' + tip + '">' + HIDE_ICONS[p.monitored ? 'monitored' : 'unmonitored'] + '</button>';
  }

  function plMonitor(button) {
    var id = button.getAttribute('data-pl-monitor');
    var on = button.getAttribute('data-on') !== '1';
    button.disabled = true;
    pluginApi('playlist-monitor', { spotifyId: id, monitored: on }).then(okOrThrow)
      .then(function () {
        ((pl.overview && pl.overview.playlists) || []).concat(pl.detail ? [pl.detail] : [])
          .forEach(function (p) { if (p.spotifyId === id) p.monitored = on; });
        toast(on ? 'Playlist monitored: missing songs are being added and searched' : 'Playlist unmonitored');
        plRender();
        setTimeout(function () { pl.loadedAt = 0; plLoad(); }, 5000);
      })
      .catch(function (e) { button.disabled = false; toast('Changing the playlist failed: ' + (e.message || e), 'error'); });
  }

  // A tag field like Lidarr's: the tags as labels, typed ones added with Enter, a comma or Tab, the
  // existing ones suggested.
  function tagChip(t) {
    return '<span class="av-tag ' + [cls('Label-label'), cls('Label-info'), cls('Label-medium')].filter(Boolean).join(' ') + '" data-tag="' + esc(t) + '">' +
      esc(t) + '<button type="button" class="av-tag-x" aria-label="Remove ' + esc(t) + '" title="Remove">×</button></span>';
  }
  function tagInputHtml(values, known) {
    return '<div class="av-tags">' + values.map(tagChip).join('') +
      '<input type="text" class="av-tags-in" list="av-tags-known" autocomplete="off" aria-label="Tags">' +
      '<datalist id="av-tags-known">' + known.map(function (k) { return '<option value="' + esc(k) + '">'; }).join('') + '</datalist></div>';
  }
  function tagsOf(box) {
    var list = Array.prototype.map.call(box.querySelectorAll('.av-tag'), function (c) { return c.getAttribute('data-tag'); });
    return list.concat(box.querySelector('.av-tags-in').value.split(','));
  }
  function wireTagInput(box) {
    if (!box) return;
    var input = box.querySelector('.av-tags-in');
    var known = Array.prototype.map.call(box.querySelectorAll('datalist option'), function (o) { return o.value; });
    function add() {
      input.value.split(',').forEach(function (t) {
        t = t.trim().toLowerCase().replace(/\s+/g, '-');
        if (!t || box.querySelector('.av-tag[data-tag="' + CSS.escape(t) + '"]')) return;
        input.insertAdjacentHTML('beforebegin', tagChip(t));
      });
      input.value = '';
    }
    input.addEventListener('keydown', function (e) {
      if ((e.key === 'Enter' || e.key === ',' || (e.key === 'Tab' && input.value.trim())) && !e.isComposing) { e.preventDefault(); add(); }
      else if (e.key === 'Backspace' && !input.value) { var last = box.querySelectorAll('.av-tag'); if (last.length) last[last.length - 1].remove(); }
    });
    // A suggestion picked from the list is taken at once.
    input.addEventListener('input', function (e) {
      if ((!e.inputType || e.inputType === 'insertReplacementText') && known.indexOf(input.value) !== -1) add();
    });
    input.addEventListener('blur', add);
    box.addEventListener('click', function (e) {
      var x = e.target.closest('.av-tag-x');
      if (x) { x.parentNode.remove(); input.focus(); return; }
      if (e.target === box) input.focus();
    });
  }

  // The playlist's Edit window, like Lidarr's Edit of an artist.
  function plEdit() {
    var p = pl.detail;
    if (!p || document.querySelector('.av-modal-bg')) return;
    var get = function (path) { return api('GET', path).then(function (r) { return r.json(); }); };
    Promise.all([get('/qualityprofile'), get('/rootfolder'), get('/tag'), get('/importlist')]).then(function (res) {
      var profiles = res[0], folders = res[1], tags = res[2];
      var list = res[3].filter(function (l) { return l.id === p.listId; })[0] || {};
      var named = function (items, id) { return (items.filter(function (i) { return i.id === id; })[0] || {}).name; };
      var listTags = (list.tags || []).map(function (id) { return (tags.filter(function (t) { return t.id === id; })[0] || {}).label; }).filter(Boolean);
      var option = function (value, label, chosen) {
        return '<option value="' + esc(String(value)) + '"' + (chosen ? ' selected' : '') + '>' + esc(label) + '</option>';
      };
      var row = function (label, field, help) {
        return '<div class="av-plf"><div class="av-plf-label">' + label + '</div><div class="av-plf-field">' + field +
          (help ? '<div class="av-plf-help">' + help + '</div>' : '') + '</div></div>';
      };
      var dlg = openDialog({
        title: 'Edit - ' + p.name,
        body: row('Monitored', '<input type="checkbox" name="monitored"' + (p.monitored ? ' checked' : '') + '>',
            'Add and search the songs of this playlist by itself, new ones too') +
          row('Quality Profile', '<select name="profile">' + option(0, 'As the list (' + (named(profiles, list.qualityProfileId) || 'not set') + ')', !p.qualityProfileId) +
            profiles.map(function (q) { return option(q.id, q.name, q.id === p.qualityProfileId); }).join('') + '</select>') +
          row('Root Folder', '<select name="folder">' + option('', 'As the list (' + (list.rootFolderPath || 'not set') + ')', !p.rootFolderPath) +
            folders.map(function (f) { return option(f.path, f.path, f.path === p.rootFolderPath); }).join('') + '</select>') +
          row('Tags', tagInputHtml(p.tags || [], tags.map(function (t) { return t.label; })),
            listTags.length ? 'Besides the list\'s: ' + esc(listTags.join(', ')) : '') +
          '<div class="av-plf-help">Quality profile, root folder and tags apply to artists this playlist adds from now on. ' +
            'Artists already in Lidarr keep theirs.</div>',
        foot: actionButton('delete', 'Delete', 'danger') + actionButton('cancel', 'Cancel', 'default') + actionButton('save', 'Save', 'default'),
        onAction: function (action, d) {
          // The confirmation takes this window's place.
          if (action === 'delete') { d.close(); plDelete(); return; }
          if (action !== 'save') return;
          var field = function (name) { return d.el.querySelector('[name="' + name + '"]'); };
          d.busy = true;
          pluginApi('playlist-edit', {
            spotifyId: p.spotifyId,
            monitored: field('monitored').checked,
            qualityProfileId: Number(field('profile').value),
            rootFolderPath: field('folder').value,
            tags: tagsOf(d.el.querySelector('.av-tags'))
          }).then(okOrThrow).then(function () {
            d.close();
            toast('Playlist saved');
            pl.loadedAt = 0;
            plLoad();
          }).catch(function (e) {
            d.busy = false;
            toast('Saving the playlist failed: ' + (e.message || e), 'error');
          });
        }
      });
      // On the left, as in Lidarr's windows.
      dlg.el.querySelector('.av-modal-foot [data-action="delete"]').style.marginRight = 'auto';
      wireTagInput(dlg.el.querySelector('.av-tags'));
    }).catch(function (e) { toast('Unable to open Edit: ' + (e.message || e), 'error'); });
  }

  // Delete: the playlist leaves its import list; the sync that follows drops it here and in Jellyfin.
  function plDelete() {
    var p = pl.detail;
    if (!p || document.querySelector('.av-modal-bg')) return;
    var json = function (r) { return r.json(); };
    api('GET', '/importlist/' + p.listId).then(json).then(function (list) {
      var picked = (list.fields.filter(function (f) { return f.name === 'playlistIds'; })[0] || {}).value || [];
      var blocked = picked.indexOf(p.spotifyId) >= 0 && picked.length === 1
        ? 'It is the only playlist of the import list "' + list.name + '". Delete or change that list under Settings → Import Lists.'
        : !list.enableAutomaticAdd ? 'Turn on Enable Automatic Add for the import list "' + list.name + '" first (Settings → Import Lists).' : '';
      openDialog({
        title: 'Delete - ' + p.name,
        body: blocked ? '<p>' + esc(blocked) + '</p>'
          : '<p>The playlist is no longer synced and is removed here and from Jellyfin. It stays on Spotify.</p>' +
            '<label><input type="checkbox" name="files">Delete its downloaded songs</label>' +
            '<div class="av-plf-help">Only files a playlist search brought in. Songs another playlist has, monitored albums, ' +
            'saved albums, followed artists and files you had before stay.</div>',
        foot: actionButton('cancel', 'Cancel', 'default') + actionButton('delete', 'Delete', 'danger', !!blocked),
        onAction: function (action, d) {
          if (action !== 'delete') return;
          var files = d.el.querySelector('[name="files"]').checked;
          d.busy = true;
          d.el.querySelectorAll('[data-action]').forEach(function (b) { b.disabled = true; });
          pluginApi('playlist-delete', { spotifyId: p.spotifyId, deleteFiles: files }).then(okOrThrow)
            // Read again: the list as it is now, not as it was when the window opened.
            .then(function () { return api('GET', '/importlist/' + p.listId); }).then(json).then(function (now) {
              now.fields.forEach(function (f) {
                if (f.name === 'playlistIds') f.value = (f.value || []).filter(function (id) { return id !== p.spotifyId; });
              });
              return api('PUT', '/importlist/' + p.listId + '?forceSave=true', now);
            })
            .then(function () { return plAwaitGone(p.spotifyId, 40); })
            .then(function (gone) {
              d.close();
              toast(gone ? 'Playlist deleted' : 'Playlist removed from its list; it leaves this page after the sync');
              navigate('/playlists');
              pl.loadedAt = 0;
              plLoad();
            })
            .catch(function (e) {
              d.busy = false;
              d.close();
              toast('Deleting the playlist failed: ' + (e.message || e), 'error');
            });
        }
      });
    }).catch(function (e) { toast('Unable to delete: ' + (e.message || e), 'error'); });
  }

  function plAwaitGone(id, tries) {
    return pluginApi('playlists').then(okOrThrow).then(function (r) { return r.json(); }).then(function (o) {
      if (!o.playlists.some(function (p) { return p.spotifyId === id; })) return true;
      if (!tries) return false;
      return new Promise(function (res) { setTimeout(res, 1500); }).then(function () { return plAwaitGone(id, tries - 1); });
    });
  }

  function plDuration(ms) {
    if (!ms) return '';
    var s = Math.round(ms / 1000);
    return Math.floor(s / 60) + ':' + ('0' + s % 60).slice(-2);
  }

  function plDetailHtml() {
    var p = pl.detail;
    if (!p) {
      if (pl.error) return plNote('Unable to load the playlist: ' + esc(pl.error), 'danger');
      if (pl.loading || !pl.overview) return '<div class="av-message">Loading playlist…</div>';
      return '<div class="av-message">This playlist isn\'t synced (any more). <a class="av-pl-link" data-nav="/playlists">All playlists</a></div>';
    }
    var total = plTotal(p.counts);
    var head = '<div class="av-pl-head">' + plCover(p, true) +
      '<div class="av-pl-main">' +
        '<div class="av-pl-big-title">' + plMonitorButton(p) + esc(p.name) + '</div>' +
        '<div class="av-pl-sub">' + plural(total, 'track') + (p.owner ? ' · by ' + esc(p.owner) : '') + ' · ' + (p.syncedAt || p.syncError ? 'synced ' + esc(plAgo(p.syncedAt)) : 'reading from Spotify…') +
          ' · <a class="av-pl-link" href="https://open.spotify.com/playlist/' + esc(p.spotifyId) + '" target="_blank" rel="noreferrer">Spotify</a></div>' +
        (p.description ? '<div class="av-pl-desc">' + p.description.replace(/<[^>]*>/g, '').replace(/&amp;/g, '&').replace(/&#x27;|&#39;/g, '\'').replace(/&quot;/g, '"').replace(/[<>&"]/g, function (c) { return esc(c); }) + '</div>' : '') +
        plCountsBar(p.counts, total) + plCountsText(p.counts) +
        (p.syncError ? '<div class="av-pl-jf av-pl-jf-err">Last sync failed: ' + esc(p.syncError) + '</div>' : '') +
        plJellyfinLine(p, plListHasJellyfin(p.listId)) +
      '</div></div>';

    var shown = plFiltered(p.tracks);
    if (!shown.length) {
      return head + '<div class="av-message">' + (p.tracks.length
        ? 'No songs match the filter. <a class="av-pl-link" data-pl-clear>Show all</a>' : 'This playlist is empty.') + '</div>';
    }
    return head + (shown.length < p.tracks.length
      ? '<div class="av-pl-shown">' + shown.length + ' of ' + plural(p.tracks.length, 'song') + ' shown · <a class="av-pl-link" data-pl-clear>Show all</a></div>' : '') +
      plTableHtml(shown);
  }

  // The song table of a playlist, or of Wanted → Playlist Songs (a Playlist column in place of #).
  function plTableHtml(shown) {
    var rows = shown.map(function (t) {
      var st = PL_STATUS[t.status] || PL_STATUS.notInLibrary;
      var tip = st[2];
      if (t.status === 'onDisk' && t.otherAlbum) tip += ' The file is on another album: ' + (t.libraryAlbum || '') + '.';
      if (t.file) tip += '\n' + t.file;
      if (t.status === 'notInLibrary' && !t.mapped) tip = 'Lidarr\'s metadata has no MusicBrainz match for this album; found by name only.';
      var lib = '';
      if (t.albumFid) {
        lib = '<a href="' + esc(urlBase + '/album/' + t.albumFid) + '" data-nav="/album/' + esc(t.albumFid) + '" title="' + esc(t.libraryAlbum) + '">' + esc(t.libraryAlbum) + '</a>' +
          (t.albumMonitored ? '' : ' <span class="av-pl-meta" title="The album isn\'t monitored">(unmonitored)</span>');
      } else if (t.artistFid) {
        lib = '<a href="' + esc(urlBase + '/artist/' + t.artistFid) + '" data-nav="/artist/' + esc(t.artistFid) + '" title="' + esc(t.libraryArtist) + '">' + esc(t.libraryArtist) + '</a> <span class="av-pl-meta">(album not in Lidarr)</span>';
      }
      if (t.otherVersionMs) {
        lib += ' <span class="av-pl-meta" title="' + esc((t.status === 'notInLibrary' ? 'The album in Lidarr has this song only in a very different version' : 'Taken in another version') +
          ' (' + plDuration(t.otherVersionMs) + ' long, Spotify\'s ' + plDuration(t.durationMs) + ').') + '">(other version)</span>';
      }
      if (t.linked) {
        lib += ' <span class="av-pl-meta" title="' + esc('Linked by hand to ' + t.linked) + '">' + (t.picked ? 'picked' : t.status === 'onDisk' ? 'linked' : 'linked file is gone') + '</span>';
      }
      if (t.albumLacks && !t.adding) {
        lib += ' <span class="av-pl-meta" title="' + esc('This album in Lidarr doesn\'t have the song. Searching it looks for another album that does.') + '">(lacks this song)</span>';
      }
      var actions = plSongButtons(t);
      if (t.adding) {
        lib += (lib ? ' ' : '') + '<span class="av-pl-meta" title="Added; Lidarr is refreshing the artist">Adding…</span>';
      } else if (t.noAlbumMatch) {
        lib += (lib ? ' · ' : '') + '<span class="av-pl-meta" title="' + esc('No album of the artist with this song was found automatically. Try the manual search.') + '">no album match</span>';
      }
      var first = pl.wanted
        ? '<td title="' + esc((t.playlists || []).map(function (x) { return x.name; }).join(', ')) + '">' + (t.playlists || []).map(function (x) {
            return '<a href="' + esc(urlBase + '/playlists/' + encodeURIComponent(x.spotifyId)) + '" data-nav="/playlists/' + esc(encodeURIComponent(x.spotifyId)) + '">' + esc(x.name) + '</a>';
          }).join(', ') + '</td>'
        : '<td class="av-pl-num">' + t.position + '</td>';
      return '<tr>' + first +
        '<td title="' + esc(t.title) + '">' + esc(t.title) + '</td>' +
        '<td title="' + esc((t.artists || []).join(', ')) + '">' + esc((t.artists || []).join(', ')) + '</td>' +
        '<td title="' + esc(t.album || '') + '">' + esc(t.album || '') + (t.albumType && t.albumType !== 'album' ? ' <span class="av-pl-meta">(' + esc(t.albumType) + ')</span>' : '') + '</td>' +
        '<td class="av-pl-stcell">' + plIcon(st[1], st[0] + ': ' + tip) + plSearchIcon(t) + '</td>' +
        '<td>' + lib + '</td>' +
        '<td class="av-pl-acts">' + actions + '</td>' +
      '</tr>';
    }).join('');
    var key = prefs[plPref('SortKey')];
    var ths = plSorts().map(function (c) {
      var arrow = key === c[0] ? '<span class="av-arrow">' + (prefs[plPref('SortDir')] === 'asc' ? '▲' : '▼') + '</span>' : '';
      return '<th data-sort="' + c[0] + '"' + (c[0] === 'position' ? ' class="av-pl-num"' : '') + '>' + esc(c[1]) + arrow + '</th>';
    }).join('');
    return '<div id="av-pl-table-wrap"><table id="av-pl-table"><thead><tr>' + ths + '<th class="av-pl-acts"></th></tr></thead><tbody>' + rows + '</tbody></table></div>';
  }

  // A notice in Lidarr's own Alert box (info / warning / danger), or ours if its classes aren't found.
  function plNote(html, kind) {
    var alert = cls('Alert-alert');
    var c = alert ? alert + ' ' + cls('Alert-' + (kind || 'info')) : 'av-pl-note' + (kind === 'danger' ? ' av-pl-err' : '');
    return '<div class="av-pl-alert ' + c + '">' + html + '</div>';
  }

  // A status as an icon in its colour (the name in the tooltip): check, exclamation mark, plus,
  // question mark, ban.
  var PL_STATUS_PATH = {
    ok: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM113 262l39-39 68 68 140-140 39 39-179 179z',
    missing: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM226 116h60v190h-60zM256 332a36 36 0 1 1 0 72 36 36 0 1 1 0-72z',
    none: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM228 128h56v100h100v56H284v100h-56V284H128v-56h100z',
    bad: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM256 108c-56 0-98 36-104 92l56 7c3-27 22-44 48-44 27 0 46 17 46 40 0 18-9 28-32 43-31 20-42 37-42 70v10h55v-7c0-18 7-27 31-42 31-20 46-44 46-77 0-54-43-92-104-92zM256 346a36 36 0 1 0 0 72 36 36 0 1 0 0-72z',
    off: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM256 72c41 0 79 14 109 38L110 365A184 184 0 0 1 256 72zm0 368c-41 0-79-14-109-38l255-255A184 184 0 0 1 256 440z',
    busy: 'M256 8a248 248 0 1 0 0 496 248 248 0 1 0 0-496zM228 112h56v170l66-66 40 40-134 134-134-134 40-40 66 66z'
  };

  // color: the status colour class, when not the shape's own.
  function plIcon(kind, tip, color) {
    return '<span class="av-pl-st av-pl-st-' + (color || kind) + '"' + (tip ? ' title="' + esc(tip) + '" role="img" aria-label="' + esc(tip) + '"' : '') +
      '><svg viewBox="0 0 512 512"><path fill="currentColor" fill-rule="evenodd" d="' + PL_STATUS_PATH[kind] + '"/></svg></span>';
  }

  // A song's last search next to its status: under way (an arrow down) or failed (a red ban sign).
  function plSearchIcon(t) {
    if (!t.search || t.search.state === 'imported') return '';
    var tip = t.search.text + ' (' + plAgo(t.search.at) + ')';
    return ' ' + (t.search.state === 'failed' ? plIcon('off', tip, 'bad') : plIcon('busy', tip));
  }

  var PL_SORTS = [
    ['position', '#', 'Position'], ['title', 'Title'], ['artist', 'Artist'], ['album', 'Album (Spotify)', 'Album'],
    ['status', 'Status'], ['library', 'In Lidarr']
  ];

  // Wanted → Playlist Songs: the playlist(s) in place of the position.
  function plSorts() {
    return pl.wanted ? [['playlist', 'Playlist']].concat(PL_SORTS.slice(1)) : PL_SORTS;
  }

  function plSortValue(t, key) {
    switch (key) {
      case 'playlist': return (((t.playlists || [])[0] || {}).name || '').toLowerCase();
      case 'title': return (t.title || '').toLowerCase();
      case 'artist': return ((t.artists || [])[0] || '').toLowerCase();
      case 'album': return (t.album || '').toLowerCase();
      case 'status': return PL_ORDER.indexOf(t.status);
      case 'library': return (t.libraryAlbum || t.libraryArtist || '\uffff').toLowerCase();
      default: return t.position;
    }
  }

  function plPickSort(key) {
    var k = plPref('SortKey'), dir = plPref('SortDir');
    if (prefs[k] === key) prefs[dir] = prefs[dir] === 'asc' ? 'desc' : 'asc';
    else { prefs[k] = key; prefs[dir] = 'asc'; }
    savePrefs();
    plRender();
  }

  function plSortMenu() {
    return plSorts().map(function (s) {
      var sel = prefs[plPref('SortKey')] === s[0];
      return item(s[2] || s[1], sel, function () { plPickSort(s[0]); }, sel ? (prefs[plPref('SortDir')] === 'asc' ? '▲' : '▼') : '');
    });
  }

  function plFilterMenu() {
    var counts = {};
    if (pl.wanted) (pl.songs || []).forEach(function (t) { counts[t.status] = (counts[t.status] || 0) + 1; });
    else counts = (pl.detail && pl.detail.counts) || {};
    var pref = plPref('Filter');
    var pick = function (f) { return function () { prefs[pref] = f; savePrefs(); plRender(); }; };
    var items = [item('All', prefs[pref] === 'all', pick('all'))];
    if (!pl.wanted) items.push(item('Not downloaded', prefs[pref] === 'notOnDisk', pick('notOnDisk'), '', 'Every song without a file in the library'));
    items.push('sep');
    PL_ORDER.forEach(function (k) {
      if (pl.wanted && !counts[k]) return;
      items.push(item(PL_STATUS[k][0] + (counts[k] ? ' (' + counts[k] + ')' : ''), prefs[pref] === k, pick(k), '', PL_STATUS[k][2]));
    });
    return items;
  }

  function plFiltered(tracks) {
    var f = prefs[plPref('Filter')];
    var list = tracks.filter(function (t) {
      return f === 'all' || (f === 'notOnDisk' ? t.status !== 'onDisk' : t.status === f);
    });
    var key = prefs[plPref('SortKey')];
    var dir = prefs[plPref('SortDir')] === 'desc' ? -1 : 1;
    return list.sort(function (a, b) {
      var x = plSortValue(a, key);
      var y = plSortValue(b, key);
      return (x < y ? -1 : x > y ? 1 : 0) * dir || plSortValue(a, 'playlist').localeCompare(plSortValue(b, 'playlist')) || a.position - b.position;
    });
  }

  function plSetBusy(key, on) {
    pl.busy[key] = on;
    var b = document.getElementById('av-pl-' + key);
    if (b) b.classList.toggle('av-pl-busy', on);
  }

  function plSync() {
    var listId = pl.detail ? pl.detail.listId : undefined;
    plSetBusy('sync', true);
    pluginApi('playlists-sync', listId ? { listId: listId } : {}).then(okOrThrow).then(function (r) { return r.json(); })
      .then(function (j) {
        if (!j.commandIds || !j.commandIds.length) throw new Error('no Spotify Playlists (AlbumManager) list with Enable Automatic Add on');
        return Promise.all(j.commandIds.map(function (id) { return waitForCommand(id, 600); }));
      })
      .then(function (cmds) {
        // waitForCommand gives up after its time with a note instead of the finished command.
        var running = cmds.some(function (c) { return c.status !== 'completed'; });
        toast(running ? 'Still syncing, see System → Tasks' : 'Playlists synced', running ? 'warn' : undefined);
      })
      .catch(function (e) { toast('Sync failed: ' + (e.message || e), 'error'); })
      .then(function () { plSetBusy('sync', false); pl.loadedAt = 0; plLoad(); });
  }

  // Searches the songs: those in Lidarr right away, those not in it after adding their albums (one
  // command per playlist, as the root folder and profiles are its list's; each song with the first
  // playlist that has it). playlistId: the playlist of the songs without a playlists list.
  function plSearchCommands(songs, playlistId) {
    var ready = [], byList = {};
    songs.forEach(function (t) {
      if (plSearching(t) || t.adding) return;
      if (t.canSearch) { ready.push(t); return; }
      var id = playlistId || ((t.playlists || [])[0] || {}).spotifyId;
      if (t.canAdd && id) (byList[id] = byList[id] || []).push(t);
    });
    var ids = function (list) { return list.map(function (t) { return t.spotifyId; }); };
    var calls = Object.keys(byList).map(function (id) {
      return api('POST', '/command', { name: 'AddPlaylistSongs', playlistId: id, trackIds: ids(byList[id]), search: true })
        .then(function (r) { byList[id].forEach(function (t) { t.adding = true; }); return r.json(); })
        .then(function (cmd) { plTellLeftOut(cmd.id); });
    });
    if (ready.length) {
      calls.push(api('POST', '/command', { name: 'SearchPlaylistSongs', playlistId: playlistId || '', trackIds: ids(ready) })
        .then(function () {
          var now = new Date().toISOString();
          ready.forEach(function (t) { t.search = { state: 'queued', text: 'Waiting to be searched', at: now }; });
        }));
    }
    var count = ready.length + Object.keys(byList).reduce(function (n, id) { return n + byList[id].length; }, 0);
    return Promise.all(calls).then(function () { return { count: count, adding: calls.length - (ready.length ? 1 : 0) > 0 }; });
  }

  // Songs Add found no album for, or couldn't add, are only named in its command's message.
  function plTellLeftOut(commandId) {
    waitForCommand(commandId, 600)
      .then(function (cmd) {
        if (cmd.status !== 'completed' || !/no album with the song|didn't answer|failed/.test(cmd.message || '')) return;
        toast(cmd.message.replace(/^Playlists: a/, 'A') + '. A song\'s manual search (person icon) lets you pick its album.', 'warn');
        pl.loadedAt = 0;
        if (isPlPage()) plLoad();
      })
      .catch(function (e) { toast('Adding the albums failed: ' + (e.message || e), 'error'); });
  }

  var PL_ACTIVE_SEARCH = { queued: 1, searching: 1, downloading: 1, importing: 1 };

  // A search for the song is running (or its import just started). Without a search run on the server
  // (plStatus), a song left "in progress" was cut off: only one just asked for counts.
  function plSearching(t) {
    return !!(t.search && PL_ACTIVE_SEARCH[t.search.state] &&
      Date.now() - Date.parse(t.search.at) < (plStatus.running ? 24 * 3600000 : 2 * 60000));
  }

  // ---------------------------------------------------------------- Activity badge
  //
  // Lidarr's Activity entry counts its queue; the playlist songs in progress (slskd, not in that queue)
  // are added: Lidarr's label is hidden and ours shows the sum, in Lidarr's colour (blue, yellow with
  // warnings, red with errors).

  var plStatus = { running: true, active: 0, loadedAt: 0, loading: false };

  function plStatusLoad() {
    if (plStatus.loading) return;
    plStatus.loading = true;
    pluginApi('playlist-status').then(okOrThrow).then(function (r) { return r.json(); })
      .then(function (j) {
        var changed = j.running !== plStatus.running || j.active !== plStatus.active;
        plStatus.running = j.running;
        plStatus.active = j.active;
        if (changed) schedule();
      })
      .catch(function () { /* not signed in yet, or Lidarr restarting: next time */ })
      .then(function () { plStatus.loading = false; plStatus.loadedAt = Date.now(); });
  }

  // Every 5s while songs are in progress, else every 30s.
  setInterval(function () {
    if (!document.hidden && Date.now() - plStatus.loadedAt > (plStatus.active ? 4500 : 30000)) plStatusLoad();
  }, 5000);

  function decorateActivityBadge() {
    var sidebar = q('PageSidebar-sidebar');
    var childCls = cls('PageSidebarItem-childLink');
    var statusCls = cls('PageSidebarItem-status');
    if (!sidebar || !statusCls) return;
    var link = Array.prototype.filter.call(sidebar.querySelectorAll('a[href="' + urlBase + '/activity/queue"]'), function (a) {
      return !(childCls && a.classList.contains(childCls));
    })[0];
    var box = link && link.querySelector('.' + statusCls);
    if (!box) return;
    if (!plStatus.loadedAt && !plStatus.loading) plStatusLoad();
    var ours = box.querySelector(':scope > .av-act-badge');
    var theirs = Array.prototype.filter.call(box.children, function (el) { return !el.classList.contains('av-act-badge'); })[0];
    if (!plStatus.active) {
      if (ours) ours.remove();
      if (theirs && theirs.hasAttribute('data-av-hidden')) { theirs.removeAttribute('data-av-hidden'); theirs.style.display = ''; }
      return;
    }
    var lidarrCount = theirs ? Number(theirs.textContent) || 0 : 0;
    var kind = 'info';
    if (theirs) {
      if (cls('Label-danger') && theirs.classList.contains(cls('Label-danger'))) kind = 'danger';
      else if (cls('Label-warning') && theirs.classList.contains(cls('Label-warning'))) kind = 'warning';
      if (!theirs.hasAttribute('data-av-hidden')) { theirs.setAttribute('data-av-hidden', ''); theirs.style.display = 'none'; }
    }
    if (!ours) {
      ours = document.createElement('span');
      box.appendChild(ours);
    }
    var c = [cls('Label-label'), cls('Label-' + kind), cls('Label-medium'), 'av-act-badge'].filter(Boolean).join(' ');
    var text = String(lidarrCount + plStatus.active);
    var tip = (lidarrCount ? plural(lidarrCount, 'item') + ' in Lidarr\'s queue, ' : '') + plural(plStatus.active, 'playlist song') + ' in progress';
    if (ours.className !== c) ours.className = c;
    if (ours.textContent !== text) ours.textContent = text;
    if (ours.title !== tip) ours.title = tip;
  }

  var PL_SEARCH_ICON = '<svg viewBox="0 0 512 512"><path fill="currentColor" d="M416 208c0 45.9-14.9 88.3-40 122.7L502.6 457.4c12.5 12.5 12.5 32.8 0 45.3s-32.8 12.5-45.3 0L330.7 376c-34.4 25.2-76.8 40-122.7 40C93.1 416 0 322.9 0 208S93.1 0 208 0s208 93.1 208 208zM208 352a144 144 0 1 0 0-288 144 144 0 1 0 0 288z"/></svg>';
  var PL_MANUAL_ICON = '<svg viewBox="0 0 448 512"><path fill="currentColor" d="M224 256A128 128 0 1 0 224 0a128 128 0 1 0 0 256zm-45.7 48C79.8 304 0 383.8 0 482.3C0 498.7 13.3 512 29.7 512H418.3c16.4 0 29.7-13.3 29.7-29.7C448 383.8 368.2 304 269.7 304H178.3z"/></svg>';

  // A song's two searches, as on Lidarr's album rows: automatic and manual. Downloaded songs have
  // neither, except linked ones (to change or undo the link).
  function plSongButtons(t) {
    if (!t.spotifyId || t.status === 'unavailable' || (t.status === 'onDisk' && !t.linked)) return '';
    var id = esc(t.spotifyId);
    function button(attr, icon, tip, off) {
      return '<button type="button" class="av-pl-songbtn" ' + attr + '="' + id + '" title="' + esc(tip) + '" aria-label="' + esc(tip) + '"' + (off ? ' disabled' : '') + '>' + icon + '</button>';
    }
    var auto = '';
    if (t.status !== 'onDisk') {
      var busy = plSearching(t) || t.adding;
      auto = button('data-pl-auto', PL_SEARCH_ICON, busy ? 'Already under way' : t.canSearch || t.canAdd
        ? 'Automatic search: download this song (its album is added to Lidarr first if needed)'
        : 'No album with this song was found automatically: use the manual search', busy || !(t.canSearch || t.canAdd));
    }
    return auto + button('data-pl-manual', PL_MANUAL_ICON, 'Manual search: pick this song among your downloads or on an album', false);
  }

  function plSong(spotifyId) {
    var list = pl.wanted ? pl.songs : pl.detail && pl.detail.tracks;
    return (list || []).filter(function (t) { return t.spotifyId === spotifyId; })[0];
  }

  function plAuto(spotifyId) {
    if (plSong(spotifyId)) plSearch([spotifyId]);
  }

  // Manual search: downloaded songs that might be this one (picking one links it); else, or on
  // request, albums with the track that matches (picking it adds the album and downloads the song).
  function plManual(spotifyId) {
    var song = plSong(spotifyId);
    if (!song) return;
    var closed = false, seq = 0, files = null, albums = null, albumsState = '';
    var title = (song.title || '').replace(/\s*[(\[][^)\]]*[)\]]/g, '').replace(/\s+-\s+.*$/, '').trim() || song.title;
    var known = [(song.artists || [])[0], String(song.album || '').replace(/\s*[(\[][^)\]]*[)\]]/g, '').trim(), title]
      .filter(Boolean).join(' · ');
    var dlg = openDialog({
      title: 'Manual search: "' + song.title + '"',
      body: '<div>' + esc((song.artists || []).join(', ')) + ' · ' + esc(song.album || '') + ' · ' + plDuration(song.durationMs) + '</div>' +
        (song.linked ? '<div class="av-pl-meta">Picked: ' + esc(song.linked) + '</div>' : '') +
        '<div class="av-lk-bar"><input type="text" class="' + cls('Input-input') + '" data-ms-term value="' + esc(known) +
        '" placeholder="Words of the title, artist or album">' + actionButton('find', 'Search', 'default') + '</div>' +
        '<div class="av-lk-list" data-ms-list></div>',
      foot: (song.linked ? actionButton('unlink', 'Unlink', 'danger') : '') + actionButton('cancel', 'Cancel', 'default'),
      focus: ['[data-ms-term]'],
      onCancel: function () { closed = true; },
      onAction: function (action) {
        if (action === 'find') find(typed());
        if (action === 'unlink') link({ unlink: true }, 'Unlinked');
      },
      onClick: function (e) {
        if (e.target.closest('[data-ms-albums]')) { findAlbums(typed()); return; }
        var file = e.target.closest('[data-ms-file]');
        if (file) { link({ trackId: Number(file.getAttribute('data-ms-file')) }, 'Linked'); return; }
        var row = e.target.closest('[data-ms-album]');
        if (row) pick(albums[Number(row.getAttribute('data-ms-album'))]);
      }
    });
    var box = dlg.el.querySelector('[data-ms-list]');
    var input = dlg.el.querySelector('[data-ms-term]');
    input.addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); find(typed()); } });
    find('');

    // The box as it was filled in means: search by everything known of the song.
    function typed() {
      var words = input.value.trim();
      return words === known ? '' : words;
    }

    function note(text) { return '<div class="av-pl-meta av-ms-note">' + esc(text) + '</div>'; }

    function length(ms) {
      return ' <span class="av-pl-meta' + (Math.abs(ms - song.durationMs) <= 10000 ? ' av-lk-close' : '') + '">' + plDuration(ms) + '</span>';
    }

    function show() {
      var html = '';
      if (files === null) html = note('Searching your downloaded songs…');
      else if (files.length) {
        html = '<div class="av-ms-head">Already downloaded</div>' + files.map(function (t) {
          return '<button type="button" class="av-lk-row" data-ms-file="' + t.trackId + '" title="' + esc('Use this file. ' + (t.file || '')) + '">' + esc(t.title) +
            length(t.durationMs) + ' <span class="av-pl-meta">' + esc(t.artist + ' · ' + t.album) + '</span></button>';
        }).join('');
      }
      if (albumsState || albums) {
        html += '<div class="av-ms-head">Downloadable</div>';
        if (albumsState) html += note(albumsState);
        else if (!albums.length) html += note('No album with a matching track found. Try other words: the album, or artist and title.');
        else html += albums.map(function (a, i) {
          var t = a.tracks[0];
          return '<button type="button" class="av-lk-row" data-ms-album="' + i + '" title="Add this album and download the song">' + esc(t.title) + length(t.durationMs) +
            ' <span class="av-pl-meta">' + esc((a.artistName || '') + ' · ' + a.title + (a.year ? ' (' + a.year + ')' : '')) + '</span></button>';
        }).join('');
      } else if (files && files.length) {
        html += '<div class="av-ms-note"><a class="av-pl-link" data-ms-albums>None of these? Search downloadable albums</a></div>';
      }
      box.innerHTML = html;
    }

    function get(path, term) {
      return pluginApi(path + '?id=' + encodeURIComponent(spotifyId) + '&q=' + encodeURIComponent(term))
        .then(okOrThrow).then(function (r) { return r.json(); });
    }

    // words '': the first look, by the song's title among the downloads.
    function find(words) {
      var mine = ++seq;
      files = null; albums = null; albumsState = '';
      show();
      get('playlist-link-files', words || title).then(function (j) {
        if (closed || mine !== seq) return;
        // Of the downloads, those that might be the song: about its length, or by one of its artists.
        var theirs = (song.artists || []).map(plainText);
        files = j.files.filter(function (t) {
          return words || Math.abs(t.durationMs - song.durationMs) <= 10000 || theirs.indexOf(plainText(t.artist)) >= 0;
        }).slice(0, 10);
        show();
        if (!files.length) findAlbums(words);
      }).catch(function (e) { if (!closed && mine === seq) { files = []; albumsState = 'Search failed: ' + (e.message || e); show(); } });
    }

    // words '': by artist, album and track.
    function findAlbums(words) {
      var mine = ++seq;
      albums = null; albumsState = 'Searching albums…';
      show();
      get('playlist-albums', words).then(function (j) {
        if (closed || mine !== seq) return;
        albums = j.albums; albumsState = '';
        show();
      }).catch(function (e) {
        if (closed || mine !== seq) return;
        albumsState = 'Search failed (the metadata server is sometimes busy; try again): ' + (e.message || e);
        show();
      });
    }

    function send(path, body, message, failed) {
      body.spotifyId = spotifyId;
      dlg.busy = true;
      pluginApi(path, body).then(okOrThrow).then(function () {
        closed = true;
        dlg.close();
        toast(message);
        pl.loadedAt = 0;
        plLoad();
        setTimeout(function () { pl.loadedAt = 0; plLoad(); }, 20000);
      }).catch(function (e) { dlg.busy = false; toast(failed + ': ' + (e.message || e), 'error'); });
    }

    function link(body, message) { send('playlist-link', body, message, 'Linking failed'); }

    function pick(a) {
      send('playlist-pick', { albumMbid: a.albumMbid, recordingId: a.tracks[0].recordingId },
        'Adding "' + a.title + '", then downloading the song…', 'Picking failed');
    }
  }

  // Search / Search Missing: Lidarr's command; it runs long (one slskd search after another, then the
  // downloads), so the page follows the songs' states instead of waiting for it.
  // trackIds null: every song of the page.
  function plSearch(trackIds) {
    var p = pl.detail;
    var tracks = pl.wanted ? pl.songs : p && p.tracks;
    if (!tracks) return;
    var songs = trackIds ? tracks.filter(function (t) { return trackIds.indexOf(t.spotifyId) >= 0; }) : tracks;
    plSearchCommands(songs, pl.wanted ? '' : p.spotifyId)
      .then(function (r) {
        if (!r.count) return;
        toast((r.count === 1 ? 'Searching the song' : 'Searching ' + r.count + ' songs') +
          (r.adding ? ' (albums not in Lidarr are added first)…' : '…'));
        plRender();
        setTimeout(function () { pl.loadedAt = 0; plLoad(); }, r.adding ? 15000 : 2000);
      })
      .catch(function (e) { toast('Search failed: ' + (e.message || e), 'error'); });
  }

  // Lidarr only notices files added or removed by hand when it scans: its own scan of the root folders
  // (files of artists it doesn't have stay unmapped), then the songs are looked up again.
  function plRefresh() {
    function update() {
      return pluginApi('playlists-refresh', {}).then(okOrThrow).then(function (r) { return r.json(); })
        .then(function (j) { return new Promise(function (res) { setTimeout(function () { res(j.unscannedFolders); }, 4000); }); });
    }
    plSetBusy('refresh', true);
    toast('Scanning the music folders…');
    api('POST', '/command', { name: 'RescanFolders', filter: 'known', addNewArtists: false })
      .then(function (r) { return r.json(); })
      .then(function (cmd) { return waitForCommand(cmd.id, 600); })
      .then(function (cmd) {
        // Gave up waiting: the songs follow the scan's changes by themselves.
        if (cmd.status !== 'completed') { toast('Still scanning, see System → Tasks', 'warn'); return; }
        return update().then(function (empty) {
          if (!empty.length) { toast('Playlists refreshed', 'ok'); return; }
          // Lidarr's scan removes nothing from a folder without any music: the user decides.
          if (!window.confirm('No music files found in ' + empty.join(', ') + '.\n\n' +
              'If you deleted them, press OK: Lidarr forgets all the files it has there, and monitored playlists may download their songs again.\n\n' +
              'If the drive may just not be mounted, press Cancel.')) {
            toast('Nothing was marked as deleted', 'warn');
            return;
          }
          return pluginApi('playlists-forget-files', {}).then(okOrThrow).then(update)
            .then(function () { toast('Playlists refreshed', 'ok'); });
        });
      })
      .catch(function (e) { toast('Refresh failed: ' + (e.message || e), 'error'); })
      .then(function () { plSetBusy('refresh', false); pl.loadedAt = 0; if (isPlPage()) plLoad(); });
  }

  function plClick(e) {
    var btn = e.target.closest('.av-pl-btn');
    if (btn) {
      if (btn.id === 'av-pl-back') navigate('/playlists');
      else if (btn.id === 'av-pl-sync') plSync();
      else if (btn.id === 'av-pl-refresh') plRefresh();
      else if (btn.id === 'av-pl-edit') plEdit();
      else if (btn.id === 'av-pl-search') plSearch(null);
      else if (btn.id === 'av-pl-sort') toggleMenu(btn, plSortMenu);
      else if (btn.id === 'av-pl-filter') toggleMenu(btn, plFilterMenu);
      return;
    }
    var monitor = e.target.closest('[data-pl-monitor]');
    if (monitor) {
      // On a playlist's card: not also a click on the card's link.
      e.preventDefault();
      plMonitor(monitor);
      return;
    }
    var th = e.target.closest('#av-pl-table th[data-sort]');
    if (th) { plPickSort(th.getAttribute('data-sort')); return; }
    var auto = e.target.closest('[data-pl-auto]');
    if (auto) { plAuto(auto.getAttribute('data-pl-auto')); return; }
    var manual = e.target.closest('[data-pl-manual]');
    if (manual) { plManual(manual.getAttribute('data-pl-manual')); return; }
    if (e.target.closest('[data-pl-fold]')) { prefs.plThisIsFolded = !prefs.plThisIsFolded; savePrefs(); plRender(); return; }
    if (e.target.closest('[data-pl-clear]')) { prefs[plPref('Filter')] = 'all'; savePrefs(); plRender(); return; }
    var nav = e.target.closest('[data-nav]');
    if (nav && e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey) {
      e.preventDefault();
      navigate(nav.getAttribute('data-nav'));
    }
  }

  function decoratePlaylists() {
    ensurePlaylistsSidebarItem();
    ensureWantedSidebarChild();
    if (isPlPage()) plMount();
    else if (document.getElementById('av-pl-root') || document.querySelector('.av-pl-on')) plUnmount();
  }

  // ---------------------------------------------------------------- Activity → Queue: playlist songs
  //
  // The songs PlaylistSearchService downloads one by one from slskd don't go through Lidarr's download
  // clients, so Lidarr's queue doesn't list them: a table above it does (the searches of the last week
  // that haven't brought the song yet: running ones first, then the failed ones). Imported songs leave
  // it; Activity → History has their imports. Rows can be selected for Remove Selected.

  var plq = { songs: null, error: null, loading: false, loadedAt: 0, timer: 0, all: false, sel: {}, removing: false };
  var PLQ_FAILED = 10, PLQ_WAITING = 5;

  // The songs listed.
  function plqSongs() {
    return (plq.songs || []).filter(function (t) { return t.search && plqKind(t)[0] !== 'done'; });
  }

  function plqSelected() {
    return plqSongs().map(function (t) { return t.spotifyId; }).filter(function (id) { return plq.sel[id]; });
  }

  function plqRemove() {
    var ids = plqSelected();
    if (!ids.length || plq.removing) return;
    plq.removing = true;
    pluginApi('playlist-searches-remove', { trackIds: ids }).then(okOrThrow)
      .then(function () {
        plq.songs = (plq.songs || []).filter(function (t) { return ids.indexOf(t.spotifyId) < 0; });
        plq.sel = {};
        toast(ids.length === 1 ? 'Removed the song from the queue' : 'Removed ' + ids.length + ' songs from the queue');
      })
      .catch(function (e) { toast('Remove failed: ' + (e.message || e), 'error'); })
      .then(function () {
        plq.removing = false;
        plqRender();
        plqToolbar();
        plqLoad();
        plStatusLoad();
      });
  }

  // Lidarr's Remove Selected only knows its own queue: while songs are selected, a copy of it stands
  // in, which removes them (and then presses Lidarr's, if rows of its queue are selected too).
  function plqToolbar() {
    var bar = q('PageToolbar-toolbar');
    var theirs = bar && qa('PageToolbarButton-toolbarButton', bar).filter(function (b) {
      return !b.classList.contains('av-plq-remove') && (iconOf(b) === 'xmark' || iconOf(b) === 'times');
    })[0];
    var ours = bar && bar.querySelector('.av-plq-remove');
    if (!theirs || !document.getElementById('av-plq') || !plqSelected().length) {
      if (ours) ours.remove();
      if (theirs && theirs.hasAttribute('data-av-hidden')) { theirs.removeAttribute('data-av-hidden'); theirs.style.display = ''; }
      return;
    }
    if (!ours) {
      ours = theirs.cloneNode(true);
      ours.classList.add('av-plq-remove');
      ours.removeAttribute('disabled');
      ours.removeAttribute('data-av-hidden');
      ours.style.display = '';
      Array.prototype.slice.call(ours.classList).forEach(function (c) { if (/isDisabled/.test(c)) ours.classList.remove(c); });
      ours.addEventListener('click', function (e) {
        e.preventDefault();
        plqRemove();
        var other = Array.prototype.filter.call(ours.parentNode.children, function (b) { return b.hasAttribute('data-av-hidden'); })[0];
        if (other && !isDisabledBtn(other)) other.click();
      });
      theirs.parentNode.insertBefore(ours, theirs);
    }
    if (!theirs.hasAttribute('data-av-hidden')) { theirs.setAttribute('data-av-hidden', ''); theirs.style.display = 'none'; }
  }

  function plqLoad() {
    if (plq.loading) return;
    plq.loading = true;
    pluginApi('playlist-songs?kind=activity').then(okOrThrow).then(function (r) { return r.json(); })
      .then(function (j) { plq.songs = j.songs; plq.error = null; })
      .catch(function (e) { plq.error = e.message || String(e); })
      .then(function () {
        plq.loading = false;
        plq.loadedAt = Date.now();
        plqRender();
        plqToolbar();
      });
  }

  // A song's search -> the kind of Lidarr's queue item it looks like (av-dl colours), and its rank.
  var PLQ_KIND = {
    downloading: ['downloading', 0], importing: ['importing', 0], searching: ['queued', 1], queued: ['queued', 2],
    failed: ['failed', 3], albumSearch: ['queued', 3], imported: ['done', 4]
  };

  function plqKind(t) {
    // Searched as a whole album: that album's download, once it's in Lidarr's queue.
    if (t.search.state === 'albumSearch' && t.albumId && t.status !== 'onDisk') {
      var st = dlState(t.albumId);
      if (st) return [st.main.kind, dlFailed(st.main.kind) ? 3 : 0, '', 'Whole album: ' + dlText(st.main)];
    }
    var k = PLQ_KIND[t.search.state] || ['queued', 3];
    // A run that stopped (Lidarr restarted) leaves its songs "queued": stale after half an hour.
    return PL_ACTIVE_SEARCH[t.search.state] && !plSearching(t) ? ['failed', 3, 'Stopped'] : k;
  }

  function plqRender() {
    var panel = document.getElementById('av-plq');
    if (!panel) return;
    var songs = plqSongs();
    if (!songs.length) {
      var empty = plq.error ? '<div class="av-plq-head">Playlist songs</div>' + plNote('Unable to load the playlist downloads: ' + esc(plq.error), 'danger') : '';
      if (panel.__avHtml !== empty) { panel.__avHtml = empty; panel.innerHTML = empty; }
      return;
    }
    songs.sort(function (a, b) {
      return plqKind(a)[1] - plqKind(b)[1] || Date.parse(b.search.at) - Date.parse(a.search.at);
    });
    var active = songs.filter(function (t) { return plqKind(t)[1] < 3; });
    // Unless all are asked for: the running ones, the next few waiting, the last failed ones and the
    // selected ones.
    var waiting = songs.filter(function (t) { return plqKind(t)[1] === 2; }).length, failed = songs.length - active.length;
    var w = 0, f = 0;
    var shown = plq.all ? songs : songs.filter(function (t) {
      var rank = plqKind(t)[1];
      var within = rank < 2 || (rank === 2 ? ++w <= PLQ_WAITING : ++f <= PLQ_FAILED);
      return within || plq.sel[t.spotifyId];
    });
    var rows = shown.map(function (t) {
      var k = plqKind(t);
      var text = k[3] || (k[2] ? k[2] + ': ' + t.search.text : t.search.text);
      var chip = '<span class="av-dl av-dl-' + k[0] + '"><span class="av-dl-i">' + dlIcon(k[0]) + '</span><span>' + esc(text) + '</span></span>';
      var album = t.albumFid
        ? '<a href="' + esc(urlBase + '/album/' + t.albumFid) + '" data-nav="/album/' + esc(t.albumFid) + '">' + esc(t.libraryAlbum || t.album || '') + '</a>'
        : esc(t.album || '');
      var lists = (t.playlists || []).map(function (x) {
        return '<a href="' + esc(urlBase + '/playlists/' + encodeURIComponent(x.spotifyId)) + '" data-nav="/playlists/' + esc(encodeURIComponent(x.spotifyId)) + '">' + esc(x.name) + '</a>';
      }).join(', ');
      return '<tr><td class="av-plq-sel"><input type="checkbox" data-plq-sel="' + esc(t.spotifyId) + '"' + (plq.sel[t.spotifyId] ? ' checked' : '') +
        ' aria-label="Select ' + esc(t.title) + '"></td><td title="' + esc(text) + '">' + chip + '</td>' +
        '<td title="' + esc(t.title) + '">' + esc(t.title) + '</td>' +
        '<td title="' + esc((t.artists || []).join(', ')) + '">' + esc((t.artists || []).join(', ')) + '</td>' +
        '<td>' + album + '</td><td>' + lists + '</td>' +
        '<td title="' + esc(new Date(t.search.at).toLocaleString()) + '">' + esc(plAgo(t.search.at)) + '</td></tr>';
    }).join('');
    var hidden = songs.length - shown.length;
    var picked = plqSelected().length;
    var more = (plq.all && (waiting > PLQ_WAITING || failed > PLQ_FAILED)) || hidden
      ? '<div class="av-plq-more"><a class="av-pl-link" data-plq-all>' + (plq.all ? 'Show fewer' : 'Show ' + hidden + ' more (' +
        [waiting > PLQ_WAITING ? waiting - PLQ_WAITING + ' waiting' : '', failed > PLQ_FAILED ? failed - PLQ_FAILED + ' not downloaded' : ''].filter(Boolean).join(', ') + ')') + '</a></div>' : '';
    var html = '<div class="av-plq-head">Playlist songs <span class="av-pl-meta">' +
        (active.length ? plural(active.length, 'song') + ' in progress' : 'nothing in progress') + ' · from slskd, one song at a time</span>' +
        (picked ? '<a class="av-pl-link av-plq-rm" data-plq-remove>Remove ' + picked + ' selected</a>' : '') +
        '<a class="av-pl-link" data-nav="/wanted/playlists">Wanted → Playlist Songs</a></div>' +
      (plq.error ? plNote('Unable to load the playlist downloads: ' + esc(plq.error), 'danger') : '') +
      '<div class="av-plq-wrap"><table class="av-plq-table"><thead><tr><th class="av-plq-sel"><input type="checkbox" data-plq-selall' +
        (shown.every(function (t) { return plq.sel[t.spotifyId]; }) ? ' checked' : '') + ' aria-label="Select all"></th><th>Status</th><th>Song</th><th>Artist</th><th>Album</th><th>Playlist</th><th>When</th></tr></thead>' +
      '<tbody>' + rows + '</tbody></table></div>' + more;
    if (panel.__avHtml !== html) { panel.__avHtml = html; panel.innerHTML = html; }
  }

  function plqClick(e) {
    if (e.target.closest('[data-plq-all]')) { plq.all = !plq.all; plqRender(); return; }
    if (e.target.closest('[data-plq-remove]')) { plqRemove(); return; }
    var box = e.target.closest('[data-plq-sel], [data-plq-selall]');
    if (box) {
      var boxes = box.hasAttribute('data-plq-selall') ? box.closest('table').querySelectorAll('[data-plq-sel]') : [box];
      var on = box.checked;
      Array.prototype.forEach.call(boxes, function (b) {
        if (on) plq.sel[b.getAttribute('data-plq-sel')] = true; else delete plq.sel[b.getAttribute('data-plq-sel')];
      });
      plqRender();
      plqToolbar();
      return;
    }
    var nav = e.target.closest('[data-nav]');
    if (nav && e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey) {
      e.preventDefault();
      navigate(nav.getAttribute('data-nav'));
    }
  }

  function decoratePlaylistQueue() {
    var panel = document.getElementById('av-plq');
    var inner = /^\/activity\/queue\/?$/.test(relPath()) && q('PageContentBody-innerContentBody');
    if (!inner) {
      if (panel) panel.remove();
      plq.sel = {};
      plqToolbar();
      if (plq.timer) { clearInterval(plq.timer); plq.timer = 0; }
      return;
    }
    ensureStyle();
    plEnsureStyle();
    if (!panel) {
      panel = document.createElement('div');
      panel.id = 'av-plq';
      panel.addEventListener('click', plqClick);
      plqRender();
    }
    if (inner.firstChild !== panel) inner.insertBefore(panel, inner.firstChild);
    plqToolbar();
    if (!plq.timer) {
      plqLoad();
      // Every 4s while a song is in progress, else every 30s.
      plq.timer = setInterval(function () {
        var busy = (plq.songs || []).some(function (t) { return t.search && plqKind(t)[1] < 3; });
        if (!document.hidden && Date.now() - plq.loadedAt > (busy ? 3500 : 30000)) plqLoad();
      }, 4000);
    }
  }

  // ---------------------------------------------------------------- playlist songs on Lidarr's pages
  //
  // The playlist songs in the library (playlist-songs?kind=library) are marked where Lidarr shows
  // their tracks or albums. Album page: a ♫ after each such track (its playlists, its search, a Search
  // link while it's missing) and a header label (Search for all). Artist page: the header label (its
  // Search also adds albums not in Lidarr) and a ♫ after each album title. Wanted → Missing /
  // Cutoff Unmet and Activity → Queue: a ♫ after the album. Our Albums view: a ♫ and the "Playlist
  // Songs" filter. Lidarr's Delete Album / Delete Artist dialogs: which playlist songs go with it.
  // Loaded while such a page is open: every minute, every 5s while songs are being searched.

  var plLib = { songs: null, text: '', loading: false, loadedAt: 0, rev: 0, sig: '',
    byTrack: {}, byAlbum: {}, byAlbumFid: {}, byArtist: {}, byArtistFid: {} };

  function plLibPage() {
    var p = relPath();
    return /^\/(album|artist)\//.test(p) || /^\/wanted\/(missing|cutoffunmet)/.test(p) || /^\/activity\/queue/.test(p) ||
      (isLibrary() && isOurView()) || !!document.querySelector('.av-pl-del');
  }

  function plLibLoad() {
    if (plLib.loading) return;
    plLib.loading = true;
    pluginApi('playlist-songs?kind=library').then(okOrThrow).then(function (r) { return r.text(); })
      .then(function (text) {
        if (text === plLib.text) return;
        var songs = JSON.parse(text).songs || [];
        var maps = { byTrack: {}, byAlbum: {}, byAlbumFid: {}, byArtist: {}, byArtistFid: {} };
        var add = function (map, k, t) { if (k) (map[k] = map[k] || []).push(t); };
        songs.forEach(function (t) {
          add(maps.byTrack, t.trackId, t);
          add(maps.byAlbum, t.albumId, t);
          add(maps.byAlbumFid, t.albumFid, t);
          add(maps.byArtist, t.artistId, t);
          add(maps.byArtistFid, t.artistFid, t);
        });
        Object.keys(maps).forEach(function (k) { plLib[k] = maps[k]; });
        plLib.text = text;
        plLib.songs = songs;
        plLibChanged();
      })
      .catch(function () { /* not signed in yet, or Lidarr restarting: next time */ })
      .then(function () { plLib.loading = false; plLib.loadedAt = Date.now(); });
  }

  // Lidarr's pages pick the change up in the next sync; our Albums view is redrawn only when what it
  // shows of the songs changed (not for every search step).
  function plLibChanged() {
    plLib.rev++;
    schedule();
    var sig = JSON.stringify(Object.keys(plLib.byAlbum).map(function (id) { var m = plmAlbumInfo(plLib.byAlbum[id]); return [id, m.kind, m.text]; }));
    if (sig !== plLib.sig) {
      plLib.sig = sig;
      if (document.getElementById('av-root') && data.albums) keepScroll(render);
    }
  }

  // The songs (null until loaded); loaded again once older than a minute (5s while songs are searched).
  function plLibNeed() {
    if (!plLib.loading && Date.now() - plLib.loadedAt > (plStatus.active ? 4500 : 60000)) plLibLoad();
    return plLib.songs;
  }

  setInterval(function () {
    if (!document.hidden && plLibPage()) plLibNeed();
  }, 5000);

  var PLM_SEARCH = { queued: 'Waiting', searching: 'Searching', downloading: 'Downloading', importing: 'Importing' };
  var PLM_RANK = { active: 0, failed: 1, missing: 2, none: 3, ok: 4 };

  // A song on the markers: [kind (active, failed, missing, none, ok), short text, full text].
  function plmState(t) {
    var s = t.search;
    if (s && plSearching(t)) return ['active', PLM_SEARCH[s.state] || 'Searching', s.text];
    if (t.status === 'onDisk') return ['ok', '', 'Downloaded' + (t.otherAlbum && t.libraryAlbum ? ' (the file is on ' + t.libraryAlbum + ')' : '')];
    if (s && s.state === 'failed') return ['failed', 'Not downloaded', s.text];
    if (s && PL_ACTIVE_SEARCH[s.state]) return ['failed', 'Stopped', 'Stopped: ' + s.text];
    if (s && s.state === 'albumSearch') return ['missing', 'Album searched', s.text];
    // Its album is in Lidarr, without the song on the selected release.
    if (t.status === 'notInLibrary' && t.albumId) {
      return ['none', '', t.otherVersionMs ? 'The album has it only in another version (' + plDuration(t.otherVersionMs) + ')' : 'Not on the album\'s selected release'];
    }
    var st = PL_STATUS[t.status] || PL_STATUS.notInLibrary;
    return [t.status === 'missing' ? 'missing' : 'none', '', st[0]];
  }

  function plmTop(songs) {
    return songs.map(plmState).sort(function (a, b) { return PLM_RANK[a[0]] - PLM_RANK[b[0]]; })[0];
  }

  function plmLists(songs) {
    var seen = {}, out = [];
    songs.forEach(function (t) {
      (t.playlists || []).forEach(function (p) { if (!seen[p.spotifyId]) { seen[p.spotifyId] = true; out.push(p); } });
    });
    return out;
  }

  // Where a marker leads: the playlist, or all of them when the songs are in several.
  function plmNav(songs) {
    var lists = plmLists(songs);
    return lists.length === 1 ? '/playlists/' + encodeURIComponent(lists[0].spotifyId) : '/playlists';
  }

  function plmLine(t) {
    var st = plmState(t);
    return '• ' + t.title + ' (' + plmLists([t]).map(function (p) { return p.name; }).join(', ') + '): ' + st[2];
  }

  function plmLines(songs) {
    return songs.slice(0, 15).map(plmLine).join('\n') + (songs.length > 15 ? '\n… and ' + (songs.length - 15) + ' more' : '');
  }

  function plmSearchable(songs) {
    return songs.filter(function (t) { return (t.canSearch || t.canAdd) && !t.adding && !plSearching(t); }).map(function (t) { return t.spotifyId; });
  }

  function plmClickTip(songs) {
    return 'Click ♫ to open ' + (plmLists(songs).length === 1 ? 'the playlist' : 'Library → Playlists') + '.';
  }

  // An album's songs as a marker: its kind, its text (how many) and its tooltip.
  function plmAlbumInfo(songs, extraTip) {
    var top = plmTop(songs);
    var open = songs.filter(function (t) { return t.status !== 'onDisk'; }).length;
    return {
      kind: top[0],
      text: String(songs.length),
      tip: plural(songs.length, 'playlist song') + (open ? ', ' + open + ' not downloaded' : '') + ':\n' + plmLines(songs) +
        (extraTip ? '\n\n' + extraTip : '') + '\n\n' + plmClickTip(songs),
      nav: plmNav(songs)
    };
  }

  function plmAlbumHtml(albumId) {
    var songs = plLib.byAlbum[albumId];
    if (!songs || !songs.length) return '';
    var m = plmAlbumInfo(songs);
    return '<span class="av-plm av-plm-' + m.kind + '" data-plm-nav="' + esc(m.nav) + '" title="' + esc(m.tip) + '">' +
      PL_ICONS.playlists + '<span>' + esc(m.text) + '</span></span>';
  }

  // The marker after an album link in one of Lidarr's rows.
  function plmPlaceAfter(link, songs, extraTip) {
    var host = link.parentNode;
    var mark = host.querySelector(':scope > .av-plm');
    if (!songs || !songs.length) { if (mark) mark.remove(); return; }
    var m = plmAlbumInfo(songs, extraTip);
    if (!mark) {
      mark = document.createElement('span');
    }
    if (mark.previousSibling !== link) host.insertBefore(mark, link.nextSibling);
    var key = JSON.stringify([m.kind, m.text, m.tip, m.nav]);
    if (mark.getAttribute('data-av-key') === key) return;
    mark.setAttribute('data-av-key', key);
    mark.className = 'av-plm av-plm-' + m.kind;
    mark.setAttribute('data-plm-nav', m.nav);
    mark.title = m.tip;
    mark.innerHTML = PL_ICONS.playlists + '<span>' + esc(m.text) + '</span>';
  }

  // The marker in a track's title cell (album page): its state while that matters, and Search.
  function plmTrack(td, songs) {
    var mark = td.querySelector(':scope > .av-plm');
    if (!songs || !songs.length) { if (mark) mark.remove(); return; }
    var top = plmTop(songs);
    var ids = plmSearchable(songs);
    var lists = plmLists(songs).map(function (p) { return p.name; });
    var when = songs.filter(function (t) { return t.search; }).map(function (t) { return t.search.at; }).sort().pop();
    var tip = 'In ' + (lists.length > 1 ? 'the playlists ' : 'the playlist ') + lists.join(', ') + '\n' + top[2] +
      (when && top[0] !== 'ok' ? ' (' + plAgo(when) + ')' : '') + '\n\n' + plmClickTip(songs);
    var html = PL_ICONS.playlists + (top[1] ? '<span>' + esc(top[1]) + '</span>' : '') +
      (ids.length ? '<a data-plm-search="' + esc(ids.join(',')) + '" title="Download this song: from slskd, else the whole album">Search</a>' : '');
    if (!mark) {
      mark = document.createElement('span');
      td.appendChild(mark);
    } else if (td.lastChild !== mark) {
      td.appendChild(mark);
    }
    var key = JSON.stringify([top[0], html, tip]);
    if (mark.getAttribute('data-av-key') === key) return;
    mark.setAttribute('data-av-key', key);
    mark.className = 'av-plm av-plm-' + top[0];
    mark.setAttribute('data-plm-nav', plmNav(songs));
    mark.title = tip;
    mark.innerHTML = html;
  }

  // Album and artist page: "♫ 3 playlist songs · 1 missing" and Search.
  function plmHeader(box, prefix, songs, note) {
    var missing = songs.filter(function (t) { return t.status === 'missing'; });
    var notIn = songs.filter(function (t) { return t.status === 'notInLibrary' && !t.albumId; });
    var active = songs.filter(plSearching);
    var ids = plmSearchable(songs);
    var parts = [];
    if (active.length) parts.push(active.length + ' searching');
    else if (missing.length) parts.push(missing.length + ' missing');
    if (notIn.length) parts.push(notIn.length + ' not in Lidarr');
    var tip = (note ? note + '\n\n' : '') + plmLines(songs) + '\n\n' + plmClickTip(songs).replace('Click ♫', 'Click');
    var html = '<span>' + PL_ICONS.playlists + ' ' + esc(plural(songs.length, 'playlist song')) + '</span>' +
      (parts.length ? '<span>' + esc('· ' + parts.join(' · ')) + '</span>' : '') +
      (ids.length ? '<button type="button" data-plm-search="' + esc(ids.join(',')) + '" title="Download the ' +
        esc(plural(ids.length, 'playlist song')) + ': each from slskd, else its whole album (added to Lidarr first if needed)">Search</button>' : '');
    headerLabel(box, prefix, 'default', JSON.stringify(['pl', html, tip]), tip, html, 'pl');
    var el = headerSlot(box, 'pl');
    var nav = plmNav(songs);
    if (el.getAttribute('data-plm-nav') !== nav) el.setAttribute('data-plm-nav', nav);
  }

  var PLM_ONLY_NOTE = 'Playlist-only: in Lidarr only for these songs, and not monitored. Only they are downloaded; ' +
    'when the whole album comes in, the files of the other tracks are deleted again.';

  function decorateAlbumPlaylist() {
    var fid = pathFid('album');
    if (!fid) return;
    var all = plLibNeed();
    if (!all) return;
    var songs = plLib.byAlbumFid[fid] || [];
    var box = labelBox('AlbumDetails');
    var a = data.albums ? albumByFid(fid) : null;
    if (box) {
      if (songs.length) plmHeader(box, 'AlbumDetails', songs, a && data.playlistOnly[a.id] ? PLM_ONLY_NOTE : '');
      else dropHeaderLabel(box, 'pl');
    }
    var titleCls = cls('TrackRow-title');
    if (!titleCls) return;
    Array.prototype.forEach.call(document.querySelectorAll('td.' + titleCls), function (td) {
      if (!notOurs(td)) return;
      var p = songs.length ? reactProps(td.parentNode, function (x) { return x.id && x.albumId && x.trackNumber !== undefined; }) : null;
      plmTrack(td, p ? plLib.byTrack[p.id] : null);
    });
  }

  function decorateArtistPlaylist() {
    var fid = pathFid('artist');
    var box = fid && labelBox('ArtistDetails');
    if (!box || !plLibNeed()) return;
    var songs = plLib.byArtistFid[fid] || [];
    if (songs.length) plmHeader(box, 'ArtistDetails', songs, '');
    else dropHeaderLabel(box, 'pl');
  }

  // Album rows: the artist page, Wanted → Missing / Cutoff Unmet, Activity → Queue.
  function decoratePlaylistAlbumRows() {
    var p = relPath();
    var queue = /^\/activity\/queue/.test(p);
    if (!(queue || /^\/artist\//.test(p) || /^\/wanted\/(missing|cutoffunmet)/.test(p))) return;
    var rows = albumRows();
    if (!rows.length || !plLibNeed()) return;
    ensureStyle();
    rows.forEach(function (tr) {
      var link = tr.querySelector('td a[href*="/album/"]');
      var fid = fidFrom(link.getAttribute('href'), 'album');
      var songs = plLib.byAlbumFid[fid];
      // The queue: whether only these songs stay (a playlist-only album) needs the album list.
      var a = queue && songs && needAlbums() ? albumByFid(fid) : null;
      plmPlaceAfter(link, songs, a && data.playlistOnly[a.id] ? PLM_ONLY_NOTE : '');
    });
  }

  // Lidarr's Delete Album / Delete Artist dialogs (also the Library's mass delete): which playlist
  // songs go with it.
  function decoratePlaylistDelete() {
    var contentCls = cls('ModalContent-modalContent');
    if (!contentCls) return;
    Array.prototype.forEach.call(document.querySelectorAll('.' + contentCls), function (m) {
      var input = m.querySelector('input[name="deleteFiles"]');
      if (!input || !notOurs(m)) return;
      var props = reactProps(m, function (x) { return x.albumId || x.artistId || (x.artistIds && x.artistIds.length); });
      if (!props || !plLibNeed()) return;
      var album = !!props.albumId;
      var songs = album ? plLib.byAlbum[props.albumId] || []
        : [].concat.apply([], (props.artistIds || [props.artistId]).map(function (id) { return plLib.byArtist[id] || []; }));
      var note = m.querySelector('.av-pl-del');
      if (!songs.length) { if (note) note.remove(); return; }
      var onDisk = songs.filter(function (t) { return t.status === 'onDisk'; }).length;
      var lists = plmLists(songs).map(function (p) { return p.name; });
      // The same song can come from several playlists or Spotify versions: name it once.
      var seen = {}, names = songs.map(function (t) { return t.title; }).filter(function (n) {
        var k = (n || '').toLowerCase(); if (seen[k]) return false; seen[k] = 1; return true;
      });
      var what = album ? 'this album' : props.artistIds && props.artistIds.length > 1 ? 'these artists' : 'this artist';
      var html = PL_ICONS.playlists + ' ' + esc(plural(songs.length, 'song')) + ' of ' + what + (songs.length > 1 ? ' are' : ' is') +
        ' in your playlists (' + esc(lists.join(', ')) + '): ' + esc(names.slice(0, 5).join(', ') +
        (names.length > 5 ? ' and ' + (names.length - 5) + ' more' : '')) + '. ' +
        (onDisk ? 'Deleting the files takes ' + (onDisk === songs.length ? (songs.length > 1 ? 'them' : 'it') : onDisk + ' of them') +
          ' out of the playlists (in Jellyfin too) until downloaded again. ' : '') +
        'Without the ' + (album ? 'album' : 'artist') + ' in Lidarr the playlist page shows ' + (songs.length > 1 ? 'them' : 'it') +
        ' as Not in Lidarr; its search brings ' + (album ? 'the album' : 'their albums') + ' back.';
      var key = JSON.stringify(html);
      if (note && note.getAttribute('data-av-key') === key) return;
      var group = input.closest('[class*="FormGroup-group"]') || input.parentNode;
      if (!note) {
        note = document.createElement('div');
        note.className = 'av-pl-del';
        group.parentNode.insertBefore(note, group.parentNode.firstChild);
      }
      note.setAttribute('data-av-key', key);
      note.innerHTML = plNote(html, 'warning');
    });
  }

  // Search from Lidarr's pages: the songs of all playlists (by Spotify id).
  function plmSearch(ids) {
    var songs = (plLib.songs || []).filter(function (t) { return ids.indexOf(t.spotifyId) >= 0; });
    plSearchCommands(songs, '')
      .then(function (r) {
        if (!r.count) return;
        toast(r.count === 1 ? 'Searching the song…' : 'Searching ' + r.count + ' songs… (Activity → Queue)');
        plLib.text = '';
        plLibChanged();
        setTimeout(function () { plStatusLoad(); plLibLoad(); if (r.adding) loadAlbums(true).then(schedule); }, r.adding ? 15000 : 2000);
      })
      .catch(function (e) { toast('Search failed: ' + (e.message || e), 'error'); });
  }

  // The markers' clicks (capture: before Lidarr's row and link handlers).
  document.addEventListener('click', function (e) {
    var el = e.target && e.target.closest && e.target.closest('[data-plm-search], [data-plm-nav]');
    if (!el || e.button !== 0) return;
    if (select.on && el.closest('#av-root')) return; // select mode: the click selects the album
    e.preventDefault();
    e.stopPropagation();
    if (el.hasAttribute('data-plm-search')) plmSearch(el.getAttribute('data-plm-search').split(','));
    else if (!e.metaKey && !e.ctrlKey && !e.shiftKey) navigate(el.getAttribute('data-plm-nav'));
  }, true);

  var DECORATORS = [
    ensureSidebarItem, injectViewMenuItem, decorateHeaderSearch, decorateArtistPages, decorateArtistIndex,
    decorateArtistPage, decorateArtistHeader, decorateArtistSearch,
    decorateAlbumHeader, decorateAlbumTracks, decorateAlbumToolbar, decorateAlbumImportButton, openPendingInteractive, openPendingAlbumImport,
    decorateEditRelease, decorateAutoSwitch, decorateManualImport, decorateInteractiveSearch,
    decorateWanted, decorateUnmapped, decorateHistory, decoratePlugins,
    decorateRulesForm, decorateRulesLinks, decorateHideIcons, decoratePlaylists, decoratePlaylistQueue, decorateActivityBadge,
    decorateAlbumPlaylist, decorateArtistPlaylist, decoratePlaylistAlbumRows, decoratePlaylistDelete
  ];

  function sync() {
    if (!q('Page-main')) return;
    if (renderDeferred && !uiBusy()) render();
    // Each on its own, so one page's hook failing doesn't take the others down.
    DECORATORS.forEach(function (fn) {
      try { fn(); } catch (e) { if (window.console) console.warn('[AlbumManager]', fn.name, e); }
    });
    try {
      if (isLibrary() && isOurView()) mount();
      else unmount();
    } catch (e) {
      if (window.console) console.warn('[AlbumManager]', e);
    }
    // Our changes are in place: show the page (the loader hid it, see AlbumManagerStartupFilter).
    document.documentElement.classList.remove('av-loading');
  }

  // A release picker lost focus: apply the updates held back while it was open.
  document.addEventListener('focusout', function (e) {
    if (e.target && e.target.matches && e.target.matches('.av-rel-select')) setTimeout(schedule, 0);
  }, true);

  var scheduled = false;
  function schedule() {
    if (scheduled) return;
    scheduled = true;
    requestAnimationFrame(function () {
      scheduled = false;
      sync();
    });
  }

  // Injected as soon as the script loads, so Lidarr's Rating column on artist pages
  // never renders visibly. Pure CSS: matches album rows by their link and the rating by
  // its CSS-module class prefix; the header is hidden by matching column position.
  function ensureEarlyStyle() {
    if (document.getElementById('av-early-style')) return;
    var star = '[class*="StarRating-starRating"]';
    var rules = ['tbody tr:has(a[href*="/album/"]) > td:has(' + star + '){display:none !important}',
      // The Library filtered by the header's search box: no dropdown over it.
      'html.av-searching [class*="ArtistSearchInput-artistContainer"]{display:none !important}',
      // A Spotify list's playlist picker: the header and 10 playlists (rows of 38.4px), then it scrolls.
      '[class*="PlaylistInput-playlistInputWrapper"] [class*="Table-tableContainer"]{max-height:423px;overflow-y:auto !important}',
      '[class*="PlaylistInput-playlistInputWrapper"] thead th{position:sticky;top:0;z-index:1;background-color:var(--modalBackgroundColor,#2a2a2a)}'];
    // The playlist list's dialog (the one with Jellyfin User): Monitor (the setting after Enable
    // Automatic Add), Monitor existing albums, Search for New Items and Monitor New Albums (the one
    // after Root Folder, first of the settings that end with Tags) do nothing there.
    var dialog = '[class*="ModalContent"]:has(input[name="jellyfinUser"]) ';
    var group = '[class*="FormGroup-group"]';
    [group + ':has(input[name="enableAutomaticAdd"]) + ' + group,
      group + ':has(input[name="shouldMonitorExisting"])',
      group + ':has(input[name="shouldSearch"])',
      'fieldset:has(input[name="tags"]) > legend + ' + group + ' + ' + group].forEach(function (s) { rules.push(dialog + s + '{display:none !important}'); });
    for (var n = 1; n <= 20; n++) {
      rules.push('table:has(> tbody > tr:has(a[href*="/album/"]) > td:nth-child(' + n + ') ' + star + ') > thead > tr > th:nth-child(' + n + '){display:none !important}');
    }
    var el = document.createElement('style');
    el.id = 'av-early-style';
    // One rule per insert: a browser without :has() drops just that rule, not the sheet.
    (document.head || document.documentElement).appendChild(el);
    rules.forEach(function (r) { try { el.sheet.insertRule(r, el.sheet.cssRules.length); } catch (e) {} });
  }
  ensureEarlyStyle();
  hookWebSocket();
  hookXhr();
  flushReleaseQueue();

  function start() {
    new MutationObserver(function (records) {
      for (var i = 0; i < records.length; i++) {
        var t = records[i].target;
        if (!(t.closest && t.closest(OWN_NODES))) { schedule(); return; }
      }
    }).observe(document.body, { childList: true, subtree: true });
    schedule();
    loadQueue();
  }

  if (document.body) start();
  else document.addEventListener('DOMContentLoaded', start);
})();
