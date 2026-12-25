'use strict';

/* Modals, auth, uploads, live search/detail actions, and app bootstrap. */

const ID_KEYS = [
  'site-header', 'nav-toggle', 'mobile-menu', 'user-menu', 'user-trigger', 'user-avatar', 'user-name',
  'user-dropdown', 'user-avatar-2', 'user-name-2', 'user-email',
  'stat-mods', 'stat-creators', 'stat-downloads', 'stat-games',
  'preview-drop', 'preview-drop-name', 'preview-drop-game', 'preview-list', 'preview-user-avatar',
  'preview-user-name', 'preview-user-sub', 'preview-live', 'preview-live-text', 'preview-count',
  'marquee-track', 'live-pill', 'live-text', 'games-summary', 'game-chips', 'search-input', 'mine-toggle',
  'sort-select', 'feed-count', 'clear-filters', 'mod-grid', 'feed-empty', 'feed-empty-title',
  'feed-empty-text', 'feed-empty-action', 'download-btn', 'download-btn-label', 'dl-size', 'dl-meta',
  'desktop-server-url', 'year', 'footer-live-text',
  'auth-dialog', 'login-form', 'login-error', 'login-identifier', 'login-password', 'login-submit',
  'register-form', 'register-error', 'reg-username', 'reg-email', 'reg-password', 'register-submit',
  'auth-eyebrow', 'auth-heading', 'auth-sub',
  'upload-dialog', 'upload-form', 'upload-error', 'up-game', 'quick-games-toggle', 'quick-games',
  'up-name', 'up-version', 'up-summary', 'summary-count', 'up-description', 'description-count',
  'up-tags', 'up-file', 'upload-limit-label', 'dropzone', 'dz-empty', 'dz-file', 'dz-filename',
  'dz-filesize', 'dz-remove', 'up-progress', 'up-progress-text', 'up-progress-pct', 'up-progress-bar',
  'upload-submit', 'upload-cancel',
  'mod-dialog', 'mod-detail', 'toasts'
];

function cacheDom() {
  const toKey = (id) => id.replace(/-([a-z0-9])/g, (_, ch) => ch.toUpperCase());
  ID_KEYS.forEach((id) => { els[toKey(id)] = document.getElementById(id); });
  els.footerBadge = document.querySelector('.footer-badge');
  els.authTabs = $$('[role="tab"][data-auth-tab]', els.authDialog);
  els.uploadClose = els.uploadDialog.querySelector('.modal-close');
  els.userMenu = document.getElementById('user-menu');
}

function showFormError(node, message) {
  if (!node) return;
  node.textContent = message;
  node.hidden = false;
}

function hideFormError(node) {
  if (!node) return;
  node.textContent = '';
  node.hidden = true;
}

function markInvalid(node) {
  if (node) node.classList.add('is-invalid');
}

function clearInvalid(root) {
  $$('.is-invalid', root).forEach((node) => node.classList.remove('is-invalid'));
}

function setButtonLoading(button, loading) {
  if (!button) return;
  button.classList.toggle('is-loading', loading);
  button.disabled = loading;
}

function syncModalBodyClass() {
  document.body.classList.toggle('modal-open', !!document.querySelector('dialog[open]'));
}

function closeDialog(id, { force = false } = {}) {
  const dialog = document.getElementById(id);
  if (!dialog || !dialog.open) return;
  if (id === 'upload-dialog' && state.uploading && !force) return;
  dialog.close();
}

/* ------------------------------ Header & menus ------------------------------ */

function openMobileMenu() {
  els.mobileMenu.hidden = false;
  els.navToggle.setAttribute('aria-expanded', 'true');
  els.siteHeader.classList.add('menu-open');
}

function closeMobileMenu() {
  if (els.mobileMenu.hidden) return;
  els.mobileMenu.hidden = true;
  els.navToggle.setAttribute('aria-expanded', 'false');
  els.siteHeader.classList.remove('menu-open');
}

function toggleMobileMenu() {
  if (els.mobileMenu.hidden) openMobileMenu();
  else closeMobileMenu();
}

function closeUserMenu() {
  if (!els.userDropdown || !els.userTrigger) return;
  els.userDropdown.hidden = true;
  els.userTrigger.setAttribute('aria-expanded', 'false');
}

function syncFilterControls() {
  els.searchInput.value = state.filters.q;
  els.sortSelect.value = state.filters.sort;
  els.mineToggle.hidden = !state.user;
  els.mineToggle.classList.toggle('is-active', !!(state.user && state.filters.mine));
  els.mineToggle.setAttribute('aria-pressed', String(!!(state.user && state.filters.mine)));
  syncClearButton();
}

