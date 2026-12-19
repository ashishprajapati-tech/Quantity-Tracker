// Quantity Tracker – web administration console.
// The server is the only authority: the live queue is a view ordered by server FCFS sequence numbers, never by the order
// notifications arrive. Data shown here is always rendered with textContent (never innerHTML).
(() => {
  'use strict';

  const $ = (id) => document.getElementById(id);
  const state = {
    me: null,            // AdminSessionDto (csrf token kept in memory only)
    isAdmin: false,
    connection: null,
    rooms: [],
    operators: [],
    tab: 'queue',
    historyCursor: null,
    kpiTimer: 0,
  };

  // ------------------------------------------------------------------ reconciler (mirror of QueueReconciler.cs)
  class Reconciler {
    constructor() { this.reset(); }
    reset() {
      this.items = [];            // pending items, ascending sequence
      this.ahead = new Set();     // sequences seen beyond a gap
      this.processedEarly = new Set();
      this.last = 0;              // contiguous high-water mark
      this.ready = false;
    }
    indexOf(seq) {
      let lo = 0, hi = this.items.length - 1;
      while (lo <= hi) {
        const mid = (lo + hi) >> 1, s = this.items[mid].sequence;
        if (s === seq) return mid;
        if (s < seq) lo = mid + 1; else hi = mid - 1;
      }
      return -(lo + 1);
    }
    put(item) {
      const i = this.indexOf(item.sequence);
      if (i >= 0) this.items[i] = item; else this.items.splice(-(i + 1), 0, item);
    }
    remove(seq) {
      const i = this.indexOf(seq);
      if (i >= 0) { this.items.splice(i, 1); return true; }
      return false;
    }
    load(snapshot) {
      this.reset();
      for (const it of snapshot.items) if (isPending(it)) this.items.push(it);
      this.items.sort((a, b) => a.sequence - b.sequence);
      this.last = snapshot.lastSequence;
      this.ready = true;
    }
    /** returns 'added' | 'ignored' | 'gap' | 'needsSnapshot' */
    committed(item) {
      if (!this.ready) return 'needsSnapshot';
      if (item.sequence <= this.last || this.ahead.has(item.sequence)) return 'ignored';
      let added = false;
      if (!this.processedEarly.delete(item.sequence) && isPending(item)) { this.put(item); added = true; }
      if (item.sequence === this.last + 1) {
        this.last = item.sequence;
        while (this.ahead.delete(this.last + 1)) this.last++;
        return this.ahead.size > 0 ? 'gap' : (added ? 'added' : 'ignored');
      }
      this.ahead.add(item.sequence);
      return 'gap';
    }
    processed(seq) {
      if (this.remove(seq)) return true;
      if (seq > this.last && !this.ahead.has(seq)) this.processedEarly.add(seq);
      return false;
    }
    changes(snapshot) {
      if (!this.ready) { this.load(snapshot); return; }
      for (const it of snapshot.items) {
        if (isPending(it)) { if (!this.processedEarly.delete(it.sequence)) this.put(it); }
        else { this.remove(it.sequence); this.processedEarly.delete(it.sequence); }
      }
      if (snapshot.lastSequence > this.last) this.last = snapshot.lastSequence;
      for (const s of [...this.ahead]) if (s <= this.last) this.ahead.delete(s);
      while (this.ahead.delete(this.last + 1)) this.last++;
    }
    get hasGap() { return this.ahead.size > 0; }
  }
  const isPending = (it) => String(it.status).toLowerCase() === 'pending';
  const queue = new Reconciler();
  const freshRows = new Set();

  // ------------------------------------------------------------------ helpers
  const pad = (n) => String(n).padStart(2, '0');
  const fmtDate = (iso) => { if (!iso) return ''; const d = new Date(iso); return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`; };
  const fmtTime = (iso) => { if (!iso) return ''; const d = new Date(iso); return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`; };
  const fmtDateTime = (iso) => iso ? `${fmtDate(iso)} ${fmtTime(iso)}` : '';
  const num = (n) => (n ?? 0).toLocaleString();

  function el(tag, props, ...children) {
    const e = document.createElement(tag);
    if (props) for (const [k, v] of Object.entries(props)) {
      if (v === undefined || v === null || v === false) continue;
      if (k === 'class') e.className = v;
      else if (k === 'text') e.textContent = v;
      else if (k.startsWith('on')) e.addEventListener(k.slice(2), v);
      else if (k === 'dataset') Object.assign(e.dataset, v);
      else e.setAttribute(k, v === true ? '' : v);
    }
    for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) e.append(c instanceof Node ? c : document.createTextNode(String(c)));
    return e;
  }
  const td = (text, cls) => el('td', { class: cls, text: text ?? '' });
  const tag = (text, kind) => el('span', { class: `tag ${kind || ''}`, text });

  let toastTimer = 0;
  function toast(message, isError) {
    const t = $('toast');
    t.textContent = message;
    t.classList.toggle('err', !!isError);
    t.hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { t.hidden = true; }, isError ? 6000 : 3000);
  }

  class ApiFailure extends Error {
    constructor(status, body) { super((body && body.message) || `Request failed (${status})`); this.status = status; this.body = body; }
  }

  async function api(method, url, body) {
    const headers = { 'Accept': 'application/json' };
    if (body !== undefined) headers['Content-Type'] = 'application/json';
    if (method !== 'GET' && state.me) headers['X-CSRF-Token'] = state.me.csrfToken;
    let res;
    try {
      res = await fetch(url, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: 'same-origin', cache: 'no-store' });
    } catch {
      throw new ApiFailure(0, { message: 'Server not reachable. Check the network connection.' });
    }
    if (res.status === 401) { showLogin('Your session has ended. Please sign in again.'); throw new ApiFailure(401, null); }
    if (res.status === 204) return null;
    const data = await res.json().catch(() => null);
    if (!res.ok) throw new ApiFailure(res.status, data || { message: res.status === 403 ? 'You do not have permission for this action.' : `Request failed (${res.status})` });
    return data;
  }
  const run = async (fn, okMessage) => {
    try { const r = await fn(); if (okMessage) toast(okMessage); return r; }
    catch (e) { if (e.status !== 401) toast(e.message, true); return undefined; }
  };

  // ------------------------------------------------------------------ login / session
  function showLogin(message) {
    stopHub();
    state.me = null;
    $('view-app').hidden = true;
    $('view-login').hidden = false;
    $('login-error').textContent = message || '';
    $('login-user').focus();
  }

  $('login-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const btn = $('login-button');
    btn.disabled = true;
    $('login-error').textContent = '';
    try {
      const res = await fetch('/api/admin/auth/login', {
        method: 'POST', credentials: 'same-origin', cache: 'no-store',
        headers: { 'Content-Type': 'application/json', 'X-QT-Client': 'admin-web' },
        body: JSON.stringify({ userName: $('login-user').value.trim(), password: $('login-password').value, clientKind: 'Web' }),
      });
      const data = await res.json().catch(() => null);
      if (!res.ok) { $('login-error').textContent = (data && data.message) || `Sign-in failed (${res.status}).`; return; }
      $('login-password').value = '';
      await startApp(data);
    } catch {
      $('login-error').textContent = 'Server not reachable.';
    } finally {
      btn.disabled = false;
    }
  });

  $('logout').addEventListener('click', async () => {
    await run(() => api('POST', '/api/admin/auth/logout', {}));
    showLogin('Signed out.');
  });

  async function startApp(me) {
    state.me = me;
    state.isAdmin = me.role === 'Administrator';
    $('who-name').textContent = `${me.displayName} (${me.role})`;
    $('sim-banner').hidden = !me.isSimulation;
    document.querySelectorAll('[data-admin-only]').forEach((b) => { b.hidden = !state.isAdmin; });
    $('view-login').hidden = true;
    $('view-app').hidden = false;
    await loadLookups();
    switchTab('queue');
    await startHub();
  }

  async function loadLookups() {
    state.rooms = (await run(() => api('GET', '/api/admin/rooms'))) || [];
    state.operators = (await run(() => api('GET', '/api/admin/operators/lookup'))) || [];
    const fill = (select, items, label, allLabel) => {
      const keep = select.value;
      select.replaceChildren(...(allLabel ? [el('option', { value: '', text: allLabel })] : []), ...items.map((i) => el('option', { value: i.id, text: label(i) })));
      select.value = keep;
    };
    fill($('h-operator'), state.operators, (o) => `${o.operatorNumber} – ${o.name}`, 'All');
    fill($('h-room'), state.rooms, (r) => `${r.code} – ${r.name}`, 'All');
    fill($('op-room'), state.rooms.filter((r) => r.isActive), (r) => `${r.code} – ${r.name}`, '(no room)');
  }

  // ------------------------------------------------------------------ tabs
  document.querySelectorAll('#tabs button').forEach((b) => b.addEventListener('click', () => switchTab(b.dataset.tab)));
  function switchTab(name) {
    state.tab = name;
    document.querySelectorAll('#tabs button').forEach((b) => b.classList.toggle('active', b.dataset.tab === name));
    document.querySelectorAll('.tab').forEach((s) => { s.hidden = s.id !== `tab-${name}`; });
    const loaders = { history: () => loadHistory(true), operators: loadOperators, sessions: loadSessions, attempts: loadAttempts, rooms: loadRooms, settings: loadSettings, admins: loadAdmins, audit: loadAudit, system: loadSystem };
    if (loaders[name]) loaders[name]();
  }

  // ------------------------------------------------------------------ live queue + SignalR
  let pendingEvents = null; // events received before the first snapshot is loaded
  let gapTimer = 0;
  let renderQueued = false;

  async function startHub() {
    stopHub();
    queue.reset();
    pendingEvents = [];
    const conn = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/queue')
      .withAutomaticReconnect({ nextRetryDelayInMilliseconds: (ctx) => Math.min(1000 * 2 ** ctx.previousRetryCount, 10000) })
      .configureLogging(signalR.LogLevel.Warning)
      .build();
    conn.serverTimeoutInMilliseconds = 30000;
    conn.keepAliveIntervalInMilliseconds = 10000;
    conn.on('submissionCommitted', (item) => onEvent({ kind: 'c', item }));
    conn.on('submissionProcessed', (p) => onEvent({ kind: 'p', p }));
    conn.on('presenceChanged', (p) => { $('k-active').textContent = num(p.activeOperators); });
    conn.onreconnecting(() => setConn('reconnecting', 'Reconnecting…'));
    conn.onreconnected(async () => { setConn('connected', 'Live'); await resync(); });
    conn.onclose(() => {
      if (state.connection !== conn) return;
      setConn('disconnected', 'Disconnected – retrying');
      setTimeout(() => { if (state.me && state.connection === conn) startHub(); }, 5000);
    });
    state.connection = conn;
    setConn('connecting', 'Connecting…');
    try {
      await conn.start();
      setConn('connected', 'Live');
    } catch {
      setConn('disconnected', 'Disconnected – retrying');
      setTimeout(() => { if (state.me && state.connection === conn) startHub(); }, 5000);
      return;
    }
    // Subscribe first, then load the snapshot: nothing committed in between can be missed.
    const snap = await run(() => api('GET', '/api/admin/queue'));
    if (!snap) return;
    queue.load(snap);
    const buffered = pendingEvents; pendingEvents = null;
    for (const e of buffered) apply(e);
    renderQueue();
    refreshKpis();
  }

  function stopHub() {
    const c = state.connection;
    state.connection = null;
    if (c) c.stop().catch(() => {});
  }

  function setConn(s, text) { const c = $('conn'); c.dataset.state = s; c.textContent = text; }

  function onEvent(e) {
    if (pendingEvents) { pendingEvents.push(e); return; }
    apply(e);
    scheduleRender();
    scheduleKpis();
  }

  function apply(e) {
    if (e.kind === 'c') {
      const outcome = queue.committed(e.item);
      if (outcome === 'added' || outcome === 'gap') freshRows.add(e.item.sequence);
      if (outcome === 'gap') scheduleGapRepair();
    } else {
      queue.processed(e.p.sequence);
    }
  }

  function scheduleGapRepair() {
    clearTimeout(gapTimer);
    // a short grace period lets late notifications fill the gap by themselves
    gapTimer = setTimeout(() => { if (queue.hasGap) catchUp(); }, 400);
  }

  /** Gap repair: fetch every submission after the contiguous high-water mark, in sequence order. */
  async function catchUp() {
    if (!queue.ready) { await startHub(); return; }
    const changes = await run(() => api('GET', `/api/admin/queue/changes?after=${queue.last}`));
    if (changes) queue.changes(changes);
    renderQueue();
    refreshKpis();
  }

  /** After a reconnect: Done actions taken by other admins while offline may concern sequences we had already seen,
   *  so the authoritative pending snapshot replaces the view. */
  async function resync() {
    const snap = await run(() => api('GET', '/api/admin/queue'));
    if (snap) queue.load(snap);
    renderQueue();
    refreshKpis();
  }

  function scheduleRender() {
    if (renderQueued) return;
    renderQueued = true;
    requestAnimationFrame(() => { renderQueued = false; renderQueue(); });
  }

  function renderQueue() {
    const body = $('queue-body');
    const rows = queue.items.map((it) => {
      const btn = el('button', { class: 'done', type: 'button', text: 'Done', onclick: () => markDone(it, btn) });
      const tr = el('tr', { class: freshRows.has(it.sequence) ? 'new' : null },
        td(it.sequence, 'seq'), td(it.operatorNumber), td(it.operatorName), td(it.room), td(num(it.quantity), 'num qty'),
        td(fmtDate(it.committedAtUtc)), td(fmtTime(it.committedAtUtc)), el('td', null, tag('Pending', 'warn')), el('td', null, btn));
      return tr;
    });
    freshRows.clear();
    body.replaceChildren(...rows);
    $('queue-empty').hidden = rows.length > 0;
    const qty = queue.items.reduce((s, i) => s + i.quantity, 0);
    $('queue-meta').textContent = `${queue.items.length} pending · ${num(qty)} units · last sequence ${queue.last}${queue.hasGap ? ' · reconciling…' : ''}`;
  }

  async function markDone(item, btn) {
    btn.disabled = true;
    const r = await run(() => api('POST', `/api/admin/submissions/${item.id}/done`, {}));
    if (r) { queue.processed(item.sequence); renderQueue(); scheduleKpis(); }
    else btn.disabled = false;
  }

  function scheduleKpis() {
    clearTimeout(state.kpiTimer);
    state.kpiTimer = setTimeout(refreshKpis, 500);
  }

  async function refreshKpis() {
    const k = await run(() => api('GET', '/api/admin/kpis?scope=today'));
    if (!k) return;
    $('k-active').textContent = num(k.activeOperators);
    $('k-registered').textContent = num(k.registeredOperators);
    $('k-pending').textContent = num(k.pendingCount);
    $('k-pending-qty').textContent = num(k.pendingQuantity);
    $('k-processed').textContent = num(k.processedCount);
    $('k-processed-qty').textContent = num(k.processedQuantity);
    $('k-submitted').textContent = num(k.submittedCount);
    $('k-submitted-qty').textContent = num(k.submittedQuantity);
  }
  setInterval(() => { if (state.me && state.tab === 'queue') refreshKpis(); }, 30000);

  // ------------------------------------------------------------------ history
  function historyQuery() {
    const p = new URLSearchParams();
    const add = (k, v) => { if (v) p.set(k, v); };
    add('from', $('h-from').value); add('to', $('h-to').value);
    add('operatorId', $('h-operator').value); add('roomId', $('h-room').value);
    add('status', $('h-status').value); add('search', $('h-search').value.trim());
    return p;
  }
  $('history-form').addEventListener('submit', (e) => { e.preventDefault(); loadHistory(true); });
  $('history-more').addEventListener('click', () => loadHistory(false));
  async function loadHistory(reset) {
    const p = historyQuery();
    $('h-export').href = `/api/admin/submissions/export.csv?${p}`;
    if (!reset && state.historyCursor) p.set('before', state.historyCursor);
    p.set('take', '200');
    const page = await run(() => api('GET', `/api/admin/submissions?${p}`));
    if (!page) return;
    const rows = page.items.map((s) => el('tr', null,
      td(s.sequence, 'seq'), td(s.operatorNumber), td(s.operatorName), td(s.room), td(num(s.quantity), 'num qty'),
      td(fmtDate(s.committedAtUtc)), td(fmtTime(s.committedAtUtc)),
      el('td', null, tag(s.status, isPending(s) ? 'warn' : 'ok')), td(fmtDateTime(s.processedAtUtc)), td(s.processedBy), td(s.sourceType)));
    if (reset) $('history-body').replaceChildren(...rows); else $('history-body').append(...rows);
    state.historyCursor = page.nextCursor;
    $('history-more').hidden = !page.nextCursor;
  }

  // ------------------------------------------------------------------ operators & PINs
  let operatorRows = [];
  $('op-filter').addEventListener('input', renderOperators);
  $('op-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const roomId = $('op-room').value ? Number($('op-room').value) : null;
    const created = await run(() => api('POST', '/api/admin/operators', { operatorNumber: $('op-number').value.trim(), name: $('op-name').value.trim(), roomId }),
      'Operator created. Issue a PIN so they can sign in.');
    if (created) { $('op-number').value = ''; $('op-name').value = ''; await loadLookups(); await loadOperators(); }
  });

  async function loadOperators() {
    if (!state.isAdmin) return;
    operatorRows = (await run(() => api('GET', '/api/admin/operators'))) || [];
    renderOperators();
  }

  function renderOperators() {
    const f = $('op-filter').value.trim().toLowerCase();
    const list = operatorRows.filter((o) => !f || o.operatorNumber.toLowerCase().includes(f) || o.name.toLowerCase().includes(f));
    $('op-body').replaceChildren(...list.map(operatorRow));
  }

  function operatorRow(o) {
    const now = Date.now();
    const locked = o.lockedUntilUtc && new Date(o.lockedUntilUtc).getTime() > now;
    const status = [];
    status.push(o.isActive ? tag('Active', 'ok') : tag('Deactivated', 'err'));
    if (o.loginDisabled) status.push(tag('Login disabled', 'err'));
    if (o.accessRevoked) status.push(tag('Access revoked', 'err'));
    if (locked) status.push(tag(`Locked until ${fmtTime(o.lockedUntilUtc)}`, 'err'));
    if (o.failedAttempts > 0) status.push(tag(`${o.failedAttempts} failed`, 'warn'));
    const pin = !o.hasPin ? tag('No PIN', 'warn') : o.pinExpired ? tag('Expired', 'err') : el('span', { class: 'hint', text: `issued ${fmtDateTime(o.pinIssuedAtUtc)}${o.pinExpiresAtUtc ? ` · expires ${fmtDate(o.pinExpiresAtUtc)}` : ''}` });
    const s = o.activeSession;
    const session = s ? el('span', null, tag(s.isStale ? 'Stale' : 'Logged in', s.isStale ? 'warn' : 'ok'), el('span', { class: 'hint', text: ` seen ${fmtTime(s.lastSeenAtUtc)} · ${s.remoteIp || ''}` })) : el('span', { class: 'hint', text: '—' });

    const roomSel = el('select', { title: 'Assign room (ends the current session)' },
      el('option', { value: '', text: '(no room)' }), ...state.rooms.map((r) => el('option', { value: r.id, text: r.code })));
    roomSel.value = o.roomId ?? '';
    roomSel.addEventListener('change', async () => {
      if (!confirm(`Move ${o.operatorNumber} to room ${roomSel.selectedOptions[0].text}? Their current session will be ended.`)) { roomSel.value = o.roomId ?? ''; return; }
      await run(() => api('POST', `/api/admin/operators/${o.id}/room`, { roomId: roomSel.value ? Number(roomSel.value) : null }), 'Room updated.');
      loadOperators();
    });

    const act = (label, fn, cls) => el('button', { type: 'button', class: cls, text: label, onclick: fn });
    const post = (path, body, msg, question) => async () => {
      if (question && !confirm(question)) return;
      await run(() => api('POST', `/api/admin/operators/${o.id}/${path}`, body ?? {}), msg);
      loadOperators();
    };
    const actions = el('div', { class: 'actions' },
      act(o.hasPin ? 'Reset PIN' : 'Issue PIN', () => issuePin(o), 'primary'),
      s ? act('Force logout', post('force-logout', null, 'Session released.', `Log ${o.operatorNumber} out of their device now?`), 'danger') : null,
      locked || o.failedAttempts > 0 ? act('Unlock', post('unlock', null, 'Unlocked.')) : null,
      act(o.loginDisabled ? 'Enable login' : 'Disable login', post('login-enabled', { value: o.loginDisabled }, 'Updated.', o.loginDisabled ? null : `Disable login for ${o.operatorNumber}? Any session ends now.`), o.loginDisabled ? null : 'danger'),
      act(o.isActive ? 'Deactivate' : 'Activate', post('active', { value: !o.isActive }, 'Updated.', o.isActive ? `Deactivate ${o.operatorNumber}? History is kept.` : null), o.isActive ? 'danger' : null),
      o.hasPin ? act('Revoke PIN', post('revoke-access', null, 'PIN revoked.', `Revoke ${o.operatorNumber}'s PIN? They cannot sign in until a new PIN is issued.`), 'danger') : null,
      act('Rename', () => renameOperator(o)),
      roomSel);

    return el('tr', null, td(o.operatorNumber, 'seq'), td(o.name), td(o.roomCode || '—'), el('td', null, status), el('td', null, pin), el('td', null, session), td(fmtDateTime(o.lastLoginAtUtc)), el('td', null, actions));
  }

  async function issuePin(o) {
    const verb = o.hasPin ? 'Reset' : 'Issue';
    if (!confirm(`${verb} the PIN for ${o.operatorNumber} – ${o.name}?${o.hasPin ? ' The old PIN stops working and any logged-in session is ended.' : ''}`)) return;
    const r = await run(() => api('POST', `/api/admin/operators/${o.id}/pin`, {}));
    if (!r) return;
    $('pin-op').textContent = `${r.operatorNumber} – ${o.name}`;
    $('pin-value').textContent = r.pin;
    $('pin-expiry').textContent = r.expiresAtUtc ? `Expires ${fmtDateTime(r.expiresAtUtc)}.` : 'This PIN does not expire.';
    const dlg = $('pin-dialog');
    dlg.addEventListener('close', () => { $('pin-value').textContent = ''; }, { once: true }); // do not leave it in the page
    dlg.showModal();
    loadOperators();
  }

  async function renameOperator(o) {
    const number = prompt('Operator ID', o.operatorNumber);
    if (number === null) return;
    const name = prompt('Name', o.name);
    if (name === null) return;
    await run(() => api('PUT', `/api/admin/operators/${o.id}`, { operatorNumber: number.trim(), name: name.trim(), roomId: o.roomId }), 'Operator updated.');
    await loadLookups();
    loadOperators();
  }

  // ------------------------------------------------------------------ sessions
  $('s-refresh').addEventListener('click', loadSessions);
  $('s-all').addEventListener('change', loadSessions);
  async function loadSessions() {
    if (!state.isAdmin) return;
    const list = (await run(() => api('GET', `/api/admin/sessions?active=${!$('s-all').checked}`))) || [];
    $('s-body').replaceChildren(...list.map((s) => {
      const active = s.state === 'Active';
      const stateTag = active ? tag(s.isStale ? 'Active (stale)' : 'Active', s.isStale ? 'warn' : 'ok') : tag(s.state, '');
      const btn = active ? el('button', { type: 'button', class: 'danger', text: 'Release', onclick: async () => {
        if (!confirm(`End the session of ${s.operatorNumber}? The device is signed out immediately.`)) return;
        await run(() => api('POST', `/api/admin/sessions/${s.id}/revoke`, {}), 'Session released.');
        loadSessions();
      } }) : null;
      return el('tr', null, td(s.operatorNumber, 'seq'), td(s.operatorName), td(s.roomCode), td(fmtDateTime(s.createdAtUtc)), td(fmtDateTime(s.lastSeenAtUtc)),
        td(fmtDateTime(s.expiresAtUtc)), el('td', null, stateTag), td(s.endedAtUtc ? `${fmtDateTime(s.endedAtUtc)} · ${s.endReason || ''}${s.endedBy ? ` (${s.endedBy})` : ''}` : ''),
        el('td', { class: 'wrap' }, el('span', { class: 'hint', text: `${s.remoteIp || ''} · ${(s.userAgent || '').slice(0, 80)}` })), el('td', null, btn));
    }));
  }

  // ------------------------------------------------------------------ login attempts
  $('a-refresh').addEventListener('click', loadAttempts);
  $('a-failed').addEventListener('change', loadAttempts);
  async function loadAttempts() {
    if (!state.isAdmin) return;
    const list = (await run(() => api('GET', `/api/admin/login-attempts?failedOnly=${$('a-failed').checked}`))) || [];
    $('a-body').replaceChildren(...list.map((a) => el('tr', null, td(fmtDateTime(a.atUtc)), td(a.kind), td(a.roomCode), td(a.identifier),
      el('td', null, tag(a.succeeded ? 'Success' : 'Failed', a.succeeded ? 'ok' : 'err')), td(a.reason), td(a.remoteIp))));
  }

  // ------------------------------------------------------------------ rooms
  $('room-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await run(() => api('POST', '/api/admin/rooms', { code: $('room-code').value.trim(), name: $('room-name').value.trim(), isActive: true }), 'Room created.');
    if (r) { $('room-code').value = ''; $('room-name').value = ''; await loadLookups(); loadRooms(); }
  });
  async function loadRooms() {
    if (!state.isAdmin) return;
    await loadLookups();
    $('room-body').replaceChildren(...state.rooms.map((r) => el('tr', null, td(r.code, 'seq'), td(r.name), td(r.operatorCount),
      el('td', null, tag(r.isActive ? 'Active' : 'Inactive', r.isActive ? 'ok' : 'err')),
      el('td', null, el('div', { class: 'actions' },
        el('button', { type: 'button', text: 'Rename', onclick: async () => {
          const name = prompt('Room name', r.name);
          if (name === null) return;
          await run(() => api('PUT', `/api/admin/rooms/${r.id}`, { code: r.code, name: name.trim(), isActive: r.isActive }), 'Room updated.');
          loadRooms();
        } }),
        el('button', { type: 'button', class: r.isActive ? 'danger' : null, text: r.isActive ? 'Deactivate' : 'Activate', onclick: async () => {
          if (r.isActive && !confirm(`Deactivate room ${r.code}? Operators in this room are signed out and cannot sign in to it.`)) return;
          await run(() => api('PUT', `/api/admin/rooms/${r.id}`, { code: r.code, name: r.name, isActive: !r.isActive }), 'Room updated.');
          loadRooms();
        } }))))));
  }

  // ------------------------------------------------------------------ settings
  const settingKeys = ['maxQuantity', 'sessionAbsoluteHours', 'sessionStaleMinutes', 'heartbeatSeconds', 'lockoutThreshold', 'lockoutMinutes', 'pinExpiryDays', 'pinLength', 'allowOfflineBuffering', 'maxOfflineBuffer', 'adminSessionHours'];
  async function loadSettings() {
    if (!state.isAdmin) return;
    const s = await run(() => api('GET', '/api/admin/settings'));
    if (!s) return;
    for (const k of settingKeys) { const input = $(`set-${k}`); if (input.type === 'checkbox') input.checked = !!s[k]; else input.value = s[k]; }
  }
  $('settings-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = {};
    for (const k of settingKeys) { const input = $(`set-${k}`); body[k] = input.type === 'checkbox' ? input.checked : Number(input.value); }
    $('settings-error').textContent = '';
    try { await api('PUT', '/api/admin/settings', body); toast('Settings saved.'); }
    catch (err) { if (err.status !== 401) $('settings-error').textContent = err.message; }
  });

  // ------------------------------------------------------------------ admin users
  $('admin-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const r = await run(() => api('POST', '/api/admin/admin-users', { userName: $('adm-user').value.trim(), displayName: $('adm-display').value.trim(), role: $('adm-role').value, password: $('adm-password').value }), 'Administrator created.');
    $('adm-password').value = '';
    if (r) { $('adm-user').value = ''; $('adm-display').value = ''; loadAdmins(); }
  });
  async function loadAdmins() {
    if (!state.isAdmin) return;
    const list = (await run(() => api('GET', '/api/admin/admin-users'))) || [];
    $('adm-body').replaceChildren(...list.map((u) => el('tr', null, td(u.userName, 'seq'), td(u.displayName), td(u.role),
      el('td', null, tag(u.isActive ? 'Active' : 'Disabled', u.isActive ? 'ok' : 'err')), td(fmtDateTime(u.lastLoginAtUtc)),
      el('td', null, el('div', { class: 'actions' },
        el('button', { type: 'button', text: 'Reset password', onclick: async () => {
          const pw = prompt(`New password for ${u.userName} (at least 10 characters):`);
          if (!pw) return;
          await run(() => api('PUT', `/api/admin/admin-users/${u.id}`, { password: pw }), 'Password changed; their sessions were ended.');
        } }),
        el('button', { type: 'button', text: u.role === 'Administrator' ? 'Make supervisor' : 'Make administrator', onclick: async () => {
          await run(() => api('PUT', `/api/admin/admin-users/${u.id}`, { role: u.role === 'Administrator' ? 'Supervisor' : 'Administrator' }), 'Role changed.');
          loadAdmins();
        } }),
        el('button', { type: 'button', class: u.isActive ? 'danger' : null, text: u.isActive ? 'Disable' : 'Enable', onclick: async () => {
          await run(() => api('PUT', `/api/admin/admin-users/${u.id}`, { isActive: !u.isActive }), 'Updated.');
          loadAdmins();
        } }))))));
  }

  // ------------------------------------------------------------------ audit
  $('audit-refresh').addEventListener('click', loadAudit);
  async function loadAudit() {
    if (!state.isAdmin) return;
    const list = (await run(() => api('GET', '/api/admin/audit?take=500'))) || [];
    $('audit-body').replaceChildren(...list.map((a) => el('tr', null, td(fmtDateTime(a.atUtc)), td(a.user), td(a.action),
      td(`${a.entityType}${a.entityId ? ` #${a.entityId}` : ''}`), td(a.details, 'wrap'))));
  }

  // ------------------------------------------------------------------ system
  $('sys-refresh').addEventListener('click', loadSystem);
  $('metrics-reset').addEventListener('click', async () => { await run(() => api('POST', '/api/admin/metrics/reset', {}), 'Samples cleared.'); loadSystem(); });
  $('sys-backup').addEventListener('click', async (e) => {
    e.target.disabled = true;
    const r = await run(() => api('POST', '/api/admin/backup', {}));
    e.target.disabled = false;
    if (r) toast(`Backup written: ${r.path} (${num(Math.round(r.bytes / 1024))} KB)`);
  });
  async function loadSystem() {
    if (!state.isAdmin) return;
    let health = null;
    try { health = await (await fetch('/health/ready', { cache: 'no-store' })).json(); } catch { /* shown below */ }
    const dl = $('health');
    if (!health) { dl.replaceChildren(el('dt', { text: 'Status' }), el('dd', { text: 'Unreachable' })); }
    else {
      const rows = [['Status', health.status], ['Database', health.database ? 'OK' : 'NOT AVAILABLE'], ['Accepting entries', health.acceptingSubmissions ? 'Yes' : 'No'],
        ['Last FCFS sequence', health.lastSequence], ['Queued for commit', health.queueDepth], ['Version', health.version], ['Mode', health.isSimulation ? 'Simulation' : 'Production'], ['Server time', fmtDateTime(health.serverTimeUtc)]];
      dl.replaceChildren(...rows.flatMap(([k, v]) => [el('dt', { text: k }), el('dd', { text: String(v) })]));
    }
    const m = await run(() => api('GET', '/api/admin/metrics'));
    if (m) $('metrics-body').replaceChildren(...m.latencies.map((l) => el('tr', null, td(l.name), td(num(l.count), 'num'),
      td(l.p50Ms.toFixed(1), 'num'), td(l.p95Ms.toFixed(1), 'num'), td(l.p99Ms.toFixed(1), 'num'), td(l.maxMs.toFixed(1), 'num'))));
  }

  // ------------------------------------------------------------------ boot: resume an existing admin session
  (async () => {
    try {
      const res = await fetch('/api/admin/auth/me', { credentials: 'same-origin', cache: 'no-store' });
      if (res.ok) { await startApp(await res.json()); return; }
    } catch { /* fall through */ }
    showLogin('');
  })();
})();
