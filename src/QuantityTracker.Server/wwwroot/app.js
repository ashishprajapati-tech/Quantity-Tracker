/* Quantity Entry — operator page.
 *
 * Guarantees implemented here (the server enforces the rest):
 *  - Every deliberate Enter creates ONE new request ID (crypto UUID). Typing 25 + Enter twice = two requests = two records.
 *  - The request is written to the local outbox BEFORE it is sent, and stays there until the server confirms it.
 *    A retry (network drop, timeout, page reload, phone sleep, server restart) re-sends the SAME request ID, so the
 *    server returns the original result instead of storing a second record.
 *  - Success is shown only after the server's confirmation, together with the server's FCFS sequence number.
 *    The page never invents a queue position.
 *  - Identity (operator, room) is never sent: the server derives it from the HttpOnly session cookie.
 *  - Nothing secret is stored in localStorage: only unconfirmed entries (request ID, quantity, operator id, capture time).
 */
(() => {
  "use strict";

  const OUTBOX_KEY = "qt.outbox.v1";
  const KB_KEY = "qt.hideKeyboard";
  const SEND_TIMEOUT_MS = 8000;

  const $ = (id) => document.getElementById(id);
  const el = {
    simBanner: $("sim-banner"), bootView: $("boot-view"), bootMessage: $("boot-message"),
    loginView: $("login-view"), loginForm: $("login-form"), loginRoom: $("login-room"), loginNumber: $("login-number"), loginPin: $("login-pin"),
    loginButton: $("login-button"), loginError: $("login-error"), loginPending: $("login-pending"),
    entryView: $("entry-view"), opName: $("op-name"), opNumber: $("op-number"), opRoom: $("op-room"), conn: $("conn"), logout: $("logout"),
    todayQty: $("today-qty"), todayCount: $("today-count"), entryForm: $("entry-form"), qty: $("qty"), send: $("send"), status: $("status"),
    unconfirmedBox: $("unconfirmed-box"), unconfirmed: $("unconfirmed"), recent: $("recent"), hideKb: $("hide-kb"),
    tradeLine: $("trade-line"),
  };
  const TRADE_POLL_MS = 4000;

  const state = {
    session: null,          // OperatorSessionDto
    connection: "connected",
    sending: false,
    retryTimer: null,
    retryDelay: 1000,
    heartbeatTimer: null,
    recent: [],             // SubmissionReceiptDto[] newest first
    todayCount: 0,
    todayQty: 0,
    currentRequestId: null, // the entry whose value is shown in the input
    trade: null,            // OperatorTradeDto { running, name }: entries are accepted only while a trade is running
    tradeTimer: null,
  };

  // ------------------------------------------------------------------ outbox (persistent)

  function loadOutbox() {
    try {
      const list = JSON.parse(localStorage.getItem(OUTBOX_KEY) || "[]");
      // An entry that was "sending" when the page died has an unknown outcome: it will be re-sent with the same ID.
      return Array.isArray(list) ? list.map((e) => (e.state === "sending" ? { ...e, state: "awaiting" } : e)) : [];
    } catch { return []; }
  }
  let outbox = loadOutbox();

  function saveOutbox() {
    try { localStorage.setItem(OUTBOX_KEY, JSON.stringify(outbox)); }
    catch (e) { showStatus("failed", "This browser cannot store unconfirmed entries (storage full or blocked). Keep this page open until entries are confirmed."); }
  }

  const mine = () => (state.session ? outbox.filter((e) => e.operatorId === state.session.operatorId) : []);
  const unresolved = () => mine().filter((e) => e.state !== "failed");

  function newRequestId() {
    if (crypto.randomUUID) return crypto.randomUUID();
    const b = crypto.getRandomValues(new Uint8Array(16));
    b[6] = (b[6] & 0x0f) | 0x40; b[8] = (b[8] & 0x3f) | 0x80;
    const h = [...b].map((x) => x.toString(16).padStart(2, "0")).join("");
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
  }

  // ------------------------------------------------------------------ HTTP

  async function api(method, url, body, { timeout = SEND_TIMEOUT_MS, auth = true } = {}) {
    const headers = { "Accept": "application/json", "X-QT-Client": "web" };
    if (body !== undefined) headers["Content-Type"] = "application/json";
    if (auth && state.session) headers["X-CSRF-Token"] = state.session.csrfToken;
    const ctrl = new AbortController();
    const t = setTimeout(() => ctrl.abort(), timeout);
    try {
      const res = await fetch(url, { method, headers, body: body === undefined ? undefined : JSON.stringify(body), credentials: "same-origin", cache: "no-store", signal: ctrl.signal });
      let data = null;
      try { data = await res.json(); } catch { /* empty body */ }
      return { status: res.status, ok: res.ok, data };
    } finally {
      clearTimeout(t);
    }
  }

  // ------------------------------------------------------------------ validation (mirrors the server; the server decides)

  function validate(text) {
    const max = state.session?.policy?.maxQuantity ?? 9999;
    if (text === "") return { ok: false, msg: "Enter a quantity." };
    if (/[.,]/.test(text)) return { ok: false, msg: "Whole numbers only (no decimals)." };
    if (text.startsWith("-")) return { ok: false, msg: "Negative quantities are not allowed." };
    if (!/^[0-9]+$/.test(text)) return { ok: false, msg: "Numbers only." };
    const trimmed = text.replace(/^0+/, "");
    if (trimmed.length > 10) return { ok: false, msg: "That number is too large." };
    const value = trimmed === "" ? 0 : Number(trimmed);
    if (value === 0) return { ok: false, msg: "Zero is not allowed." };
    if (value > 2147483647) return { ok: false, msg: "That number is too large." };
    if (value > max) return { ok: false, msg: `Maximum quantity is ${max}.` };
    return { ok: true, value };
  }

  // ------------------------------------------------------------------ UI helpers

  function show(view) {
    for (const v of [el.bootView, el.loginView, el.entryView]) v.hidden = v !== view;
  }

  function showStatus(kind, text) {
    el.status.dataset.state = kind;
    el.status.textContent = text;
    el.status.classList.remove("flash");
    void el.status.offsetWidth; // restart animation
    if (kind === "confirmed" || kind === "failed" || kind === "invalid") el.status.classList.add("flash");
  }

  function setConnection(c) {
    state.connection = c;
    el.conn.dataset.state = c;
    el.conn.textContent = c === "connected" ? "Connected" : c === "reconnecting" ? "Reconnecting…" : "Connection lost";
  }

  const timeOf = (iso) => new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit", second: "2-digit", hour12: false });

  function li(parts) {
    const item = document.createElement("li");
    for (const [cls, text] of parts) {
      const s = document.createElement("span");
      s.className = cls;
      s.textContent = text;
      item.appendChild(s);
    }
    return item;
  }

  function renderRecent() {
    el.recent.replaceChildren(...state.recent.slice(0, 10).map((r) => li([["seq", "#" + r.sequence], ["qty", String(r.quantity)], ["time", timeOf(r.committedAtUtc)]])));
    el.todayQty.textContent = state.todayQty.toLocaleString();
    el.todayCount.textContent = state.todayCount.toLocaleString();
  }

  function renderOutbox() {
    const items = mine();
    el.unconfirmedBox.hidden = items.length === 0;
    el.unconfirmed.replaceChildren(...items.map((e, i) => {
      const label = e.state === "failed" ? `FAILED: ${e.error || "requires attention"}`
        : e.state === "sending" ? "sending…" : "NOT accepted yet — retrying";
      const row = li([["seq", `local #${i + 1}`], ["qty", String(e.quantity)], ["time", timeOf(new Date(e.capturedAt).toISOString())], [e.state === "failed" ? "state-failed" : "time", label]]);
      if (e.state === "failed") {
        const b = document.createElement("button");
        b.type = "button";
        b.className = "link";
        b.textContent = "Dismiss";
        b.addEventListener("click", () => { outbox = outbox.filter((x) => x.requestId !== e.requestId); saveOutbox(); renderOutbox(); focusInput(); });
        row.appendChild(b);
      }
      return row;
    }));
  }

  function focusInput() {
    if (!el.entryView.hidden && document.visibilityState === "visible") el.qty.focus({ preventScroll: true });
  }

  function applyKeyboardPreference() {
    const hide = localStorage.getItem(KB_KEY) === "1";
    el.hideKb.checked = hide;
    el.qty.inputMode = hide ? "none" : "numeric";
  }

  // ------------------------------------------------------------------ trade state

  /** Applies the server's trade state: while no trade runs the entry field is locked and the page polls until one starts. */
  function applyTrade(trade) {
    if (!trade) return;
    const wasRunning = state.trade ? state.trade.running : null;
    state.trade = trade;
    el.tradeLine.dataset.state = trade.running ? "running" : "waiting";
    el.tradeLine.textContent = trade.running ? `Trade: ${trade.name}` : "Waiting for the trade to start — entries are not accepted yet";
    el.qty.disabled = !trade.running;
    el.send.disabled = !trade.running;
    if (trade.running) {
      stopTradePoll();
      if (wasRunning === false) { showStatus("idle", `Trade "${trade.name}" has started. Ready.`); focusInput(); }
    } else {
      startTradePoll();
      if (wasRunning === true) showStatus("invalid", "The trade has ended. Wait for the next trade to start.");
    }
  }

  function startTradePoll() {
    if (state.tradeTimer) return;
    state.tradeTimer = setInterval(async () => {
      if (!state.session) return stopTradePoll();
      try {
        const r = await api("GET", "/api/trade", undefined, { timeout: 4000 });
        if (r.ok) applyTrade(r.data);
        else if (r.status === 401) sessionEnded(r.data);
      } catch { /* heartbeat reports the connection */ }
    }, TRADE_POLL_MS);
  }
  function stopTradePoll() {
    if (state.tradeTimer) clearInterval(state.tradeTimer);
    state.tradeTimer = null;
  }

  // ------------------------------------------------------------------ session

  async function boot() {
    applyKeyboardPreference();
    show(el.bootView);
    try {
      const r = await api("GET", "/api/session", undefined, { timeout: 6000 });
      if (r.ok) return enterSession(r.data, "Welcome back — session resumed.");
      showLogin(r.status === 401 && r.data?.code && r.data.code !== "session_invalid" ? r.data.message : "");
    } catch {
      el.bootMessage.textContent = "Cannot reach the server. Check the Wi-Fi connection. Retrying…";
      setTimeout(boot, 3000);
    }
  }

  function showLogin(message) {
    stopHeartbeat();
    stopTradePoll();
    state.trade = null;
    state.session = null;
    show(el.loginView);
    el.loginError.textContent = message || "";
    el.loginButton.disabled = false;
    el.loginPin.value = "";
    const waiting = outbox.filter((e) => e.state !== "failed").length;
    el.loginPending.hidden = waiting === 0;
    el.loginPending.textContent = waiting ? `${waiting} unconfirmed entr${waiting === 1 ? "y is" : "ies are"} stored on this device and will be sent when the same operator logs in.` : "";
    (el.loginRoom.value ? (el.loginNumber.value ? el.loginPin : el.loginNumber) : el.loginRoom).focus();
  }

  async function login(ev) {
    ev.preventDefault();
    if (el.loginButton.disabled) return;
    el.loginError.textContent = "";
    el.loginButton.disabled = true;
    try {
      const r = await api("POST", "/api/auth/login", { roomCode: el.loginRoom.value.trim(), operatorNumber: el.loginNumber.value.trim(), pin: el.loginPin.value }, { auth: false });
      if (r.ok) return enterSession(r.data, "Logged in. Ready.");
      el.loginError.textContent = r.data?.message || `Login failed (${r.status}).`;
      el.loginPin.value = "";
      el.loginPin.focus();
    } catch {
      el.loginError.textContent = "Cannot reach the server. Check the Wi-Fi connection and try again.";
    } finally {
      el.loginButton.disabled = false;
    }
  }

  async function enterSession(session, message) {
    state.session = session;
    el.simBanner.hidden = !session.isSimulation;
    el.opName.textContent = session.operatorName;
    el.opNumber.textContent = session.operatorNumber;
    el.opRoom.textContent = `${session.roomCode} – ${session.roomName}`;
    setConnection("connected");
    show(el.entryView);
    el.qty.readOnly = false;
    el.qty.value = "";
    showStatus("idle", message);
    applyTrade(session.trade);
    renderOutbox();
    focusInput();
    startHeartbeat();
    await refreshSummary();
    processOutbox();
  }

  async function refreshSummary() {
    try {
      const r = await api("GET", "/api/me/summary");
      if (r.ok) {
        state.recent = r.data.recent;
        state.todayCount = r.data.todayCount;
        state.todayQty = r.data.todayQuantity;
        renderRecent();
      } else if (r.status === 401) sessionEnded(r.data);
    } catch { /* heartbeat will report */ }
  }

  function sessionEnded(data) {
    const waiting = unresolved().length;
    showLogin((data?.message || "Your session has ended. Please log in again.") + (waiting ? ` ${waiting} unconfirmed entr${waiting === 1 ? "y" : "ies"} will be sent after you log in.` : ""));
  }

  async function logout() {
    const waiting = unresolved().length;
    if (waiting && !confirm(`${waiting} entr${waiting === 1 ? "y has" : "ies have"} NOT been accepted by the server yet.\n\nThey stay on this device and are sent when you log in again here. Log out anyway?`)) return focusInput();
    try { await api("POST", "/api/auth/logout", {}); } catch { /* cookie is cleared server-side on next login anyway */ }
    showLogin("You are logged out.");
  }

  // ------------------------------------------------------------------ heartbeat / reconnection

  function startHeartbeat() {
    stopHeartbeat();
    const seconds = state.session?.policy?.heartbeatSeconds || 20;
    state.heartbeatTimer = setInterval(heartbeat, seconds * 1000);
  }
  function stopHeartbeat() {
    if (state.heartbeatTimer) clearInterval(state.heartbeatTimer);
    state.heartbeatTimer = null;
  }

  async function heartbeat() {
    if (!state.session) return;
    try {
      const r = await api("POST", "/api/session/heartbeat", {}, { timeout: 5000 });
      if (r.ok) {
        const wasLost = state.connection !== "connected";
        setConnection("connected");
        applyTrade(r.data.trade);
        if (wasLost) { await refreshSummary(); processOutbox(); }
      } else if (r.status === 401) sessionEnded(r.data);
      else if (r.status === 403 && r.data?.code === "csrf_failed") await reloadSession();
      else setConnection("reconnecting");
    } catch {
      setConnection("lost");
    }
  }

  async function reloadSession() {
    const r = await api("GET", "/api/session");
    if (r.ok) { state.session = r.data; applyTrade(r.data.trade); }
    else if (r.status === 401) sessionEnded(r.data);
    return r.ok;
  }

  window.addEventListener("online", () => { setConnection("reconnecting"); heartbeat(); processOutbox(); });
  window.addEventListener("offline", () => setConnection("lost"));
  document.addEventListener("visibilitychange", () => {
    if (document.visibilityState === "visible" && state.session) { heartbeat(); processOutbox(); focusInput(); }
  });

  // ------------------------------------------------------------------ submitting

  function submitCurrent() {
    if (!state.session || el.qty.readOnly) return;
    if (state.trade && !state.trade.running) {
      showStatus("invalid", "No trade is running. Wait until the administrator starts the trade.");
      return;
    }
    const text = el.qty.value.trim();
    const v = validate(text);
    if (!v.ok) {
      showStatus("invalid", v.msg);
      el.qty.select();
      return;
    }
    const limit = state.session.policy.allowOfflineBuffering ? state.session.policy.maxOfflineBuffer : 1;
    if (unresolved().length >= limit) {
      showStatus("awaiting", limit === 1
        ? "The previous entry is not confirmed yet. Wait for the connection — this value was NOT sent."
        : `${limit} entries are waiting for the server. Wait for the connection — this value was NOT sent.`);
      return;
    }

    const entry = { requestId: newRequestId(), quantity: v.value, operatorId: state.session.operatorId, capturedAt: Date.now(), state: "pending", attempts: 0 };
    outbox.push(entry);
    saveOutbox(); // persisted before any network activity
    state.currentRequestId = entry.requestId;
    el.qty.readOnly = true;
    showStatus("submitting", `Submitting ${entry.quantity}…`);
    renderOutbox();
    processOutbox();
  }

  function releaseInput(clear) {
    state.currentRequestId = null;
    el.qty.readOnly = false;
    if (clear) el.qty.value = "";
    focusInput();
  }

  /** Sends unconfirmed entries one at a time, oldest first (keeps this operator's own order). */
  async function processOutbox() {
    if (state.sending || !state.session) return;
    state.sending = true;
    try {
      while (state.session) {
        const entry = mine().find((e) => e.state === "pending" || e.state === "awaiting");
        if (!entry) break;
        entry.state = "sending";
        entry.attempts++;
        saveOutbox();
        renderOutbox();

        let r;
        try {
          r = await api("POST", "/api/submissions", { requestId: entry.requestId, quantity: String(entry.quantity) });
        } catch {
          // No answer: the server may or may not have committed it. Same request ID next time → no duplicate either way.
          entry.state = "awaiting";
          saveOutbox();
          setConnection("lost");
          noteAwaiting(entry, "Connection lost");
          scheduleRetry();
          break;
        }

        if (r.ok) {
          confirmEntry(entry, r.data);
          setConnection("connected");
          state.retryDelay = 1000;
          continue;
        }
        if (r.status === 401) {
          entry.state = "awaiting";
          saveOutbox();
          sessionEnded(r.data);
          break;
        }
        if (r.status === 403 && r.data?.code === "csrf_failed") {
          entry.state = "awaiting";
          saveOutbox();
          if (await reloadSession()) continue;
          break;
        }
        if (r.status === 409 && r.data?.code === "no_trade_running") {
          // Refused because no trade is running: discarded (not kept, not retried).
          outbox = outbox.filter((e) => e.requestId !== entry.requestId);
          saveOutbox();
          renderOutbox();
          if (entry.requestId === state.currentRequestId) releaseInput(true);
          showStatus("failed", `Not recorded: ${entry.quantity} — no trade is running.`);
          applyTrade({ running: false, name: null });
          continue;
        }
        if (r.status === 400 || r.status === 409 || r.status === 403) {
          // Definitive refusal: not stored, will not be retried automatically.
          entry.state = "failed";
          entry.error = r.data?.message || `Refused (${r.status})`;
          saveOutbox();
          renderOutbox();
          if (entry.requestId === state.currentRequestId) releaseInput(false);
          showStatus("failed", `Not recorded: ${entry.error}`);
          continue;
        }
        // 429 / 5xx: not committed (server says so) — retry with the same ID.
        entry.state = "awaiting";
        saveOutbox();
        setConnection("reconnecting");
        noteAwaiting(entry, r.data?.message || `Server unavailable (${r.status})`);
        scheduleRetry();
        break;
      }
    } finally {
      state.sending = false;
      renderOutbox();
    }
  }

  function noteAwaiting(entry, why) {
    if (state.currentRequestId && outbox.some((e) => e.requestId === state.currentRequestId)) {
      // The typed value now lives in the outbox list; free the input so the operator sees it is NOT confirmed.
      releaseInput(true);
    }
    showStatus("awaiting", `Awaiting confirmation — ${entry.quantity} is NOT yet accepted (${why}). Retrying automatically…`);
  }

  function confirmEntry(entry, receipt) {
    outbox = outbox.filter((e) => e.requestId !== entry.requestId);
    saveOutbox();
    if (!state.recent.some((r) => r.requestId === receipt.requestId)) {
      state.recent.unshift(receipt);
      state.recent.sort((a, b) => b.sequence - a.sequence);
      state.todayCount++;
      state.todayQty += receipt.quantity;
    }
    renderRecent();
    renderOutbox();
    if (entry.requestId === state.currentRequestId) releaseInput(true);
    else focusInput();
    showStatus("confirmed", `✓ Confirmed  #${receipt.sequence}  ·  quantity ${receipt.quantity}`);
    if (navigator.vibrate) try { navigator.vibrate(40); } catch { /* not allowed */ }
  }

  function scheduleRetry() {
    if (state.retryTimer) return;
    const delay = state.retryDelay;
    state.retryDelay = Math.min(state.retryDelay * 2, 15000);
    state.retryTimer = setTimeout(() => { state.retryTimer = null; processOutbox(); }, delay);
  }

  // ------------------------------------------------------------------ keyboard

  el.qty.addEventListener("keydown", (e) => {
    if (e.isComposing) return;
    const isEnter = e.key === "Enter" || e.code === "Enter" || e.code === "NumpadEnter" || e.keyCode === 13;
    if (isEnter) {
      e.preventDefault(); // never let Enter submit/reload the page by itself
      if (!e.repeat) submitCurrent(); // a held Enter key is ONE submission
      return;
    }
    // Numpad with NumLock off reports navigation keys (End, ArrowDown, …) but keeps code "NumpadN": type the digit.
    const m = /^Numpad([0-9])$/.exec(e.code || "");
    if (m && e.key !== m[1] && !e.ctrlKey && !e.altKey && !e.metaKey) {
      e.preventDefault();
      if (!el.qty.readOnly) el.qty.setRangeText(m[1], el.qty.selectionStart ?? el.qty.value.length, el.qty.selectionEnd ?? el.qty.value.length, "end");
      return;
    }
    if (e.key === "Escape") { e.preventDefault(); if (!el.qty.readOnly) el.qty.value = ""; }
  });

  // Implicit form submission (e.g. an on-screen keyboard "Send" key, or the Send button). Guarded against doubles.
  el.entryForm.addEventListener("submit", (e) => { e.preventDefault(); submitCurrent(); });
  el.loginForm.addEventListener("submit", login);
  el.logout.addEventListener("click", logout);
  el.hideKb.addEventListener("change", () => { localStorage.setItem(KB_KEY, el.hideKb.checked ? "1" : "0"); applyKeyboardPreference(); el.qty.blur(); focusInput(); });

  // Tapping empty space returns focus to the quantity field (never steals it from buttons/inputs/links).
  document.addEventListener("pointerup", (e) => {
    if (el.entryView.hidden) return;
    if (e.target.closest("button, input, a, label, select, textarea")) return;
    focusInput();
  });

  boot();
})();