function renderAuthUI() {
  const user = state.user;
  $$('[data-auth="guest"]').forEach((node) => { node.hidden = !!user; });
  $$('[data-auth="user"]').forEach((node) => { node.hidden = !user; });

  if (user) {
    const initial = authorInitial(user.username);
    els.userAvatar.textContent = initial;
    els.userAvatar2.textContent = initial;
    els.userName.textContent = user.username;
    els.userName2.textContent = user.username;
    els.userEmail.textContent = user.email || '';
    $$('.mobile-user-name').forEach((node) => { node.textContent = user.username; });
    els.previewUserAvatar.textContent = initial;
    els.previewUserName.textContent = user.username;
    els.previewUserSub.textContent = 'Synced live';
  } else {
    els.previewUserAvatar.textContent = 'G';
    els.previewUserName.textContent = 'Guest';
    els.previewUserSub.textContent = 'Sign in to sync';
    if (state.filters.mine) state.filters.mine = false;
  }

  closeUserMenu();
  syncFilterControls();
}

function initStatic() {
  if (els.year) els.year.textContent = String(new Date().getFullYear());
  if (els.desktopServerUrl) els.desktopServerUrl.textContent = location.origin;
  if (els.marqueeTrack) els.marqueeTrack.innerHTML += els.marqueeTrack.innerHTML;
  syncFilterControls();
  updateLiveUI();
  updateConfigUI();
}

/* ---------------------------------- Auth ----------------------------------- */

const AUTH_COPY = {
  login: {
    eyebrow: 'Welcome back',
    heading: 'Sign in to Moddeck',
    sub: 'Pick up where you left off, upload mods, and keep your library in sync.'
  },
  register: {
    eyebrow: "Join Moddeck — it's free",
    heading: 'Create your account',
    sub: 'One account for the website and desktop app. Publish your first mod in under a minute.'
  }
};

function setAuthMode(mode) {
  state.authMode = mode === 'register' ? 'register' : 'login';
  const isLogin = state.authMode === 'login';
  const copy = AUTH_COPY[state.authMode];
  els.authEyebrow.textContent = copy.eyebrow;
  els.authHeading.textContent = copy.heading;
  els.authSub.textContent = copy.sub;
  els.loginForm.hidden = !isLogin;
  els.registerForm.hidden = isLogin;
  els.authTabs.forEach((tab) => {
    tab.setAttribute('aria-selected', String(tab.dataset.authTab === state.authMode));
  });
  hideFormError(els.loginError);
  hideFormError(els.registerError);
  clearInvalid(els.authDialog);
}

function openAuth(mode = 'login', { thenUpload = false } = {}) {
  state.pendingUpload = !!thenUpload;
  setAuthMode(mode);
  if (!els.authDialog.open) {
    els.authDialog.showModal();
    syncModalBodyClass();
  }
  setTimeout(() => {
    if (!els.authDialog.open) return;
    const target = state.authMode === 'login' ? els.loginIdentifier : els.regUsername;
    if (target) target.focus();
  }, 60);
}

function completeAuth(user, mode) {
  const shouldUpload = state.pendingUpload;
  state.pendingUpload = false;
  state.user = user;
  els.loginForm.reset();
  els.registerForm.reset();
  hideFormError(els.loginError);
  hideFormError(els.registerError);
  clearInvalid(els.authDialog);
  closeDialog('auth-dialog');
  renderAuthUI();
  if (state.filters.mine) loadMods();

  toast({
    title: mode === 'register' ? `Welcome to Moddeck, ${user.username}!` : `Welcome back, ${user.username}!`,
    text: mode === 'register' ? 'Your account is ready. Time to share something.' : 'You are signed in. Your library is in sync.',
    icon: 'check'
  });

  if (shouldUpload) {
    setTimeout(() => { openUpload(); }, 90);
  }
}

async function handleLoginSubmit(event) {
  event.preventDefault();
  hideFormError(els.loginError);
  clearInvalid(els.loginForm);
  const identifier = els.loginIdentifier.value.trim();
  const password = els.loginPassword.value;
  if (!identifier || !password) {
    showFormError(els.loginError, 'Enter your username/email and password.');
    markInvalid(!identifier ? els.loginIdentifier : els.loginPassword);
    return;
  }
  setButtonLoading(els.loginSubmit, true);
  try {
    const data = await api('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ identifier, password })
    });
    completeAuth(data.user, 'login');
  } catch (error) {
    showFormError(els.loginError, error.message || 'Could not sign in. Please try again.');
    if (error.field === 'password') markInvalid(els.loginPassword);
    else if (error.field) markInvalid(els.loginIdentifier);
  } finally {
    setButtonLoading(els.loginSubmit, false);
  }
}

