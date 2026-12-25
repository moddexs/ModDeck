'use strict';

/* Core helpers, shared state, and data loading for Moddeck's website. */

const els = {};

const $ = (selector, root = document) => root.querySelector(selector);
const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));

function esc(value) {
  return String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
  }[ch]));
}

function hashString(value) {
  let hash = 2166136261;
  const text = String(value ?? '');
  for (let i = 0; i < text.length; i += 1) {
    hash ^= text.charCodeAt(i);
    hash = Math.imul(hash, 16777619);
  }
  return hash >>> 0;
}

function themeFor(gameOrMod) {
  const game = typeof gameOrMod === 'string' ? gameOrMod : (gameOrMod && gameOrMod.game) || '';
  return hashString(String(game).trim().toLowerCase()) % 8;
}

function monogramFor(game) {
  const cleaned = String(game || '')
    .replace(/^the\s+/i, '')
    .replace(/[^\p{L}\p{N}\s]/gu, ' ')
    .trim();
  const words = cleaned.split(/\s+/).filter((word) => /\p{L}/u.test(word));
  if (words.length >= 2) return (words[0][0] + words[1][0]).toUpperCase();
  const word = (words[0] || cleaned || 'M').replace(/[^\p{L}\p{N}]/gu, '');
  return (word.slice(0, 2) || 'MD').toUpperCase();
}

function authorInitial(name) {
  const text = String(name || '').trim();
  return (text ? Array.from(text)[0] : '?').toUpperCase();
}

