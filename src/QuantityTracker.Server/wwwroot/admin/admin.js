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
    trades: [],          // TradeDto[] (newest relevant first; the running trade first)
    lastRunningId: null, // id of the running trade at the last load (to follow a newly started trade)
    tradeKey: null,      // selected trade on the live queue: trade id as text, or 'none' (entries recorded before trades)
    rejectEnabled: false,
    selected: new Set(), // ids of selected pending rows (live queue)
    tradeFields: [],     // TradeFieldDto[]
    editingTradeId: null,
  };
  const NO_TRADE = 'none';
  const keyOf = (it) => (it.tradeId === null || it.tradeId === undefined ? NO_TRADE : String(it.tradeId));
  const tradeById = (id) => state.trades.find((t) => t.id === id);
  const runningTrade = () => state.trades.find((t) => t.status === 'Running');
  const statusText = (s) => (s === 'Done' ? 'Accepted' : s);
  const statusKind = (s) => (String(s).toLowerCase() === 'pending' ? 'warn' : String(s).toLowerCase() === 'rejected' ? 'err' : 'ok');
  const tradeStateText = (t) => (t.status === 'Closed' ? 'Ended' : t.status);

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
    await loadUiSettings();
    await loadTrades();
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

  async function loadUiSettings() {
    const s = await run(() => api('GET', '/api/admin/ui-settings'));
    state.rejectEnabled = !!(s && s.rejectEnabled);
    document.querySelectorAll('[data-reject]').forEach((b) => { b.hidden = !state.rejectEnabled; });
  }

  // ------------------------------------------------------------------ trades (selector, totals, start/end)
  const tradeOptionLabel = (t) => `${t.status === 'Running' ? '● ' : ''}#${t.id} ${t.name} – ${tradeStateText(t)}`;

  async function loadTrades() {
    const list = await run(() => api('GET', '/api/admin/trades'));
    if (!list) return;
    state.trades = list;
    const running = runningTrade();
    const previousKey = state.tradeKey;
    // A newly started trade (here or by another admin) is shown at once; otherwise the admin's choice is kept.
    const newlyStarted = running && running.id !== state.lastRunningId;
    state.lastRunningId = running ? running.id : null;
    if (newlyStarted) { if (state.tradeKey !== String(running.id)) state.selected.clear(); state.tradeKey = String(running.id); }
    else if (!state.tradeKey || (state.tradeKey !== NO_TRADE && !tradeById(Number(state.tradeKey))))
      state.tradeKey = running ? String(running.id) : list.length ? String(list[0].id) : NO_TRADE;
    const options = list.map((t) => el('option', { value: String(t.id), text: tradeOptionLabel(t) }));
    options.push(el('option', { value: NO_TRADE, text: 'Entries recorded before trades' }));
    $('q-trade').replaceChildren(...options);
    $('q-trade').value = state.tradeKey;
    const keep = $('h-trade').value;
    $('h-trade').replaceChildren(el('option', { value: '', text: 'All' }), ...list.map((t) => el('option', { value: String(t.id), text: `#${t.id} ${t.name}` })),
      el('option', { value: NO_TRADE, text: 'Before trades' }));
    $('h-trade').value = keep;
    renderTradeBar();
    if (state.tradeKey !== previousKey && previousKey !== null) { renderQueue(); scheduleKpis(); }
    if (state.tab === 'trades') renderTrades();
  }

  function selectedTrade() { return state.tradeKey === NO_TRADE ? null : tradeById(Number(state.tradeKey)) || null; }

  function renderTradeBar() {
    const t = selectedTrade();
    const running = runningTrade();
    const tagEl = $('q-trade-state');
    tagEl.textContent = t ? tradeStateText(t) : 'No trade';
    tagEl.className = `tag ${t && t.status === 'Running' ? 'ok' : t && t.status === 'Draft' ? 'warn' : ''}`;
    $('q-trade-info').textContent = !t ? 'Entries recorded before trades were introduced.'
      : [t.startedAtUtc ? `started ${fmtDateTime(t.startedAtUtc)}${t.startedBy ? ` by ${t.startedBy}` : ''}` : 'not started',
         t.closedAtUtc ? `ended ${fmtDateTime(t.closedAtUtc)}` : '',
         t.fields.filter((f) => f.value).map((f) => `${f.label}: ${f.value}`).join(' · ')].filter(Boolean).join(' · ');
    $('q-start').hidden = !state.isAdmin || !t || t.status !== 'Draft';
    $('q-start').disabled = !!running;
    $('q-start').title = running ? `Trade #${running.id} is running. End it first.` : '';
    $('q-end').hidden = !state.isAdmin || !t || t.status !== 'Running';
    $('no-trade-banner').hidden = !!running;
  }

  $('q-trade').addEventListener('change', () => {
    state.tradeKey = $('q-trade').value;
    state.selected.clear();
    renderTradeBar();
    renderQueue();
    refreshKpis();
  });
  $('q-start').addEventListener('click', () => { const t = selectedTrade(); if (t) startTrade(t); });
  $('q-end').addEventListener('click', () => { const t = selectedTrade(); if (t) endTrade(t); });

  async function startTrade(t) {
    if (!confirm(`Start trade #${t.id} ${t.name}?\n\nFrom now on every operator entry is recorded under this trade.`)) return;
    if (await run(() => api('POST', `/api/admin/trades/${t.id}/start`, {}), `Trade #${t.id} started.`)) { state.tradeKey = String(t.id); await loadTrades(); refreshKpis(); }
  }

  async function endTrade(t) {
    const pending = t.totals ? t.totals.pendingCount : 0;
    if (!confirm(`End trade #${t.id} ${t.name}?\n\nNew entries are refused until another trade is started.${pending ? `\n${pending} entries are still pending; they can still be accepted after the trade has ended.` : ''}`)) return;
    if (await run(() => api('POST', `/api/admin/trades/${t.id}/end`, {}), `Trade #${t.id} ended.`)) { await loadTrades(); refreshKpis(); }
  }

  // ------------------------------------------------------------------ tabs
  document.querySelectorAll('#tabs button').forEach((b) => b.addEventListener('click', () => switchTab(b.dataset.tab)));
  function switchTab(name) {
    state.tab = name;
    document.querySelectorAll('#tabs button').forEach((b) => b.classList.toggle('active', b.dataset.tab === name));
    document.querySelectorAll('.tab').forEach((s) => { s.hidden = s.id !== `tab-${name}`; });
    const loaders = { queue: () => { renderQueue(); refreshKpis(); }, trades: loadTradesTab, history: () => loadHistory(true), operators: loadOperators, sessions: loadSessions, attempts: loadAttempts, rooms: loadRooms, settings: loadSettings, admins: loadAdmins, audit: loadAudit, system: loadSystem };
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
    conn.on('submissionsProcessed', (p) => onEvent({ kind: 'p', sequences: p.sequences }));
    conn.on('tradeChanged', () => { loadTrades(); scheduleKpis(); });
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
      for (const seq of e.sequences) queue.processed(seq);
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
    await loadTrades();
    renderQueue();
    refreshKpis();
  }

  function scheduleRender() {
    if (renderQueued) return;
    renderQueued = true;
    requestAnimationFrame(() => { renderQueued = false; renderQueue(); });
  }

  /** Pending items of the selected trade, ascending FCFS sequence. */
  const viewItems = () => queue.items.filter((it) => keyOf(it) === state.tradeKey);

  function renderQueue() {
    const body = $('queue-body');
    const items = viewItems();
    const ids = new Set(items.map((it) => it.id));
    for (const id of [...state.selected]) if (!ids.has(id)) state.selected.delete(id);
    const rows = items.map((it) => {
      const accept = el('button', { class: 'done', type: 'button', text: 'Accept', onclick: () => processItems('accept', [it], accept) });
      const reject = state.rejectEnabled ? el('button', { class: 'reject', type: 'button', text: 'Reject', onclick: () => processItems('reject', [it], reject) }) : null;
      const box = el('input', { type: 'checkbox', title: 'Select' });
      box.checked = state.selected.has(it.id);
      const tr = el('tr', { class: [freshRows.has(it.sequence) ? 'new' : '', box.checked ? 'selected' : ''].join(' ').trim() || null },
        el('td', { class: 'check' }, box),
        td(it.sequence, 'seq'), td(it.operatorNumber), td(it.operatorName), td(it.room), td(num(it.quantity), 'num qty'),
        td(fmtDate(it.committedAtUtc)), td(fmtTime(it.committedAtUtc)), el('td', null, tag('Pending', 'warn')), el('td', null, el('div', { class: 'actions' }, accept, reject)));
      box.addEventListener('change', () => {
        if (box.checked) state.selected.add(it.id); else state.selected.delete(it.id);
        tr.classList.toggle('selected', box.checked);
        updateSelectionButtons();
      });
      return tr;
    });
    freshRows.clear();
    body.replaceChildren(...rows);
    $('queue-empty').hidden = rows.length > 0;
    const qty = items.reduce((s, i) => s + i.quantity, 0);
    $('queue-meta').textContent = `${items.length} pending in this trade · ${num(qty)} units · last sequence ${queue.last}${queue.hasGap ? ' · reconciling…' : ''}`;
    updateSelectionButtons();
  }

  function updateSelectionButtons() {
    const n = state.selected.size;
    const total = viewItems().length;
    $('q-accept-selected').disabled = n === 0;
    $('q-reject-selected').disabled = n === 0;
    $('q-accept-selected').textContent = n ? `Accept selected (${n})` : 'Accept selected';
    $('q-reject-selected').textContent = n ? `Reject selected (${n})` : 'Reject selected';
    $('q-accept-all').disabled = total === 0;
    $('q-reject-all').disabled = total === 0;
    $('q-accept-all').textContent = total ? `Accept all (${total})` : 'Accept all';
    $('q-reject-all').textContent = total ? `Reject all (${total})` : 'Reject all';
    const all = $('q-select-all');
    all.checked = total > 0 && n === total;
    all.indeterminate = n > 0 && n < total;
  }

  $('q-select-all').addEventListener('change', () => {
    state.selected.clear();
    if ($('q-select-all').checked) for (const it of viewItems()) state.selected.add(it.id);
    renderQueue();
  });
  $('q-accept-selected').addEventListener('click', () => processItems('accept', viewItems().filter((it) => state.selected.has(it.id))));
  $('q-reject-selected').addEventListener('click', () => processItems('reject', viewItems().filter((it) => state.selected.has(it.id))));
  $('q-accept-all').addEventListener('click', () => processAll('accept'));
  $('q-reject-all').addEventListener('click', () => processAll('reject'));

  const verb = (action) => (action === 'accept' ? 'Accepted' : 'Rejected');

  /** Individual or selected entries. */
  async function processItems(action, items, btn) {
    if (!items.length) return;
    if (items.length > 1 || action === 'reject') {
      const qty = items.reduce((s, i) => s + i.quantity, 0);
      if (!confirm(`${action === 'accept' ? 'Accept' : 'Reject'} ${items.length} entr${items.length === 1 ? 'y' : 'ies'} (total quantity ${num(qty)})?`)) return;
    }
    if (btn) btn.disabled = true;
    const r = await run(() => api('POST', '/api/admin/submissions/process', { action, ids: items.map((i) => i.id) }));
    if (r) {
      for (const it of items) { queue.processed(it.sequence); state.selected.delete(it.id); }
      if (items.length > 1) toast(`${verb(action)} ${num(r.changed)} entr${r.changed === 1 ? 'y' : 'ies'}.`);
      renderQueue();
      scheduleKpis();
    } else if (btn) btn.disabled = false;
  }

  /** Every pending entry of the selected trade that is on screen now (sequence up to the contiguous high-water mark). */
  async function processAll(action) {
    const upTo = queue.last;
    const items = viewItems().filter((it) => it.sequence <= upTo);
    if (!items.length) return;
    const t = selectedTrade();
    const qty = items.reduce((s, i) => s + i.quantity, 0);
    const name = t ? `trade #${t.id} ${t.name}` : 'entries recorded before trades';
    if (!confirm(`${action === 'accept' ? 'Accept' : 'Reject'} ALL ${items.length} pending entr${items.length === 1 ? 'y' : 'ies'} of ${name} (total quantity ${num(qty)})?\n\nEntries that arrive after this moment are not included.`)) return;
    const r = await run(() => api('POST', '/api/admin/submissions/process', { action, all: true, tradeId: t ? t.id : null, upToSequence: upTo }));
    if (r) {
      for (const it of items) queue.processed(it.sequence);
      state.selected.clear();
      toast(`${verb(action)} ${num(r.changed)} entr${r.changed === 1 ? 'y' : 'ies'}.`);
      renderQueue();
      scheduleKpis();
    }
  }

  function scheduleKpis() {
    clearTimeout(state.kpiTimer);
    state.kpiTimer = setTimeout(refreshKpis, 500);
  }

  async function refreshKpis() {
    const k = await run(() => api('GET', '/api/admin/kpis?scope=today'));
    if (k) {
      $('k-active').textContent = num(k.activeOperators);
      $('k-registered').textContent = `of ${num(k.registeredOperators)} registered`;
    }
    const t = selectedTrade();
    const totals = await run(() => api('GET', `/api/admin/trades/totals${t ? `?tradeId=${t.id}` : ''}`));
    if (!totals) return;
    $('k-entries').textContent = num(totals.entries);
    $('k-qty').textContent = num(totals.quantity);
    $('k-pending').textContent = num(totals.pendingCount);
    $('k-pending-qty').textContent = `qty ${num(totals.pendingQuantity)}`;
    $('k-accepted').textContent = num(totals.acceptedCount);
    $('k-accepted-qty').textContent = `qty ${num(totals.acceptedQuantity)}`;
    $('k-rejected').textContent = num(totals.rejectedCount);
    $('k-rejected-qty').textContent = `qty ${num(totals.rejectedQuantity)}`;
  }
  setInterval(() => { if (state.me && state.tab === 'queue') refreshKpis(); }, 30000);

  // ------------------------------------------------------------------ history
  function historyQuery() {
    const p = new URLSearchParams();
    const add = (k, v) => { if (v) p.set(k, v); };
    add('from', $('h-from').value); add('to', $('h-to').value);
    add('operatorId', $('h-operator').value); add('roomId', $('h-room').value);
    add('status', $('h-status').value); add('search', $('h-search').value.trim());
    const trade = $('h-trade').value;
    if (trade === NO_TRADE) p.set('noTrade', 'true'); else add('tradeId', trade);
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
    const rows = page.items.map((s) => {
      const t = s.tradeId ? tradeById(s.tradeId) : null;
      return el('tr', null,
        td(s.sequence, 'seq'), td(s.tradeId ? (t ? `#${t.id} ${t.name}` : `#${s.tradeId}`) : '—'), td(s.operatorNumber), td(s.operatorName), td(s.room), td(num(s.quantity), 'num qty'),
        td(fmtDate(s.committedAtUtc)), td(fmtTime(s.committedAtUtc)),
        el('td', null, tag(statusText(s.status), statusKind(s.status))), td(fmtDateTime(s.processedAtUtc)), td(s.processedBy), td(s.sourceType));
    });
    if (reset) $('history-body').replaceChildren(...rows); else $('history-body').append(...rows);
    state.historyCursor = page.nextCursor;
    $('history-more').hidden = !page.nextCursor;
  }

  // ------------------------------------------------------------------ trades tab
  async function loadTradesTab() {
    state.tradeFields = (await run(() => api('GET', '/api/admin/trade-fields'))) || [];
    if (state.editingTradeId === null) renderTradeForm(null);
    await loadTrades();
    renderTrades();
  }

  /** Builds the inputs for the custom fields; `trade` = the trade being edited (its values are filled in) or null. */
  function renderTradeForm(trade) {
    state.editingTradeId = trade ? trade.id : null;
    $('trade-form-title').textContent = trade ? `Edit trade #${trade.id}` : 'New trade';
    $('trade-save').textContent = trade ? 'Save changes' : 'Create trade';
    $('trade-cancel').hidden = !trade;
    $('trade-name').value = trade ? trade.name : '';
    $('trade-error').textContent = '';
    const value = (label) => { const f = trade && trade.fields.find((x) => x.label.toLowerCase() === label.toLowerCase()); return f && f.value ? f.value : ''; };
    $('trade-fields').replaceChildren(...state.tradeFields.map((f) => {
      let input;
      if (f.type === 'Dropdown') {
        input = el('select', null, el('option', { value: '', text: f.required ? '(choose)' : '' }), ...(f.options || []).map((o) => el('option', { value: o, text: o })));
      } else {
        input = el('input', { type: f.type === 'Number' ? 'number' : f.type === 'Date' ? 'date' : 'text', maxlength: f.type === 'Text' ? '200' : null, step: f.type === 'Number' ? 'any' : null });
      }
      input.dataset.field = f.label;
      input.required = !!f.required;
      input.value = value(f.label);
      return el('label', null, `${f.label}${f.required ? ' *' : ''}`, input);
    }));
  }

  $('trade-cancel').addEventListener('click', () => renderTradeForm(null));
  $('trade-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const values = {};
    document.querySelectorAll('#trade-fields [data-field]').forEach((i) => { values[i.dataset.field] = i.value; });
    const body = { name: $('trade-name').value.trim(), values };
    $('trade-error').textContent = '';
    try {
      const id = state.editingTradeId;
      const t = id === null ? await api('POST', '/api/admin/trades', body) : await api('PUT', `/api/admin/trades/${id}`, body);
      toast(id === null ? `Trade #${t.id} created (Draft). Press Start when the trade begins.` : 'Trade updated.');
      renderTradeForm(null);
      await loadTrades();
      renderTrades();
    } catch (err) { if (err.status !== 401) $('trade-error').textContent = err.message; }
  });

  function renderTrades() {
    const running = runningTrade();
    $('trades-body').replaceChildren(...state.trades.map((t) => {
      const tot = t.totals || {};
      const act = (label, fn, cls, disabled, title) => el('button', { type: 'button', class: cls, text: label, onclick: fn, disabled: disabled || null, title: title || null });
      const actions = el('div', { class: 'actions' },
        state.isAdmin && t.status === 'Draft' ? act('Start', () => startTrade(t), 'primary', !!running, running ? `Trade #${running.id} is running` : '') : null,
        state.isAdmin && t.status === 'Running' ? act('End', () => endTrade(t), 'danger') : null,
        state.isAdmin && t.status !== 'Closed' ? act('Edit', () => { renderTradeForm(t); $('trade-name').focus(); }) : null,
        state.isAdmin && t.status === 'Draft' ? act('Delete', async () => {
          if (!confirm(`Delete draft trade #${t.id} ${t.name}?`)) return;
          if (await run(() => api('DELETE', `/api/admin/trades/${t.id}`), 'Trade deleted.') !== undefined) { await loadTrades(); renderTrades(); }
        }, 'danger') : null,
        act('Operators', () => showTradeOperators(t)),
        act('Open queue', () => { state.tradeKey = String(t.id); $('q-trade').value = state.tradeKey; state.selected.clear(); renderTradeBar(); switchTab('queue'); }));
      return el('tr', null, td(t.id, 'seq'), td(t.name), el('td', null, tag(tradeStateText(t), t.status === 'Running' ? 'ok' : t.status === 'Draft' ? 'warn' : '')),
        td(t.fields.filter((f) => f.value).map((f) => `${f.label}: ${f.value}`).join(' · '), 'wrap'),
        td(t.startedAtUtc ? `${fmtDateTime(t.startedAtUtc)} · ${t.startedBy || ''}` : ''), td(t.closedAtUtc ? `${fmtDateTime(t.closedAtUtc)} · ${t.closedBy || ''}` : ''),
        td(num(tot.entries), 'num'), td(num(tot.quantity), 'num qty'), td(`${num(tot.pendingCount)} / ${num(tot.pendingQuantity)}`, 'num'),
        td(`${num(tot.acceptedCount)} / ${num(tot.acceptedQuantity)}`, 'num'), td(`${num(tot.rejectedCount)} / ${num(tot.rejectedQuantity)}`, 'num'),
        el('td', null, actions));
    }));
  }

  async function showTradeOperators(t) {
    const rows = await run(() => api('GET', `/api/admin/trades/operators?tradeId=${t.id}`));
    if (!rows) return;
    $('trade-ops').hidden = false;
    $('trade-ops-title').textContent = `Operator breakdown – trade #${t.id} ${t.name}`;
    const total = rows.reduce((a, r) => ({ entries: a.entries + r.entries, quantity: a.quantity + r.quantity, pq: a.pq + r.pendingQuantity, aq: a.aq + r.acceptedQuantity, rq: a.rq + r.rejectedQuantity, pc: a.pc + r.pendingCount, ac: a.ac + r.acceptedCount, rc: a.rc + r.rejectedCount }),
      { entries: 0, quantity: 0, pq: 0, aq: 0, rq: 0, pc: 0, ac: 0, rc: 0 });
    $('trade-ops-body').replaceChildren(...rows.map((r) => el('tr', null, td(r.operatorNumber, 'seq'), td(r.operatorName), td(num(r.entries), 'num'), td(num(r.quantity), 'num qty'),
      td(num(r.pendingQuantity), 'num'), td(num(r.acceptedQuantity), 'num'), td(num(r.rejectedQuantity), 'num'), td(num(r.pendingCount), 'num'), td(num(r.acceptedCount), 'num'), td(num(r.rejectedCount), 'num'))),
      el('tr', { class: 'total' }, td('TOTAL', 'seq'), td(''), td(num(total.entries), 'num'), td(num(total.quantity), 'num qty'), td(num(total.pq), 'num'), td(num(total.aq), 'num'), td(num(total.rq), 'num'),
        td(num(total.pc), 'num'), td(num(total.ac), 'num'), td(num(total.rc), 'num')));
    $('trade-ops-csv').href = `/api/admin/submissions/export.csv?tradeId=${t.id}`;
    $('trade-ops').scrollIntoView({ behavior: 'smooth' });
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
  const settingKeys = ['maxQuantity', 'rejectEnabled', 'sessionAbsoluteHours', 'sessionStaleMinutes', 'heartbeatSeconds', 'lockoutThreshold', 'lockoutMinutes', 'pinExpiryDays', 'pinLength', 'allowOfflineBuffering', 'maxOfflineBuffer', 'adminSessionHours'];
  async function loadSettings() {
    if (!state.isAdmin) return;
    const s = await run(() => api('GET', '/api/admin/settings'));
    if (!s) return;
    for (const k of settingKeys) { const input = $(`set-${k}`); if (input.type === 'checkbox') input.checked = !!s[k]; else input.value = s[k]; }
    const fields = await run(() => api('GET', '/api/admin/trade-fields'));
    $('fields-body').replaceChildren(...(fields || []).map(fieldRow));
    $('fields-error').textContent = '';
  }

  function fieldRow(f) {
    const type = el('select', null, ...['Text', 'Number', 'Date', 'Dropdown'].map((t) => el('option', { value: t, text: t })));
    type.value = f ? f.type : 'Text';
    const options = el('input', { type: 'text', maxlength: '2000', placeholder: 'e.g. Grade A, Grade B' });
    options.value = f && f.options ? f.options.join(', ') : '';
    const toggle = () => { options.disabled = type.value !== 'Dropdown'; };
    type.addEventListener('change', toggle);
    toggle();
    const label = el('input', { type: 'text', maxlength: '60', placeholder: 'e.g. Supplier' });
    label.value = f ? f.label : '';
    const required = el('input', { type: 'checkbox' });
    required.checked = !!(f && f.required);
    const tr = el('tr', null, el('td', null, label), el('td', null, type), el('td', { class: 'check' }, required), el('td', null, options),
      el('td', null, el('button', { type: 'button', class: 'danger', text: 'Remove', onclick: () => tr.remove() })));
    tr.read = () => ({ label: label.value.trim(), type: type.value, required: required.checked,
      options: type.value === 'Dropdown' ? options.value.split(',').map((o) => o.trim()).filter(Boolean) : null });
    return tr;
  }

  $('fields-add').addEventListener('click', () => { const r = fieldRow(null); $('fields-body').append(r); r.querySelector('input').focus(); });
  $('fields-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = [...$('fields-body').children].map((tr) => tr.read()).filter((f) => f.label);
    $('fields-error').textContent = '';
    try {
      const saved = await api('PUT', '/api/admin/trade-fields', body);
      $('fields-body').replaceChildren(...saved.map(fieldRow));
      toast('Trade fields saved.');
    } catch (err) { if (err.status !== 401) $('fields-error').textContent = err.message; }
  });
  $('settings-form').addEventListener('submit', async (e) => {
    e.preventDefault();
    const body = {};
    for (const k of settingKeys) { const input = $(`set-${k}`); body[k] = input.type === 'checkbox' ? input.checked : Number(input.value); }
    $('settings-error').textContent = '';
    try { await api('PUT', '/api/admin/settings', body); toast('Settings saved.'); await loadUiSettings(); renderQueue(); }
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