async function handleRegisterSubmit(event) {
  event.preventDefault();
  hideFormError(els.registerError);
  clearInvalid(els.registerForm);
  const username = els.regUsername.value.trim();
  const email = els.regEmail.value.trim();
  const password = els.regPassword.value;

  if (!/^[A-Za-z0-9_]{3,20}$/.test(username)) {
    showFormError(els.registerError, 'Username must be 3–20 characters using letters, numbers, or underscores.');
    markInvalid(els.regUsername);
    els.regUsername.focus();
    return;
  }
  if (!/^[^@\s]+@[^@\s]+\.[^@\s]{2,}$/.test(email)) {
    showFormError(els.registerError, 'Enter a valid email address.');
    markInvalid(els.regEmail);
    els.regEmail.focus();
    return;
  }
  if (password.length < 8) {
    showFormError(els.registerError, 'Password must be at least 8 characters long.');
    markInvalid(els.regPassword);
    els.regPassword.focus();
    return;
  }

  setButtonLoading(els.registerSubmit, true);
  try {
    const data = await api('/api/auth/register', {
      method: 'POST',
      body: JSON.stringify({ username, email, password })
    });
    completeAuth(data.user, 'register');
  } catch (error) {
    showFormError(els.registerError, error.message || 'Could not create your account. Please try again.');
    if (error.field === 'username') markInvalid(els.regUsername);
    else if (error.field === 'email') markInvalid(els.regEmail);
    else if (error.field === 'password') markInvalid(els.regPassword);
  } finally {
    setButtonLoading(els.registerSubmit, false);
  }
}

async function doLogout() {
  closeMobileMenu();
  closeUserMenu();
  try {
    await api('/api/auth/logout', { method: 'POST' });
  } catch (error) {
    toastError('Could not sign out', error.message || 'Please try again.');
    return;
  }
  state.user = null;
  state.filters.mine = false;
  renderAuthUI();
  loadMods();
  toast({ title: 'Signed out', text: 'You can sign back in any time.', icon: 'log-out' });
}

/* --------------------------------- Upload ---------------------------------- */

function updateCharCounts() {
  if (els.summaryCount) els.summaryCount.textContent = String(els.upSummary.value.length);
  if (els.descriptionCount) els.descriptionCount.textContent = String(els.upDescription.value.length);
  if (els.upDescription) {
    els.upDescription.style.height = 'auto';
    els.upDescription.style.height = `${Math.min(180, Math.max(86, els.upDescription.scrollHeight))}px`;
  }
}

function setUploadFile(file) {
  hideFormError(els.uploadError);
  els.upFile.classList.remove('is-invalid');
  if (!file) {
    state.uploadFile = null;
    els.upFile.value = '';
    els.dzEmpty.hidden = false;
    els.dzFile.hidden = true;
    els.dropzone.classList.remove('has-file');
    return;
  }
  const limit = state.config.maxUploadBytes;
  if (file.size <= 0) {
    state.uploadFile = null;
    els.upFile.value = '';
    els.dzEmpty.hidden = false;
    els.dzFile.hidden = true;
    showFormError(els.uploadError, `“${file.name}” is empty. Choose a file that contains your mod.`);
    return;
  }
  if (file.size > limit) {
    state.uploadFile = null;
    els.upFile.value = '';
    els.dzEmpty.hidden = false;
    els.dzFile.hidden = true;
    showFormError(els.uploadError, `“${file.name}” is ${formatBytes(file.size)}. The upload limit is ${formatBytes(limit)}.`);
    return;
  }
  state.uploadFile = file;
  els.dzEmpty.hidden = true;
  els.dzFile.hidden = false;
  els.dzFilename.textContent = file.name;
  els.dzFilesize.textContent = `${formatBytes(file.size)} · ready to upload`;
  els.dropzone.classList.add('has-file');
}

function resetUploadForm() {
  els.uploadForm.reset();
  els.upVersion.value = '1.0.0';
  clearInvalid(els.uploadForm);
  hideFormError(els.uploadError);
  setUploadFile(null);
  setUploadProgress(null);
  updateCharCounts();
  els.quickGames.hidden = true;
  els.quickGamesToggle.setAttribute('aria-expanded', 'false');
  els.uploadError.hidden = true;
}

function setUploadProgress(fraction) {
  if (fraction === null || fraction === undefined) {
    els.upProgress.hidden = true;
    els.upProgressBar.style.width = '0%';
    els.upProgressPct.textContent = '0%';
    els.upProgressText.textContent = 'Uploading…';
    return;
  }
  const pct = Math.max(0, Math.min(100, Math.round(fraction * 100)));
  els.upProgress.hidden = false;
  els.upProgressBar.style.width = `${pct}%`;
  els.upProgressPct.textContent = `${pct}%`;
  els.upProgressText.textContent = pct >= 100 ? 'Finishing up on the server…' : 'Uploading your mod…';
}

function openUpload() {
  if (!state.user) {
    openAuth('login', { thenUpload: true });
    toast({ title: 'Sign in to upload', text: 'Create a free account or log in — your upload form opens right after.', icon: 'upload' });
    return;
  }
  if (els.uploadDialog.open) return;
  if (state.uploading) return;
  resetUploadForm();
  els.uploadDialog.showModal();
  syncModalBodyClass();
  setTimeout(() => { if (els.uploadDialog.open) els.upGame.focus(); }, 60);
}