function formatBytes(bytes) {
  const value = Number(bytes) || 0;
  if (value <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const index = Math.min(units.length - 1, Math.floor(Math.log(value) / Math.log(1024)));
  const size = value / (1024 ** index);
  const digits = index === 0 || size >= 100 ? 0 : 1;
  return `${size.toFixed(digits).replace(/\.0$/, '')} ${units[index]}`;
}

function formatCount(value) {
  const n = Number(value) || 0;
  if (n >= 1e6) return `${(n / 1e6).toFixed(n >= 1e7 ? 0 : 1).replace(/\.0$/, '')}M`;
  if (n >= 1e3) return `${(n / 1e3).toFixed(n >= 1e4 ? 0 : 1).replace(/\.0$/, '')}K`;
  return String(n);
}

function timeAgo(iso) {
  const then = Date.parse(iso);
  if (!then) return 'just now';
  const seconds = Math.max(0, (Date.now() - then) / 1000);
  if (seconds < 45) return 'just now';
  if (seconds < 3600) return `${Math.max(1, Math.floor(seconds / 60))}m ago`;
  if (seconds < 86400) return `${Math.floor(seconds / 3600)}h ago`;
  if (seconds < 2592000) return `${Math.floor(seconds / 86400)}d ago`;
  const date = new Date(then);
  const sameYear = date.getFullYear() === new Date().getFullYear();
  return date.toLocaleDateString(undefined, sameYear
    ? { month: 'short', day: 'numeric' }
    : { month: 'short', day: 'numeric', year: 'numeric' });
}

function extLabel(filename) {
  const name = String(filename || '');
  const dot = name.lastIndexOf('.');
  if (dot <= 0 || dot === name.length - 1) return 'FILE';
  const ext = name.slice(dot + 1).replace(/[^A-Za-z0-9]/g, '').slice(0, 6);
  return (ext || 'FILE').toUpperCase();
}

function filePillText(mod) {
  return `${extLabel(mod.filename)} · ${formatBytes(mod.sizeBytes)}`;
}

async function api(path, options = {}) {
  const opts = { credentials: 'same-origin', ...options };
  if (opts.body && typeof opts.body === 'string' && !opts.headers) {
    opts.headers = { 'Content-Type': 'application/json' };
  }
  let response;
  try {
    response = await fetch(path, opts);
  } catch (error) {
    if (error && error.name === 'AbortError') throw error;
    throw new Error('Could not reach the Moddeck server. Check your connection and try again.');
  }
  let data = null;
  try { data = await response.json(); } catch (error) { data = null; }
  if (!response.ok) {
    const err = new Error((data && data.error) || `Request failed (${response.status}).`);
    err.status = response.status;
    err.field = data && data.field;
    throw err;
  }
  return data;
}

const state = {
  user: null,
  loadedOnce: false,
  loading: false,
  listAbort: null,
  listReqId: 0,
  filters: { q: '', game: '', sort: 'new', mine: false },
  mods: [],
  games: [],
  latest: [],
  stats: { mods: 0, creators: 0, downloads: 0, games: 0 },
  live: { connected: false, everConnected: false, hadError: false },
  eventSource: null,
  statsTimer: null,
  config: { appInfo: null, maxUploadBytes: 300 * 1024 * 1024 },
  emptyAction: 'upload',
  pendingUpload: false,
  authMode: 'login',
  uploadFile: null,
  uploadXhr: null,
  uploading: false,
  deletingIds: new Set(),
  detailMod: null,
  searchTimer: null,
};

/* ------------------------------ Feed rendering ----------------------------- */

function coverHtml(mod, extraClass = '') {
  const classes = `${extraClass ? `${extraClass} ` : ''}mod-cover theme-${themeFor(mod.game)}`;
  return `<div class="${classes}">
    <span class="cover-ring"></span>
    <span class="cover-bar"></span>
    <span class="cover-dots"></span>
    <span class="cover-mono">${esc(monogramFor(mod.game))}</span>
    <span class="game-pill">${esc(mod.game)}</span>
    <span class="file-pill">${esc(filePillText(mod))}</span>
  </div>`;
}

function modCardHtml(mod, entering = false) {
  const own = !!(state.user && mod.author && mod.author.id === state.user.id);
  const tags = Array.isArray(mod.tags) ? mod.tags : [];
  const visibleTags = tags.slice(0, 3)
    .map((tag) => `<span class="mod-tag">#${esc(tag)}</span>`)
    .join('');
  const extraTags = tags.length > 3
    ? `<span class="mod-tag more">+${tags.length - 3}</span>`
    : '';
  const author = (mod.author && mod.author.username) || 'unknown';
  return `<article class="mod-card${entering ? ' is-entering' : ''}" tabindex="0" role="button"
      aria-label="${esc(mod.name)} — view mod details" data-mod-id="${esc(mod.id)}">
    ${coverHtml(mod)}
    <div class="mod-body">
      <div class="mod-meta-row">
        <span class="version-pill">v${esc(mod.version)}</span>
        <span>${esc(timeAgo(mod.createdAt))}</span>
        ${own ? '<span class="owner-tag">Yours</span>' : ''}
      </div>
      <h3 class="mod-title">${esc(mod.name)}</h3>
      <p class="mod-summary">${esc(mod.summary)}</p>
      <div class="mod-tags">${visibleTags}${extraTags}</div>
      <div class="mod-footer">
        <div class="author">
          <span class="avatar avatar-sm">${esc(authorInitial(author))}</span>
          <div class="author-text">
            <span class="author-name">${esc(author)}</span>
            <span class="author-time">${esc(timeAgo(mod.createdAt))}</span>
          </div>
        </div>
        <div class="mod-actions">
          <span class="dl-count" title="Downloads">
            <svg class="icon icon-14"><use href="#i-download"/></svg>
            <span data-dl-for="${esc(mod.id)}">${formatCount(mod.downloads)}</span>
          </span>
          <button type="button" class="btn-download" data-action="download-mod" data-mod-id="${esc(mod.id)}"
            aria-label="Download ${esc(mod.name)}">
            <svg class="icon icon-14"><use href="#i-download"/></svg> Download
          </button>
        </div>
      </div>
    </div>
  </article>`;
}

function skeletonCardHtml() {
  return `<div class="skeleton-card" aria-hidden="true">
    <div class="sk-cover"></div>
    <div class="sk-body">
      <div class="sk-line w-30"></div>
      <div class="sk-line w-70"></div>
      <div class="sk-line w-95"></div>
      <div class="sk-line w-55"></div>
      <div class="sk-foot"><div class="sk-line sk-avatar"></div><div class="sk-line sk-btn"></div></div>
    </div>
  </div>`;
}

function renderSkeletons(count = 6) {
  els.modGrid.innerHTML = Array.from({ length: count }, skeletonCardHtml).join('');
  els.modGrid.setAttribute('aria-busy', 'true');
  els.modGrid.classList.remove('is-refreshing');
  els.feedEmpty.hidden = true;
}

function syncClearButton() {
  const f = state.filters;
  els.clearFilters.hidden = !(f.q || f.game || f.mine);
}

function feedCountText() {
  const count = state.mods.length;
  const f = state.filters;
  if (!state.loadedOnce) return 'Loading the library…';
  if (!count) return 'No mods to show';
  const bits = [`${count} mod${count === 1 ? '' : 's'}`];
  if (f.mine) bits.push('in your uploads');
  if (f.game) bits.push(`for ${f.game}`);
  if (f.q) bits.push(`matching “${f.q}”`);
  return bits.join(' ');
}

function setEmptyState({ title, text, actionLabel, action, icon = 'upload' }) {
  els.feedEmpty.hidden = false;
  els.feedEmptyTitle.textContent = title;
  els.feedEmptyText.textContent = text;
  els.feedEmptyAction.dataset.emptyAction = action;
  els.feedEmptyAction.innerHTML = `<svg class="icon icon-16"><use href="#i-${icon}"/></svg> ${esc(actionLabel)}`;
  state.emptyAction = action;
}

function showEmptyForFilters() {
  const f = state.filters;
  if (f.mine) {
    setEmptyState({
      title: 'No uploads yet.',
      text: 'Mods you publish will show up here. Pick a game, drop your file, and everyone sees it instantly.',
      actionLabel: 'Upload a mod', action: 'upload', icon: 'upload'
    });
  } else if (f.q || f.game) {
    const parts = [];
    if (f.game) parts.push(`the game “${f.game}”`);
    if (f.q) parts.push(`the search “${f.q}”`);
    setEmptyState({
      title: 'No mods match that.',
      text: `Nothing in the library matches ${parts.join(' and ')} right now. Try another search or clear the filters.`,
      actionLabel: 'Clear filters', action: 'clear', icon: 'search'
    });
  } else {
    setEmptyState({
      title: 'The library is warming up.',
      text: 'Be the first to share a mod. Pick the game, drop a file, and watch it appear for everyone instantly.',
      actionLabel: 'Upload the first mod', action: 'upload', icon: 'upload'
    });
  }
}

function showFeedError(message) {
  state.mods = [];
  els.modGrid.innerHTML = '';
  els.modGrid.setAttribute('aria-busy', 'false');
  els.modGrid.classList.remove('is-refreshing');
  setEmptyState({
    title: 'Could not reach the library.',
    text: `${message} Make sure the Moddeck server is running, then try again.`,
    actionLabel: 'Try again', action: 'retry', icon: 'sparkles'
  });
  els.feedCount.textContent = 'The library failed to load';
  syncClearButton();
}

function renderMods({ highlightId = null } = {}) {
  els.modGrid.setAttribute('aria-busy', 'false');
  els.modGrid.classList.remove('is-refreshing');
  if (!state.mods.length) {
    els.modGrid.innerHTML = '';
    showEmptyForFilters();
  } else {
    els.feedEmpty.hidden = true;
    els.modGrid.innerHTML = state.mods
      .map((mod) => modCardHtml(mod, mod.id === highlightId))
      .join('');
  }
  els.feedCount.textContent = feedCountText();
  syncClearButton();
}

function renderGames() {
  const total = state.games.reduce((sum, game) => sum + (Number(game.count) || 0), 0);
  const active = state.filters.game.toLowerCase();
  const allChip = `<button type="button" class="chip${active ? '' : ' is-active'}" data-game-filter="">
      All games <span class="chip-count">${formatCount(total)}</span>
    </button>`;
  const gameChips = state.games.map((game) => {
    const isActive = game.name.toLowerCase() === active;
    return `<button type="button" class="chip${isActive ? ' is-active' : ''}" data-game-filter="${esc(game.name)}">
        ${esc(game.name)} <span class="chip-count">${formatCount(game.count)}</span>
      </button>`;
  }).join('');
  els.gameChips.innerHTML = allChip + gameChips;
  els.gamesSummary.textContent = state.games.length
    ? `${state.games.length} game${state.games.length === 1 ? '' : 's'} · ${total} mod${total === 1 ? '' : 's'}`
    : 'No games yet — add the first one';
}

function renderStats() {
  const stats = state.stats;
  els.statMods.textContent = formatCount(stats.mods);
  els.statCreators.textContent = formatCount(stats.creators);
  els.statDownloads.textContent = formatCount(stats.downloads);
  els.statGames.textContent = formatCount(stats.games);
  els.previewCount.textContent = `${formatCount(stats.mods)} mod${Number(stats.mods) === 1 ? '' : 's'} live`;
}

function renderPreview({ freshId = null } = {}) {
  const latest = state.latest;
  if (!latest.length) {
    els.previewList.innerHTML = `<div class="mini-empty">Nothing here yet<span>New mods land here the instant they are published.</span></div>`;
    els.previewDropName.textContent = 'Waiting for mods…';
    els.previewDropGame.textContent = 'The live feed updates right here';
  } else {
    els.previewList.innerHTML = latest.map((mod) => {
      const author = (mod.author && mod.author.username) || 'unknown';
      return `<button type="button" class="mini-mod${mod.id === freshId ? ' is-fresh' : ''}" data-mod-id="${esc(mod.id)}"
          aria-label="Open ${esc(mod.name)}">
          <span class="mini-cover theme-${themeFor(mod.game)}">${esc(monogramFor(mod.game))}</span>
          <span class="mini-info">
            <strong>${esc(mod.name)}</strong>
            <span>${esc(mod.game)} · by ${esc(author)}</span>
          </span>
          <span class="mini-dl"><svg class="icon icon-12"><use href="#i-download"/></svg>
            <span data-dl-for="${esc(mod.id)}">${formatCount(mod.downloads)}</span></span>
        </button>`;
    }).join('');
    const top = latest[0];
    els.previewDropName.textContent = top.name;
    els.previewDropGame.textContent = `${top.game} · by ${(top.author && top.author.username) || 'unknown'}`;
  }
  renderStats();
  if (freshId) {
    els.previewDrop.classList.remove('pop');
    void els.previewDrop.offsetWidth;
    els.previewDrop.classList.add('pop');
  }
}

function updateLiveUI() {
  const live = state.live;
  const offline = !live.connected && (live.everConnected || live.hadError);
  const connecting = !live.connected && !offline;
  els.livePill.classList.toggle('is-offline', offline);
  els.previewLive.classList.toggle('is-offline', offline);
  els.footerBadge.classList.toggle('is-offline', offline);
  if (live.connected) {
    els.liveText.textContent = 'Live · new mods appear instantly';
    els.previewLiveText.textContent = 'Live';
    els.footerLiveText.textContent = 'Live feed online';
  } else if (offline) {
    els.liveText.textContent = 'Reconnecting to live feed…';
    els.previewLiveText.textContent = 'Reconnecting';
    els.footerLiveText.textContent = 'Live feed reconnecting…';
  } else {
    els.liveText.textContent = connecting ? 'Connecting to live feed…' : 'Live feed';
    els.previewLiveText.textContent = 'Live';
    els.footerLiveText.textContent = 'Connecting live feed…';
  }
}

function updateConfigUI() {
  els.uploadLimitLabel.textContent = formatBytes(state.config.maxUploadBytes);
  const info = state.config.appInfo;
  if (!info) return;
  if (info.available) {
    els.dlSize.textContent = formatBytes(info.sizeBytes);
    els.dlMeta.textContent = `Windows 10 / 11 · 64-bit · v${info.version}`;
    els.downloadBtn.href = `/downloads/${encodeURIComponent(info.filename)}`;
    els.downloadBtn.setAttribute('download', info.filename);
    els.downloadBtn.classList.remove('is-unavailable');
    els.downloadBtn.removeAttribute('aria-disabled');
    els.downloadBtnLabel.textContent = 'Download for Windows';
  } else {
    els.dlSize.textContent = '';
    els.dlMeta.textContent = 'Build the desktop app to enable this download';
    els.downloadBtn.classList.add('is-unavailable');
    els.downloadBtn.setAttribute('aria-disabled', 'true');
    els.downloadBtnLabel.textContent = 'Desktop build not found yet';
  }
}

/* ------------------------------- Data loading ------------------------------ */

function modMatchesFilters(mod) {
  const f = state.filters;
  if (f.mine) {
    if (!state.user || !mod.author || mod.author.id !== state.user.id) return false;
  }
  if (f.game && String(mod.game).toLowerCase() !== f.game.toLowerCase()) return false;
  if (f.q) {
    const haystack = [
      mod.name, mod.game, mod.summary, mod.version,
      ...(Array.isArray(mod.tags) ? mod.tags : []),
      (mod.author && mod.author.username) || ''
    ].join(' ').toLowerCase();
    if (!haystack.includes(f.q.trim().toLowerCase())) return false;
  }
  return true;
}

function ingestMod(mod, { highlight = false } = {}) {
  if (!mod || !mod.id) return;
  const inListBefore = state.mods.some((item) => item.id === mod.id);
  const inLatestBefore = state.latest.some((item) => item.id === mod.id);
  const wasKnown = inListBefore || inLatestBefore;

  if (!inLatestBefore) {
    state.latest = [mod, ...state.latest].slice(0, 3);
    renderPreview({ freshId: mod.id });
  } else {
    state.latest = state.latest.map((item) => (item.id === mod.id ? mod : item));
  }

  if (!wasKnown) {
    state.stats.mods = (Number(state.stats.mods) || 0) + 1;
    const key = String(mod.game).toLowerCase();
    const existingGame = state.games.find((game) => game.name.toLowerCase() === key);
    if (existingGame) existingGame.count += 1;
    else state.games.unshift({ name: mod.game, count: 1 });
    renderGames();
    renderStats();
  }

  if (modMatchesFilters(mod) && !inListBefore) {
    state.mods = [mod, ...state.mods];
    renderMods({ highlightId: highlight ? mod.id : null });
  } else if (inListBefore) {
    state.mods = state.mods.map((item) => (item.id === mod.id ? mod : item));
  }
}

function applyDownloadCount(id, downloads) {
  const update = (mod) => {
    if (mod && mod.id === id) mod.downloads = downloads;
  };
  state.mods.forEach(update);
  state.latest.forEach(update);
  update(state.detailMod);
  document.querySelectorAll('[data-dl-for]').forEach((node) => {
    if (node.dataset.dlFor === id) node.textContent = formatCount(downloads);
  });
}

function removeMod(id, { remote = false, deletedMod = null } = {}) {
  const inList = state.mods.find((item) => item.id === id);
  const inLatest = state.latest.find((item) => item.id === id);
  const inDetail = state.detailMod && state.detailMod.id === id ? state.detailMod : null;
  const removed = inList || inLatest || inDetail || deletedMod;
  if (!removed) return;

  state.mods = state.mods.filter((item) => item.id !== id);
  state.latest = state.latest.filter((item) => item.id !== id);
  state.stats.mods = Math.max(0, (Number(state.stats.mods) || 0) - 1);

  const key = String(removed.game || '').toLowerCase();
  const game = state.games.find((entry) => entry.name.toLowerCase() === key);
  if (game) {
    game.count = Math.max(0, game.count - 1);
    if (game.count === 0) state.games = state.games.filter((entry) => entry !== game);
  }

  if (inDetail) {
    state.detailMod = null;
    closeDialog('mod-dialog', { force: true });
  }
  renderGames();
  renderStats();
  renderPreview();
  if (inList) renderMods();
  if (remote) {
    toast({
      title: 'A mod was removed',
      text: `${removed.name} was taken down by its creator.`,
      icon: 'trash'
    });
  }
  if (state.filters.game && !state.games.some((g) => g.name.toLowerCase() === key)) {
    state.filters.game = '';
    syncFilterControls();
    loadMods();
  }
}

async function loadMods({ silent = false } = {}) {
  if (state.listAbort) state.listAbort.abort();
  const controller = new AbortController();
  state.listAbort = controller;
  const reqId = ++state.listReqId;
  state.loading = true;

  if (!silent) {
    els.modGrid.setAttribute('aria-busy', 'true');
    if (!state.mods.length) renderSkeletons(6);
    else els.modGrid.classList.add('is-refreshing');
  }

  const params = new URLSearchParams();
  if (state.filters.q) params.set('q', state.filters.q);
  if (state.filters.game) params.set('game', state.filters.game);
  params.set('sort', state.filters.sort || 'new');
  if (state.filters.mine && state.user) params.set('mine', '1');

  try {
    const data = await api(`/api/mods?${params.toString()}`, { signal: controller.signal });
    if (reqId !== state.listReqId) return;
    state.mods = Array.isArray(data.mods) ? data.mods : [];
    state.games = Array.isArray(data.games) ? data.games : [];
    state.loadedOnce = true;
    state.loading = false;
    state.listAbort = null;
    els.modGrid.classList.remove('is-refreshing');
    renderGames();
    renderMods();
  } catch (error) {
    if (error && error.name === 'AbortError') return;
    if (reqId !== state.listReqId) return;
    state.loading = false;
    state.listAbort = null;
    state.loadedOnce = false;
    if (!silent) showFeedError(error.message || 'The request failed.');
    else toastError('Could not refresh mods', error.message || 'Please try again.');
  }
}

async function loadLatest() {
  try {
    const data = await api('/api/mods?sort=new');
    state.latest = (data.mods || []).slice(0, 3);
  } catch (error) {
    // Leave whatever we already have; the main feed handles connection errors.
  }
  renderPreview();
}

async function loadStats() {
  try {
    const data = await api('/api/stats');
    state.stats = {
      mods: Number(data.mods) || 0,
      creators: Number(data.creators) || 0,
      downloads: Number(data.downloads) || 0,
      games: Number(data.games) || 0
    };
    renderStats();
  } catch (error) {
    // Stats are non-critical; keep the last known values.
  }
}

async function loadAppInfo() {
  try {
    const info = await api('/api/app-info');
    state.config.appInfo = info;
    if (Number.isFinite(info.maxUploadBytes) && info.maxUploadBytes > 0) {
      state.config.maxUploadBytes = info.maxUploadBytes;
    }
  } catch (error) {
    // The download card simply stays in its default state.
  }
  updateConfigUI();
}

function scheduleStatsRefresh() {
  clearTimeout(state.statsTimer);
  state.statsTimer = setTimeout(() => { loadStats(); }, 400);
}

/* --------------------------------- Live feed -------------------------------- */

function handleLiveEvent(event) {
  if (!event || typeof event !== 'object') return;
  if (event.type === 'mod:new' && event.mod) {
    const mod = event.mod;
    const own = !!(state.user && mod.author && mod.author.id === state.user.id);
    ingestMod(mod, { highlight: true });
    if (!own) {
      toast({
        title: 'New mod just dropped',
        text: `${mod.name} · ${mod.game} · by ${(mod.author && mod.author.username) || 'someone'}`,
        icon: 'sparkles',
        coverMod: mod,
        modId: mod.id,
        duration: 6500
      });
    }
    scheduleStatsRefresh();
  } else if (event.type === 'mod:download' && event.id) {
    applyDownloadCount(event.id, Number(event.downloads) || 0);
  } else if (event.type === 'mod:deleted' && event.id) {
    if (state.deletingIds.has(event.id)) {
      state.deletingIds.delete(event.id);
      return;
    }
    removeMod(event.id, { remote: true, deletedMod: event.mod || null });
    scheduleStatsRefresh();
  }
}

function refreshAfterReconnect() {
  if (!state.loadedOnce) loadMods();
  else loadMods({ silent: true });
  loadLatest();
  loadStats();
}

function connectLive() {
  if (!('EventSource' in window)) {
    state.live.hadError = true;
    updateLiveUI();
    return;
  }
  const source = new EventSource('/api/events');
  state.eventSource = source;
  source.onopen = () => {
    const wasReconnect = state.live.everConnected || state.live.hadError;
    state.live.connected = true;
    state.live.everConnected = true;
    state.live.hadError = false;
    updateLiveUI();
    if (wasReconnect) refreshAfterReconnect();
  };
  source.onerror = () => {
    state.live.connected = false;
    state.live.hadError = true;
    updateLiveUI();
  };
  source.onmessage = (event) => {
    let data;
    try { data = JSON.parse(event.data); } catch (error) { return; }
    handleLiveEvent(data);
  };
}