function validateUpload() {
  clearInvalid(els.uploadForm);
  hideFormError(els.uploadError);
  const game = els.upGame.value.trim();
  const name = els.upName.value.trim();
  const version = els.upVersion.value.trim() || '1.0.0';
  const summary = els.upSummary.value.trim();

  const fail = (field, message, input) => {
    showFormError(els.uploadError, message);
    if (input) { markInvalid(input); input.focus(); }
    return { ok: false, field };
  };

  if (!game) return fail('game', 'Tell people which game this mod is for.', els.upGame);
  if (game.length > 60) return fail('game', 'Game name is too long (60 characters max).', els.upGame);
  if (name.length < 2) return fail('name', 'Give your mod a name (at least 2 characters).', els.upName);
  if (!/^[A-Za-z0-9._+\- ]{1,24}$/.test(version)) {
    return fail('version', 'Version can use letters, numbers, dots, dashes, plus signs, and spaces.', els.upVersion);
  }
  if (summary.length < 8) return fail('summary', 'Add a short summary (at least 8 characters) so people know what it does.', els.upSummary);
  if (!state.uploadFile) {
    setUploadFile(null);
    showFormError(els.uploadError, 'Choose the mod file you want to upload.');
    els.dropzone.classList.add('is-invalid');
    els.dropzone.focus();
    return { ok: false, field: 'file' };
  }
  if (state.uploadFile.size > state.config.maxUploadBytes) {
    return fail('file', `That file is too large. The upload limit is ${formatBytes(state.config.maxUploadBytes)}.`, null);
  }

  return {
    ok: true,
    fields: {
      name,
      game,
      version,
      summary,
      description: els.upDescription.value.trim(),
      tags: els.upTags.value.trim(),
      filename: state.uploadFile.name
    }
  };
}

function submitUpload(event) {
  event.preventDefault();
  if (state.uploading) return;
  const validation = validateUpload();
  if (!validation.ok) return;
  const { fields } = validation;
  const file = state.uploadFile;
  const params = new URLSearchParams();
  Object.entries(fields).forEach(([key, value]) => {
    if (value) params.set(key, value);
  });

  const xhr = new XMLHttpRequest();
  state.uploadXhr = xhr;
  state.uploading = true;
  els.uploadClose.disabled = true;
  els.uploadCancel.disabled = true;
  setButtonLoading(els.uploadSubmit, true);
  els.uploadSubmit.querySelector('.btn-label').textContent = 'Publishing…';
  setUploadProgress(0);

  xhr.open('POST', `/api/mods?${params.toString()}`);
  xhr.setRequestHeader('Content-Type', file.type || 'application/octet-stream');
  xhr.upload.onprogress = (progressEvent) => {
    if (progressEvent.lengthComputable) {
      setUploadProgress((progressEvent.loaded / progressEvent.total) * 0.99);
    }
  };
  xhr.upload.onload = () => { setUploadProgress(0.99); };

  const finish = () => {
    state.uploading = false;
    state.uploadXhr = null;
    els.uploadClose.disabled = false;
    els.uploadCancel.disabled = false;
    setButtonLoading(els.uploadSubmit, false);
    els.uploadSubmit.querySelector('.btn-label').textContent = 'Publish mod';
  };

  xhr.onerror = () => {
    finish();
    setUploadProgress(null);
    showFormError(els.uploadError, 'The upload could not reach the server. Check your connection and try again.');
  };
  xhr.onabort = () => {
    finish();
    setUploadProgress(null);
    showFormError(els.uploadError, 'The upload was cancelled.');
  };
  xhr.onload = () => {
    let data = null;
    try { data = JSON.parse(xhr.responseText); } catch (error) { data = null; }
    if (xhr.status >= 200 && xhr.status < 300 && data && data.mod) {
      const mod = data.mod;
      setUploadProgress(1);
      finish();
      closeDialog('upload-dialog', { force: true });
      resetUploadForm();
      ingestMod(mod, { highlight: true });
      loadStats();
      scheduleStatsRefresh();
      toast({
        title: 'Published — it is live for everyone!',
        text: `${mod.name} for ${mod.game} just appeared on every screen.`,
        icon: 'sparkles',
        coverMod: mod,
        modId: mod.id,
        duration: 7000
      });
      return;
    }
    finish();
    setUploadProgress(null);
    const message = (data && data.error) || `Upload failed (${xhr.status}). Please try again.`;
    showFormError(els.uploadError, message);
    if (data && data.field) {
      const map = { game: els.upGame, name: els.upName, version: els.upVersion, summary: els.upSummary };
      if (map[data.field]) markInvalid(map[data.field]);
      if (data.field === 'file') markInvalid(els.dropzone);
    }
  };
  xhr.send(file);
}

/* ------------------------------ Toasts & detail ----------------------------- */

let toastSeq = 0;

function dismissToast(node) {
  if (!node || node.classList.contains('is-leaving')) return;
  node.classList.add('is-leaving');
  setTimeout(() => node.remove(), 260);
}

function toast({ title, text = '', icon = 'sparkles', coverMod = null, modId = null, duration = 5200, type = 'info' }) {
  if (!els.toasts) return;
  while (els.toasts.children.length >= 4) els.toasts.firstElementChild.remove();
  const node = document.createElement('div');
  node.className = 'toast';
  if (modId) {
    node.classList.add('is-clickable');
    node.dataset.modId = modId;
    node.tabIndex = 0;
    node.setAttribute('role', 'button');
  }
  node.dataset.toastId = String(++toastSeq);

  let iconHtml;
  if (coverMod) {
    iconHtml = `<span class="toast-icon is-cover theme-${themeFor(coverMod.game)}">${esc(monogramFor(coverMod.game))}</span>`;
  } else {
    iconHtml = `<span class="toast-icon${type === 'error' ? ' is-error' : ''}"><svg class="icon icon-16"><use href="#i-${esc(icon)}"/></svg></span>`;
  }

  node.innerHTML = `${iconHtml}
    <div class="toast-body">
      <strong>${esc(title)}</strong>
      ${text ? `<span>${esc(text)}</span>` : ''}
    </div>
    <button type="button" class="toast-close" aria-label="Dismiss notification">
      <svg class="icon icon-14"><use href="#i-x"/></svg>
    </button>`;
  node.querySelector('.toast-close').addEventListener('click', (event) => {
    event.stopPropagation();
    dismissToast(node);
  });
  if (modId) {
    node.addEventListener('click', () => {
      dismissToast(node);
      openModById(modId);
    });
    node.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        dismissToast(node);
        openModById(modId);
      }
    });
  }
  els.toasts.appendChild(node);
  let timer = setTimeout(() => dismissToast(node), duration);
  const pause = () => { clearTimeout(timer); };
  const resume = () => { timer = setTimeout(() => dismissToast(node), 2600); };
  node.addEventListener('mouseenter', pause);
  node.addEventListener('mouseleave', resume);
  node.addEventListener('focusin', pause);
  node.addEventListener('focusout', resume);
}

function toastError(title, text = '') {
  toast({ title, text, icon: 'x', type: 'error', duration: 6000 });
}

function detailCoverHtml(mod) {
  return `<div class="detail-cover theme-${themeFor(mod.game)}">
    <span class="cover-ring"></span>
    <span class="cover-bar"></span>
    <span class="cover-dots"></span>
    <span class="cover-mono">${esc(monogramFor(mod.game))}</span>
    <span class="game-pill">${esc(mod.game)}</span>
    <span class="file-pill">${esc(extLabel(mod.filename))}</span>
    <button class="modal-close" type="button" data-close-dialog="mod-dialog" aria-label="Close mod details">
      <svg class="icon icon-18"><use href="#i-x"/></svg>
    </button>
  </div>`;
}

function renderModDetail(mod) {
  const own = !!(state.user && mod.author && mod.author.id === state.user.id);
  const author = (mod.author && mod.author.username) || 'unknown';
  const tags = Array.isArray(mod.tags) ? mod.tags : [];
  const fullDate = new Date(mod.createdAt).toLocaleString(undefined, {
    year: 'numeric', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit'
  });
  const tagsHtml = tags.length
    ? `<div class="detail-tags">${tags.map((tag) => `<span class="detail-tag">#${esc(tag)}</span>`).join('')}</div>`
    : '';
  const descriptionHtml = mod.description
    ? `<p class="detail-description">${esc(mod.description)}</p>`
    : '<p class="detail-description is-empty">The creator did not add extra details for this release.</p>';

  els.modDetail.innerHTML = `${detailCoverHtml(mod)}
    <div class="mod-detail-scroll">
      <div class="detail-body">
        <div class="detail-kicker">
          <span>by <strong>${esc(author)}</strong></span>
          <span class="dot-sep"></span>
          <span>${esc(timeAgo(mod.createdAt))}</span>
          ${own ? '<span class="dot-sep"></span><span class="owner-tag">Your upload</span>' : ''}
        </div>
        <h2 id="mod-dialog-title">${esc(mod.name)}</h2>
        <p class="detail-summary">${esc(mod.summary)}</p>
        <div class="detail-stats">
          <div class="detail-stat"><span>Version</span><strong>v${esc(mod.version)}</strong></div>
          <div class="detail-stat"><span>Downloads</span><strong data-dl-for="${esc(mod.id)}">${formatCount(mod.downloads)}</strong></div>
          <div class="detail-stat"><span>File size</span><strong>${esc(formatBytes(mod.sizeBytes))}</strong></div>
          <div class="detail-stat"><span>Published</span><strong>${esc(timeAgo(mod.createdAt))}</strong></div>
        </div>
        <div class="detail-section">
          <h4>About this mod</h4>
          ${descriptionHtml}
        </div>
        ${tagsHtml}
        <div class="detail-section">
          <h4>File</h4>
          <div class="detail-file">
            <span class="detail-file-icon"><svg class="icon icon-18"><use href="#i-file"/></svg></span>
            <div>
              <strong>${esc(mod.filename)}</strong>
              <span>${esc(formatBytes(mod.sizeBytes))} · ${esc(extLabel(mod.filename))} file</span>
            </div>
          </div>
          <p class="detail-hash">Published ${esc(fullDate)} · SHA-256 <code>${esc(mod.sha256)}</code></p>
        </div>
      </div>
      <div class="detail-foot">
        ${own
          ? `<button type="button" class="btn btn-ghost btn-danger-ghost" data-action="delete-mod" data-mod-id="${esc(mod.id)}">
              <svg class="icon icon-16"><use href="#i-trash"/></svg> Delete mod
            </button>`
          : `<span class="detail-foot-note">Free download · no account needed</span>`}
        <div class="detail-foot-right">
          <a class="btn btn-primary" href="${esc(mod.downloadUrl)}" download="${esc(mod.filename)}" data-download-link="${esc(mod.id)}">
            <svg class="icon icon-16"><use href="#i-download"/></svg> Download ${esc(formatBytes(mod.sizeBytes))}
          </a>
        </div>
      </div>
    </div>`;
}

async function openModById(id) {
  if (!id) return;
  let mod = state.mods.find((item) => item.id === id)
    || state.latest.find((item) => item.id === id)
    || (state.detailMod && state.detailMod.id === id ? state.detailMod : null)
    || null;
  if (!mod) {
    try {
      const data = await api(`/api/mods/${encodeURIComponent(id)}`);
      mod = data.mod;
    } catch (error) {
      toastError('That mod is no longer available', error.message || 'It may have been removed by its creator.');
      return;
    }
  }
  state.detailMod = mod;
  renderModDetail(mod);
  if (!els.modDialog.open) {
    els.modDialog.showModal();
    syncModalBodyClass();
  }
}

async function deleteMod(id) {
  const mod = state.mods.find((item) => item.id === id)
    || state.latest.find((item) => item.id === id)
    || (state.detailMod && state.detailMod.id === id ? state.detailMod : null);
  if (!mod) return;
  const confirmed = window.confirm(`Delete “${mod.name}” for everyone?\n\nThis removes the mod from every screen and deletes the uploaded file. It cannot be undone.`);
  if (!confirmed) return;
  state.deletingIds.add(id);
  try {
    await api(`/api/mods/${encodeURIComponent(id)}`, { method: 'DELETE' });
    if (state.detailMod && state.detailMod.id === id) closeDialog('mod-dialog', { force: true });
    removeMod(id);
    scheduleStatsRefresh();
    toast({ title: 'Mod deleted', text: `${mod.name} was removed from the library.`, icon: 'trash' });
  } catch (error) {
    state.deletingIds.delete(id);
    toastError('Could not delete that mod', error.message || 'Please try again.');
  }
}

/* ------------------------------ Event wiring ------------------------------- */

function clearFilters() {
  clearTimeout(state.searchTimer);
  state.filters.q = '';
  state.filters.game = '';
  state.filters.mine = false;
  syncFilterControls();
  renderGames();
  loadMods();
}

function startDownload(modId) {
  const mod = state.mods.find((item) => item.id === modId)
    || state.latest.find((item) => item.id === modId)
    || (state.detailMod && state.detailMod.id === modId ? state.detailMod : null);
  const link = document.createElement('a');
  link.href = `/api/mods/${encodeURIComponent(modId)}/download`;
  link.download = (mod && mod.filename) || '';
  link.style.display = 'none';
  document.body.appendChild(link);
  link.click();
  link.remove();
  toast({
    title: 'Download started',
    text: mod ? `${mod.name} — ${formatBytes(mod.sizeBytes)}` : 'Check your browser downloads.',
    icon: 'download',
    duration: 3600
  });
}

function wireEvents() {
  /* Header */
  els.navToggle.addEventListener('click', toggleMobileMenu);
  $$('[data-close-menu]').forEach((link) => link.addEventListener('click', closeMobileMenu));

  els.userTrigger.addEventListener('click', (event) => {
    event.stopPropagation();
    const willOpen = els.userDropdown.hidden;
    els.userDropdown.hidden = !willOpen;
    els.userTrigger.setAttribute('aria-expanded', String(willOpen));
  });
  document.addEventListener('click', (event) => {
    if (event.target.closest && !event.target.closest('#user-menu')) closeUserMenu();
  });

  /* Auth dialog */
  $('#tab-login').addEventListener('click', () => setAuthMode('login'));
  $('#tab-register').addEventListener('click', () => setAuthMode('register'));
  els.loginForm.addEventListener('submit', handleLoginSubmit);
  els.registerForm.addEventListener('submit', handleRegisterSubmit);
  els.authDialog.addEventListener('cancel', (event) => {
    if (state.authMode === 'login' && els.loginSubmit.classList.contains('is-loading')) event.preventDefault();
    if (state.authMode === 'register' && els.registerSubmit.classList.contains('is-loading')) event.preventDefault();
  });
  els.authDialog.addEventListener('close', () => {
    if (!state.user && !els.uploadDialog.open) state.pendingUpload = false;
    syncModalBodyClass();
  });

  /* Upload dialog */
  els.uploadForm.addEventListener('submit', submitUpload);
  els.uploadClose.addEventListener('click', () => closeDialog('upload-dialog'));
  els.uploadCancel.addEventListener('click', () => closeDialog('upload-dialog'));
  els.uploadDialog.addEventListener('cancel', (event) => {
    if (state.uploading) event.preventDefault();
  });
  els.uploadDialog.addEventListener('close', () => {
    if (state.uploading && state.uploadXhr) {
      // Only a forced close can land here; let the request finish silently.
    }
    syncModalBodyClass();
  });

  els.upFile.addEventListener('change', () => {
    const file = els.upFile.files && els.upFile.files[0];
    if (file) setUploadFile(file);
  });
  els.dzRemove.addEventListener('click', (event) => {
    event.stopPropagation();
    setUploadFile(null);
  });
  els.dropzone.addEventListener('click', (event) => {
    if (state.uploading || event.target.closest('#dz-remove')) return;
    els.upFile.click();
  });
  els.dropzone.addEventListener('keydown', (event) => {
    if (state.uploading) return;
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      els.upFile.click();
    }
  });
  ['dragenter', 'dragover'].forEach((type) => {
    els.dropzone.addEventListener(type, (event) => {
      event.preventDefault();
      if (!state.uploading) els.dropzone.classList.add('is-dragover');
    });
  });
  els.dropzone.addEventListener('dragleave', (event) => {
    if (!els.dropzone.contains(event.relatedTarget)) els.dropzone.classList.remove('is-dragover');
  });
  document.addEventListener('dragover', (event) => {
    if (!els.uploadDialog.open) return;
    event.preventDefault();
  });
  document.addEventListener('drop', (event) => {
    if (!els.uploadDialog.open) return;
    event.preventDefault();
    els.dropzone.classList.remove('is-dragover');
    if (state.uploading) return;
    const files = event.dataTransfer && event.dataTransfer.files;
    if (files && files[0]) setUploadFile(files[0]);
  });

  els.quickGamesToggle.addEventListener('click', () => {
    const show = els.quickGames.hidden;
    els.quickGames.hidden = !show;
    els.quickGamesToggle.setAttribute('aria-expanded', String(show));
  });
  els.quickGames.addEventListener('click', (event) => {
    const pick = event.target.closest('[data-game-pick]');
    if (!pick) return;
    els.upGame.value = pick.dataset.gamePick;
    els.upGame.classList.remove('is-invalid');
    els.quickGames.hidden = true;
    els.quickGamesToggle.setAttribute('aria-expanded', 'false');
    els.upName.focus();
  });
  els.upSummary.addEventListener('input', updateCharCounts);
  els.upDescription.addEventListener('input', updateCharCounts);
  els.upGame.addEventListener('input', () => {
    els.upGame.classList.remove('is-invalid');
    hideFormError(els.uploadError);
  });
  [els.upName, els.upVersion, els.upSummary].forEach((input) => {
    input.addEventListener('input', () => {
      input.classList.remove('is-invalid');
      hideFormError(els.uploadError);
    });
  });

  /* Login/register inputs clear errors */
  [els.loginIdentifier, els.loginPassword].forEach((input) => {
    input.addEventListener('input', () => {
      input.classList.remove('is-invalid');
      hideFormError(els.loginError);
    });
  });
  [els.regUsername, els.regEmail, els.regPassword].forEach((input) => {
    input.addEventListener('input', () => {
      input.classList.remove('is-invalid');
      hideFormError(els.registerError);
    });
  });
  $$('.password-toggle').forEach((button) => {
    button.addEventListener('click', () => {
      const input = document.getElementById(button.dataset.togglePassword);
      if (!input) return;
      const show = input.type === 'password';
      input.type = show ? 'text' : 'password';
      button.setAttribute('aria-label', show ? 'Hide password' : 'Show password');
      const use = button.querySelector('use');
      if (use) use.setAttribute('href', show ? '#i-eye-off' : '#i-eye');
    });
  });

  /* Toolbar */
  els.searchInput.addEventListener('input', () => {
    clearTimeout(state.searchTimer);
    const value = els.searchInput.value.trim();
    state.searchTimer = setTimeout(() => {
      if (state.filters.q === value) return;
      state.filters.q = value;
      loadMods();
    }, 220);
  });
  els.searchInput.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && els.searchInput.value) {
      event.preventDefault();
      els.searchInput.value = '';
      state.filters.q = '';
      loadMods();
      els.searchInput.blur();
    }
  });
  els.sortSelect.addEventListener('change', () => {
    state.filters.sort = els.sortSelect.value;
    loadMods();
  });
  els.mineToggle.addEventListener('click', () => {
    if (!state.user) {
      openAuth('login');
      return;
    }
    state.filters.mine = !state.filters.mine;
    syncFilterControls();
    loadMods();
  });
  els.clearFilters.addEventListener('click', clearFilters);
  els.feedEmptyAction.addEventListener('click', () => {
    if (state.emptyAction === 'retry') loadMods();
    else if (state.emptyAction === 'clear') clearFilters();
    else openUpload();
  });

  els.gameChips.addEventListener('click', (event) => {
    const chip = event.target.closest('[data-game-filter]');
    if (!chip) return;
    const value = chip.dataset.gameFilter || '';
    if (state.filters.game === value) return;
    state.filters.game = value;
    renderGames();
    syncClearButton();
    loadMods();
  });

  /* Mod cards, preview rows, and global action routing */
  document.addEventListener('click', (event) => {
    const closer = event.target.closest && event.target.closest('[data-close-dialog]');
    if (closer) {
      closeDialog(closer.dataset.closeDialog);
      return;
    }

    const tab = event.target.closest && event.target.closest('[data-auth-tab]');
    if (tab) {
      setAuthMode(tab.dataset.authTab);
      if (els.authDialog.open) {
        const focusTarget = state.authMode === 'login' ? els.loginIdentifier : els.regUsername;
        setTimeout(() => focusTarget && focusTarget.focus(), 30);
      }
      return;
    }

    const actionEl = event.target.closest && event.target.closest('[data-action]');
    if (actionEl) {
      const action = actionEl.dataset.action;
      if (action === 'open-login') { closeMobileMenu(); openAuth('login'); return; }
      if (action === 'open-register') { closeMobileMenu(); openAuth('register'); return; }
      if (action === 'open-upload') { closeMobileMenu(); closeUserMenu(); openUpload(); return; }
      if (action === 'logout') { doLogout(); return; }
      if (action === 'my-uploads') {
        closeMobileMenu();
        closeUserMenu();
        if (!state.user) { openAuth('login'); return; }
        clearTimeout(state.searchTimer);
        state.filters.q = '';
        state.filters.game = '';
        state.filters.mine = true;
        syncFilterControls();
        renderGames();
        loadMods();
        const discover = document.getElementById('discover');
        if (discover) discover.scrollIntoView({ behavior: 'smooth', block: 'start' });
        return;
      }
      if (action === 'download-mod') {
        event.stopPropagation();
        startDownload(actionEl.dataset.modId);
        return;
      }
      if (action === 'delete-mod') {
        event.stopPropagation();
        deleteMod(actionEl.dataset.modId);
        return;
      }
      if (action === 'toggle-mine') return;
    }

    const card = event.target.closest && event.target.closest('.mod-card[data-mod-id]');
    if (card) { openModById(card.dataset.modId); return; }

    const mini = event.target.closest && event.target.closest('.mini-mod[data-mod-id]');
    if (mini) { openModById(mini.dataset.modId); return; }
  });

  els.modGrid.addEventListener('keydown', (event) => {
    if (event.key !== 'Enter' && event.key !== ' ') return;
    const card = event.target.closest('.mod-card[data-mod-id]');
    if (!card || event.target.closest('button')) return;
    event.preventDefault();
    openModById(card.dataset.modId);
  });

  els.modDialog.addEventListener('click', (event) => {
    if (event.target === els.modDialog) closeDialog('mod-dialog');
    const link = event.target.closest && event.target.closest('[data-download-link]');
    if (link) {
      const mod = state.detailMod;
      toast({
        title: 'Download started',
        text: mod ? `${mod.name} — ${formatBytes(mod.sizeBytes)}` : 'Check your browser downloads.',
        icon: 'download',
        duration: 3600
      });
    }
  });
  els.modDialog.addEventListener('close', () => {
    state.detailMod = null;
    syncModalBodyClass();
  });

  els.authDialog.addEventListener('click', (event) => {
    if (event.target === els.authDialog) closeDialog('auth-dialog');
  });
  els.uploadDialog.addEventListener('click', (event) => {
    if (event.target === els.uploadDialog) closeDialog('upload-dialog');
  });

  els.downloadBtn.addEventListener('click', (event) => {
    const info = state.config.appInfo;
    if (info && info.available === false) {
      event.preventDefault();
      toast({
        title: 'Desktop build is not on this server yet',
        text: 'Run build-desktop.ps1 to produce downloads/ModdeckDesktop.exe, then reload this page.',
        icon: 'monitor',
        type: 'error',
        duration: 6500
      });
    }
  });

  /* Keyboard shortcuts */
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') {
      closeUserMenu();
      closeMobileMenu();
      return;
    }
    const target = event.target;
    const typing = target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable);
    if (typing || event.ctrlKey || event.metaKey || event.altKey) return;
    if (document.querySelector('dialog[open]')) return;
    if (event.key === '/') {
      event.preventDefault();
      els.searchInput.focus();
      els.searchInput.select();
    }
  });

  /* Scroll & resize */
  const onScroll = () => els.siteHeader.classList.toggle('is-scrolled', window.scrollY > 6);
  window.addEventListener('scroll', onScroll, { passive: true });
  onScroll();
  window.addEventListener('resize', () => {
    if (window.innerWidth > 920) closeMobileMenu();
  });
}

/* ---------------------------------- Boot ----------------------------------- */

async function boot() {
  updateConfigUI();
  try {
    const data = await api('/api/auth/me');
    state.user = data.user || null;
  } catch (error) {
    state.user = null;
  }
  renderAuthUI();
  await Promise.all([loadMods(), loadLatest(), loadStats(), loadAppInfo()]);
  connectLive();
  setInterval(() => {
    if (!state.live.connected) updateLiveUI();
  }, 10000);
}

function init() {
  cacheDom();
  initStatic();
  wireEvents();
  boot();
}

if (document.readyState === 'loading') {
  document.addEventListener('DOMContentLoaded', init);
} else {
  init();
}
