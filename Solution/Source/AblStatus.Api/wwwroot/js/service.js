/* service.js — per-service detail page (metric-generic) */
(function () {
  "use strict";

  const API = "/api/v1";
  const id = location.pathname.split("/").filter(Boolean).pop();

  const STATUS_LABEL = { up: "Operational", degraded: "Degraded", down: "Down", unknown: "Unknown", deleted: "Deleted" };
  // Config from /api/v1/config (retention window); fetched once at init.
  // RANGES is built from it: the second range is always the full retention.
  let CONFIG = null;
  let RANGES = [];
  const PALETTE = ["#2f6fed", "#12c784", "#f5a623", "#e05297", "#8b5cf6", "#06b6d4"];
  const REFRESH_MS = 30000;
  let range = "24h";
  let svc = null;

  function $(s) { return document.querySelector(s); }
  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }
  function dot(st) { return `<span class="dot ${st}"></span>`; }
  function colorFor(i) { return PALETTE[i % PALETTE.length]; }
  // "7-day rolling" / "14-day rolling" from the configured retention window;
  // non-whole-day retentions fall back to the raw duration string.
  function rollingLabel() {
    const d = CONFIG.retentionDays;
    return Number.isInteger(d) ? `${d}-day rolling` : `${CONFIG.retention} rolling`;
  }
  function ago(t) {
    if (!t) return "";
    const s = Math.floor((Date.now() - new Date(t).getTime()) / 1000);
    if (s < 5) return "just now";
    if (s < 60) return s + "s ago";
    if (s < 3600) return Math.floor(s / 60) + "m ago";
    if (s < 86400) return Math.floor(s / 3600) + "h ago";
    return Math.floor(s / 86400) + "d ago";
  }

  async function loadSource() {
    const box = document.getElementById("source-banner");
    if (!box) return;
    try {
      const src = await (await fetch(API + "/source")).json();
      if (src && src.stale) {
        const last = src.lastSuccessAt ? ago(src.lastSuccessAt) : "never";
        box.innerHTML = `<div class="source-banner"><span class="notice-dot"></span><span>Data source unreachable — showing last cached data <small>(last updated ${esc(last)})</small></span></div>`;
      } else {
        box.innerHTML = "";
      }
    } catch (e) { /* ignore */ }
  }

  async function loadNotice() {
    const box = document.getElementById("notice");
    try {
      const n = await (await fetch(API + "/notice")).json();
      // Object = banner active, JSON null = none (see the /notice contract).
      box.innerHTML = n && n.message
        ? `<div class="notice" data-status="${n.status}"><span class="notice-dot"></span><span>${esc(n.message)}</span></div>`
        : "";
    } catch (e) { /* ignore */ }
  }

  async function loadService() {
    const res = await fetch(API + "/services/" + encodeURIComponent(id));
    if (!res.ok) {
      document.body.innerHTML = '<div class="wrap"><div class="empty">service not found</div><p style="text-align:center"><a href="/">back to overview</a></p></div>';
      return null;
    }
    const s = await res.json();
    svc = s;
    $("#svc-title").textContent = s.name;
    $("#svc-sub").textContent = [s.description, s.url].filter(Boolean).join(" · ");
    $("#overall").innerHTML = dot(s.status) + `<span id="overall-label"></span>`;
    $("#overall-label").textContent = STATUS_LABEL[s.status] || s.status;

    // One stat card per metric, plus status + uptime. Hidden metrics (the
    // byte actuals behind disk tooltips) are persisted but never rendered.
    const metricCards = (s.metrics || []).filter((m) => !m.hidden).map((m) => ({
      label: AblCharts.metricLabel(m),
      value: esc(AblCharts.fmtMetric(m)),
      raw: true,
      title: m.detail ? esc(m.detail) : "",
    }));
    const cards = [
      { label: "Status", value: STATUS_LABEL[s.status], cls: s.status, raw: true },
      ...metricCards,
    ];
    // gpu/k3s are single aggregate services with no uptime concept — no card.
    if (s.group !== "gpu" && s.group !== "k3s") {
      cards.push({ label: "Uptime", value: s.uptime != null ? s.uptime.toFixed(2) + "<small>%</small>" : "–", raw: true, sub: rollingLabel() });
    }
    // Log totals ride in the top card row; loadLogStats fills the values (the
    // cache keeps them across the periodic service refreshes).
    if (logsEnabled()) {
      cards.push(
        { label: "Total log lines", value: logStatCache ? logStatCache.total : "–", raw: true, id: "stat-log-total", sub: `last ${range}` },
        { label: "Logs rate", value: logStatCache ? logStatCache.rate : "–", raw: true, id: "stat-log-rate", sub: "latest 5m bucket" },
      );
    }
    $("#stats").innerHTML = cards.map((c) =>
      `<div class="stat ${c.cls || ""}"${c.id ? ` id="${c.id}"` : ""}${c.title ? ` title="${c.title}"` : ""}><div class="label">${esc(c.label)}</div><div class="value">${c.raw ? c.value : esc(c.value)}</div>${c.sub ? `<div class="delta">${esc(c.sub)}</div>` : ""}</div>`
    ).join("");
    return s;
  }

  // ---------- events ----------
  // The events panel above the charts: the newest `eventsShown` events
  // (newest first), refreshed on the same cadence as the cards/charts.
  // "Load next" fetches one row beyond the visible range, so the button
  // only shows when there are actually more events to load; `eventsShown`
  // survives refreshes (an expanded list stays expanded).
  const EVENTS_PAGE = 50;
  let eventsShown = 10;

  // Local "YYYY-MM-DD HH:MM" for the time column; the relative age rides
  // along as the tooltip.
  function fmtEventTime(t) {
    const d = new Date(t);
    const p = (n) => String(n).padStart(2, "0");
    return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`;
  }

  async function loadEvents() {
    const box = $("#events");
    if (!box) return;
    try {
      const res = await fetch(`${API}/services/${encodeURIComponent(id)}/events?limit=${eventsShown + 1}`);
      const data = await res.json();
      const events = data.events || [];
      const hasMore = events.length > eventsShown;
      const rows = events.slice(0, eventsShown);
      const table = rows.length
        ? `<table class="svc">
            <thead><tr><th>Event</th><th class="num">Time</th><th class="num">Count</th></tr></thead>
            <tbody>${rows.map((e) => `
              <tr>
                <td>${esc(e.type)}</td>
                <td class="num mono" title="${esc(ago(e.occurredAt))}">${esc(fmtEventTime(e.occurredAt))}</td>
                <td class="num mono">${e.counter}</td>
              </tr>`).join("")}
            </tbody>
          </table>`
        : '<div class="empty compact">no events</div>';
      box.innerHTML = `
        <section class="panel">
          <div class="panel-body">
            ${table}
            ${hasMore ? `<div style="text-align:center;margin-top:14px"><button class="btn" id="events-more" type="button">Load next</button></div>` : ""}
          </div>
        </section>`;
      const more = document.getElementById("events-more");
      if (more) more.addEventListener("click", () => {
        eventsShown += EVENTS_PAGE;
        loadEvents();
      });
    } catch (e) { /* ignore */ }
  }

  // ---------- logs (Loki) ----------
  // Bottom-of-page Loki panel: a frequency chart and a live log stream
  // (newest at the bottom, opened at the newest line). The total-lines and
  // rate cards live in the top stats row instead. Rendered only when Loki is
  // configured and the service type has logs (docker containers, k8s
  // workloads, hosts). Logs are kept as one list per container — the first
  // page of each is fetched in parallel on load — so the selector switches
  // containers without re-fetching and the "all" view is just their merge.
  // Paging is user-driven: a sentinel at the top of the loaded range loads
  // the next older page (per container) when it scrolls into view. The search
  // runs in Loki and keeps its own mixed results list; the tail streams live
  // lines over SSE and merges them into the per-container lists.
  const LOG_PAGE = 50;
  // Per-container log state: { key, lines (newest-first), cursor (ts of the
  // oldest loaded line), hasMore }. Key "" is the fallback single mixed
  // stream for services whose streams carry no container_name label.
  const logStreams = new Map();
  // Search results: one mixed Loki-filtered list with its own cursor, kept
  // separate from logStreams so clearing the search re-renders the
  // per-container lists without re-fetching.
  let logSearchLines = [];
  let logSearchCursor = null;
  let logSearchHasMore = false;
  let logSearchInvalid = false; // last search was rejected by Loki (400)
  let logStreamsFailed = false; // first page of every stream failed to load
  let logLoading = false;  // in-flight guard for scroll-triggered pages
  let logSentinel = null;  // top-of-range marker observed for infinite scroll
  let logObserver = null;  // IntersectionObserver watching the sentinel
  let logTail = null;      // EventSource
  let logStatCache = null; // rendered total/rate card values, kept across refreshes
  let logQuery = "";       // active search term
  let logRegex = false;    // regex mode: Loki `|~` (RE2) instead of `|=`
  let logCi = false;       // case-insensitive mode: Loki `(?i)` regex flag
  let logContainer = "";   // container filter (client-side): "" = all containers
  let logGeneration = 0;   // bumped on each search; stale in-flight pages are dropped
  let logSearchTimer = null; // debounce: auto-search runs 1s after typing stops

  const ANSI_RE = /\x1b\[[0-9;]*[A-Za-z]/g;
  function stripAnsi(s) { return s.replace(ANSI_RE, ""); }

  function logsEnabled() {
    return !!(CONFIG && CONFIG.loki && svc && ["containers", "kubernetes", "hosts"].includes(svc.group));
  }

  function buildLogsPanel() {
    $("#logs").innerHTML = `
      <section class="panel">
        <div class="panel-head">
          <h2>Log frequency</h2>
          <span class="meta range-meta">last ${range}</span>
        </div>
        <div class="panel-body">
          <div id="log-chart" style="height:160px"></div>
        </div>
      </section>
      <section class="panel">
        <div class="panel-head logs-head">
          <h2>Logs</h2>
          <form id="log-search" class="log-search">
            <input id="log-search-input" type="search" placeholder="Search logs" aria-label="Search logs" autocomplete="off">
            <span class="log-search-tools">
              <button id="log-search-rx" class="icon-btn toggle" type="button" title="Regular expression (RE2)" aria-label="Regular expression search" aria-pressed="false">.*</button>
              <button id="log-search-ci" class="icon-btn toggle" type="button" title="Case-insensitive" aria-label="Case-insensitive search" aria-pressed="false">Aa</button>
              <button id="log-search-go" class="icon-btn" type="button" title="Search (same as Enter)" aria-label="Search">
                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" aria-hidden="true"><circle cx="11" cy="11" r="7"/><line x1="16.5" y1="16.5" x2="21" y2="21"/></svg>
              </button>
              <button id="log-search-info" class="icon-btn" type="button" title="Search help" aria-label="Search help" aria-expanded="false">
                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" aria-hidden="true"><circle cx="12" cy="12" r="9"/><line x1="12" y1="11" x2="12" y2="16"/><line x1="12" y1="7.5" x2="12" y2="7.5"/></svg>
              </button>
              <div id="log-search-pop" class="log-search-pop" hidden>
                <p>By default, lines <b>containing the term</b> are shown — a literal, case-sensitive substring match.</p>
                <p><b>.*</b> searches with a regular expression (RE2).</p>
                <p><b>Aa</b> ignores case.</p>
                <p>In regex mode, <code>. * + ? ( ) [ ] { } | \\ ^ $</code> are special — prefix one with <code>\\</code> to match it literally.</p>
              </div>
            </span>
          </form>
          <div class="log-pick">
            <select id="log-container" aria-label="Container filter">
              <option value="">all</option>
            </select>
          </div>
        </div>
        <div class="panel-body">
          <div id="log-list" class="log-list"></div>
        </div>
      </section>`;
    const searchInput = $("#log-search-input");
    $("#log-search").addEventListener("submit", (e) => {
      e.preventDefault();
      clearTimeout(logSearchTimer);
      applyLogSearch();
    });
    $("#log-search-go").addEventListener("click", () => {
      clearTimeout(logSearchTimer);
      applyLogSearch();
    });
    // Auto-search: runs once typing has been idle for 1s (a no-op when the
    // term is unchanged, so Enter/the button stay the immediate path).
    searchInput.addEventListener("input", () => {
      clearTimeout(logSearchTimer);
      logSearchTimer = setTimeout(applyLogSearch, 1000);
    });
    // Mode toggles re-run the search immediately.
    const rxBtn = $("#log-search-rx");
    const ciBtn = $("#log-search-ci");
    rxBtn.addEventListener("click", () => {
      logRegex = !logRegex;
      rxBtn.setAttribute("aria-pressed", String(logRegex));
      clearTimeout(logSearchTimer);
      applyLogSearch(true);
    });
    ciBtn.addEventListener("click", () => {
      logCi = !logCi;
      ciBtn.setAttribute("aria-pressed", String(logCi));
      clearTimeout(logSearchTimer);
      applyLogSearch(true);
    });
    const infoBtn = $("#log-search-info");
    const infoPop = $("#log-search-pop");
    infoBtn.addEventListener("click", (e) => {
      e.stopPropagation();
      infoPop.hidden = !infoPop.hidden;
      infoBtn.setAttribute("aria-expanded", String(!infoPop.hidden));
    });
    document.addEventListener("click", (e) => {
      if (!infoPop.hidden && !infoPop.contains(e.target)) {
        infoPop.hidden = true;
        infoBtn.setAttribute("aria-expanded", "false");
      }
    });
    // Container filter: client-side — re-renders from the per-container
    // lists. No re-fetch; the tail keeps running and keeps every container's
    // list fresh.
    const containerPick = $("#log-container");
    containerPick.addEventListener("change", () => {
      if (containerPick.value === logContainer) return;
      logContainer = containerPick.value;
      renderLogList("bottom");
    });
  }

  // Fills the container selector with the distinct container_name values the
  // service's streams carry ("all" stays the default), then fetches the first
  // page of every stream in parallel. Services whose streams carry no
  // container_name label (host journals) fall back to a single mixed stream
  // keyed "".
  async function loadLogStreams() {
    const pick = $("#log-container");
    let names = [];
    try {
      const res = await fetch(`${API}/services/${encodeURIComponent(id)}/logs/containers`);
      if (res.ok) names = (await res.json()).containers || [];
    } catch (e) { /* selector stays "all" */ }
    for (const name of names) {
      const opt = document.createElement("option");
      opt.value = name;
      opt.textContent = name;
      pick.appendChild(opt);
    }
    const keys = names.length ? names : [""];
    const ok = await Promise.all(keys.map((key) => loadLogPage(key, null)));
    logStreamsFailed = ok.every((r) => !r);
    renderLogList("bottom");
  }

  // Fetches one page of a stream's logs (newest-first, up to LOG_PAGE) and
  // merges it below the stream's cursor. Key "" sends no container param.
  // Returns whether the fetch succeeded.
  async function loadLogPage(key, cursor) {
    const qs = new URLSearchParams({ limit: String(LOG_PAGE) });
    if (key) qs.set("container", key);
    if (cursor != null) qs.set("before", String(cursor));
    try {
      const res = await fetch(`${API}/services/${encodeURIComponent(id)}/logs?${qs}`);
      if (!res.ok) return false;
      const data = await res.json();
      const lines = (data.lines || []).filter((l) => cursor == null || l.ts < cursor);
      let stream = logStreams.get(key);
      if (!stream) { stream = { key, lines: [], cursor: null, hasMore: false }; logStreams.set(key, stream); }
      stream.hasMore = !!data.hasMore && lines.length > 0;
      if (lines.length) {
        stream.lines = stream.lines.concat(lines);
        stream.cursor = lines[lines.length - 1].ts;
      }
      return true;
    } catch (e) {
      return false;
    }
  }

  function logLineHtml(l) {
    const d = new Date(l.ts);
    const p = (n) => String(n).padStart(2, "0");
    const time = `${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
    const full = fmtEventTime(l.ts) + ":" + p(d.getSeconds());
    return `<div class="log-line lvl-${esc(l.level)}">` +
      `<span class="log-time" title="${esc(full)}">${time}</span>` +
      `<span class="log-msg">${esc(stripAnsi(l.line))}</span></div>`;
  }

  // The lines the list shows: the search results (mixed, with the container
  // selector applied client-side) when a search is active, else the
  // per-container lists — merged and newest-first for "all", or a single
  // container's list.
  function activeLogLines() {
    if (logQuery) {
      return logContainer
        ? logSearchLines.filter((l) => l.container === logContainer)
        : logSearchLines;
    }
    if (logContainer) return logStreams.get(logContainer)?.lines || [];
    const all = [];
    for (const s of logStreams.values()) all.push(...s.lines);
    return all.sort((a, b) => b.ts - a.ts);
  }

  // Whether the active view can page further.
  function activeHasMore() {
    if (logQuery) return logSearchHasMore;
    if (logContainer) return !!logStreams.get(logContainer)?.hasMore;
    for (const s of logStreams.values()) if (s.hasMore) return true;
    return false;
  }

  // Re-renders the log list from the active view. `anchor` "bottom" opens at
  // the newest line (initial load, container switches, searches); otherwise
  // the viewport stays on the same content while older lines are inserted
  // above it. A sentinel marks the top of the loaded range, and a view that
  // doesn't fill the list keeps loading older pages.
  function renderLogList(anchor) {
    const list = $("#log-list");
    if (!list) return;
    const lines = activeLogLines();
    logObserver?.disconnect();
    logObserver = null;
    logSentinel = null;
    const prevHeight = list.scrollHeight;
    const prevTop = list.scrollTop;
    list.innerHTML = lines.length
      ? lines.slice().reverse().map(logLineHtml).join("") // oldest at the top
      : `<div class="empty compact">${emptyLogState()}</div>`;
    if (lines.length) {
      list.insertAdjacentHTML("afterbegin", '<div id="log-sentinel" aria-hidden="true"></div>');
      observeLogSentinel();
    }
    if (anchor === "bottom") list.scrollTop = list.scrollHeight;
    else list.scrollTop = prevTop + (list.scrollHeight - prevHeight);
    fillVisibleLogs(anchor);
  }

  function emptyLogState() {
    if (logQuery) return logSearchInvalid ? "invalid search" : "no logs";
    return logStreamsFailed ? "logs unavailable" : "no logs";
  }

  // Watches the sentinel (rooted at the scrollable list): when it scrolls
  // into view — within a 100px runway above the loaded range — the next
  // older page loads. No-op without IntersectionObserver support.
  function observeLogSentinel() {
    const list = $("#log-list");
    logSentinel = document.getElementById("log-sentinel");
    if (!logSentinel || logObserver || !window.IntersectionObserver) return;
    logObserver = new IntersectionObserver(
      (entries) => { if (entries.some((e) => e.isIntersecting)) loadOlderLogs(); },
      { root: list, rootMargin: "100px" },
    );
    logObserver.observe(logSentinel);
  }

  // After a render, loads older pages while the sentinel sits in the list
  // viewport and data remains, so a short view fills without waiting for a
  // scroll (IntersectionObserver only fires on intersection changes). The
  // anchor keeps the fill consistent with what triggered it.
  function fillVisibleLogs(anchor) {
    const list = $("#log-list");
    if (!list || !logSentinel || logLoading || !activeHasMore()) return;
    const sr = logSentinel.getBoundingClientRect();
    const lr = list.getBoundingClientRect();
    if (sr.bottom > lr.top - 100 && sr.top < lr.bottom + 100) loadOlderLogs(anchor);
  }

  // Loads the next older page for the active view: one request for the
  // filtered container (or the mixed search results), or one per stream that
  // still has data for "all" — each stream pages with its own cursor, so the
  // lists stay gap-free. `anchor` is passed to renderLogList ("preserve" for
  // scroll-triggered pages, "bottom" for the fill loop).
  async function loadOlderLogs(anchor = "preserve") {
    if (logLoading || !activeHasMore()) return;
    logLoading = true;
    try {
      if (logQuery) {
        const gen = logGeneration;
        await loadSearchPage(gen);
        if (gen !== logGeneration) return; // superseded by a newer search
      } else {
        const streams = logContainer
          ? [logStreams.get(logContainer)].filter((s) => s?.hasMore)
          : [...logStreams.values()].filter((s) => s.hasMore);
        if (!streams.length) return;
        await Promise.all(streams.map((s) => loadLogPage(s.key, s.cursor)));
      }
      renderLogList(anchor);
    } finally {
      logLoading = false;
      fillVisibleLogs(anchor); // the render's own fill check was guarded by logLoading
    }
  }

  // Query params shared by the logs and tail endpoints: the term plus the
  // active modes (regex, case-insensitive). The container filter stays
  // client-side and never reaches the backend.
  function logSearchQuery() {
    const p = new URLSearchParams();
    if (logQuery) {
      p.set("q", logQuery);
      if (logRegex) p.set("regex", "true");
      if (logCi) p.set("ci", "true");
    }
    return p.toString();
  }

  // Runs the current search: resets the search view, fetches its first mixed
  // (Loki-filtered) page and re-renders. Clearing the search drops the search
  // view and re-renders the per-container lists — no re-fetch. Pages already
  // in flight are dropped via the generation counter.
  async function startLogSearch() {
    const gen = ++logGeneration;
    logSearchLines = [];
    logSearchCursor = null;
    logSearchHasMore = false;
    logSearchInvalid = false;
    logTail?.close();
    logTail = null;
    const list = $("#log-list");
    if (list && logQuery) list.innerHTML = '<div class="empty compact">searching…</div>';
    if (logQuery) {
      await loadSearchPage(gen);
      if (gen !== logGeneration) return; // superseded by a newer search
    }
    renderLogList("bottom");
    startLogTail();
  }

  // Fetches one page of the mixed search results (newest-first) and merges
  // them below the search cursor. A Loki 400 (e.g. an invalid regex) flags
  // the view; anything else keeps the current results.
  async function loadSearchPage(gen) {
    const p = new URLSearchParams(logSearchQuery());
    p.set("limit", String(LOG_PAGE));
    if (logSearchCursor != null) p.set("before", String(logSearchCursor));
    try {
      const res = await fetch(`${API}/services/${encodeURIComponent(id)}/logs?${p}`);
      if (!res.ok) {
        if (gen !== logGeneration) return;
        logSearchInvalid = res.status === 400;
        return;
      }
      const data = await res.json();
      if (gen !== logGeneration) return; // superseded by a newer search
      // The cursor timestamp is inclusive on the Loki side: drop the lines
      // at/above it so the page boundary doesn't repeat.
      const lines = (data.lines || []).filter((l) => logSearchCursor == null || l.ts < logSearchCursor);
      logSearchHasMore = !!data.hasMore && lines.length > 0;
      if (lines.length) {
        logSearchLines = logSearchLines.concat(lines);
        logSearchCursor = lines[lines.length - 1].ts;
      }
    } catch (e) { /* keep the current results */ }
  }

  // Re-runs the search against the current term and modes. Loki does the
  // filtering; the chart and the total/rate cards stay service-level and
  // ignore the search. `force` re-runs even with an unchanged term (mode
  // toggles); an empty term with no active search is still a no-op.
  function applyLogSearch(force) {
    const q = ($("#log-search-input")?.value || "").trim();
    if (!force && q === logQuery) return;
    if (force && q === "" && logQuery === "") return;
    logQuery = q;
    startLogSearch();
  }

  function startLogTail() {
    logTail?.close();
    const qs = logSearchQuery();
    logTail = new EventSource(`${API}/services/${encodeURIComponent(id)}/logs/tail${qs ? "?" + qs : ""}`);
    // EventSource reconnects on its own; the backend retries the Loki
    // WebSocket too, so no connection indicator is shown.
    logTail.onmessage = (ev) => {
      try {
        const data = JSON.parse(ev.data);
        const list = $("#log-list");
        const nearBottom = list ? list.scrollHeight - list.scrollTop - list.clientHeight < 40 : false;
        const frame = [];
        for (const s of data.streams || []) {
          const container = s.stream?.container_name || "";
          const level = s.stream?.detected_level || "unknown";
          for (const [ts, line] of s.values || []) {
            frame.push({ ts: Number(ts) / 1e6, line, container, level });
          }
        }
        // The tail replays a lookback window on connect: keep only lines
        // newer than what the target list already holds, oldest first.
        frame.sort((a, b) => a.ts - b.ts);
        let appended = false;
        for (const l of frame) {
          if (logQuery) {
            if (l.ts <= (logSearchLines.length ? logSearchLines[0].ts : 0)) continue;
            logSearchLines.unshift(l);
          } else {
            let stream = logStreams.get(l.container);
            if (!stream) { stream = { key: l.container, lines: [], cursor: null, hasMore: false }; logStreams.set(stream.key, stream); }
            if (l.ts <= (stream.lines.length ? stream.lines[0].ts : 0)) continue;
            stream.lines.unshift(l);
          }
          // Only lines the current view includes are rendered; the rest stay
          // in their stream's list until the selector switches to them.
          if (!logContainer || l.container === logContainer) {
            list?.querySelector(".empty")?.remove();
            list?.insertAdjacentHTML("beforeend", logLineHtml(l));
            appended = true;
          }
        }
        if (appended && list && nearBottom) list.scrollTop = list.scrollHeight;
      } catch (e) { /* ignore malformed frame */ }
    };
  }

  async function loadLogStats() {
    const box = $("#log-chart");
    if (!box) return;
    try {
      const res = await fetch(`${API}/services/${encodeURIComponent(id)}/logs/stats?since=${range}&step=5m`);
      if (!res.ok) throw new Error();
      const data = await res.json();
      const points = (data.points || []).map((p) => ({ t: p.t, v: p.v }));
      const total = data.total || 0;
      // Current rate: the latest 5m bucket averaged per minute.
      const last = points.length ? points[points.length - 1].v : 0;
      const rate = last / 5;
      const totalText = Math.round(total).toLocaleString("en-US");
      const rateText = `${rate >= 100 ? Math.round(rate).toLocaleString("en-US") : rate.toFixed(1)}<small>/min</small>`;
      logStatCache = { total: totalText, rate: rateText };
      const totalCard = document.getElementById("stat-log-total");
      if (totalCard) {
        totalCard.querySelector(".value").innerHTML = totalText;
        totalCard.querySelector(".delta").textContent = `last ${range}`;
      }
      const rateCard = document.getElementById("stat-log-rate");
      if (rateCard) rateCard.querySelector(".value").innerHTML = rateText;
      window.AblCharts.areaChart(box, points, { height: 160, unit: "lines", color: "#06b6d4", id: "grad-logs" });
    } catch (e) {
      box.innerHTML = '<div class="empty compact">logs unavailable</div>';
    }
  }

  // Build one chart panel per metric. Called once; the range picker only
  // re-fetches data into these boxes, it does not rebuild the layout.
  // Card-only metrics (e.g. a fixed retention-window aggregate) get a stat
  // card but no chart panel.
  function visibleMetrics() {
    return (svc.metrics || []).filter((m) => !m.hidden && !m.cardOnly);
  }

  function buildChartPanels() {
    const host = $("#charts");
    const metrics = visibleMetrics();
    if (!metrics.length) {
      host.innerHTML = '<section class="panel"><div class="panel-body"><div class="empty">no metrics</div></div></section>';
      return;
    }
    host.innerHTML = metrics.map((m, i) => `
      <section class="panel">
        <div class="panel-head">
          <h2>${esc(AblCharts.metricLabel(m))}</h2>
          <span class="meta range-meta">last ${range}</span>
        </div>
        <div class="panel-body">
          <div id="chart-${esc(m.name)}" style="height:200px"></div>
          <div class="legend" id="legend-${esc(m.name)}" style="margin-top:10px"></div>
        </div>
      </section>`).join("");
  }

  async function loadChart(name, i) {
    // getElementById, not querySelector: metric names may contain ":" and "/"
    // (per-disk metrics, e.g. "disk:/mnt/media"), which are illegal in a CSS
    // id selector.
    const box = document.getElementById("chart-" + name);
    if (!box) return;
    try {
      // Charts fetch extra "tip" series shown on hover (the real values behind
      // the plotted percentage):
      //  - disk charts: the byte actuals (used / total)
      //  - host cpu/ram: the real cores / GiB
      const b = name.startsWith("disk") ? name.slice(4) : null;
      const keys = [id + ":" + name];
      const tipSpec = [];
      if (b !== null) {
        keys.push(id + ":diskUsed" + b, id + ":diskTotal" + b);
        tipSpec.push(
          { key: keys[1], fmt: (v) => AblCharts.fmtBytes(v) },
          { key: keys[2], fmt: (v) => AblCharts.fmtBytes(v) },
        );
      } else if (svc.group === "hosts" && (name === "cpu" || name === "ram")) {
        const tipKey = "system:" + (name === "cpu" ? "cpuByHost" : "ramByHost") + ":" + id;
        keys.push(tipKey);
        tipSpec.push({
          key: tipKey,
          fmt: name === "cpu"
            ? (v) => v.toFixed(2) + " cores"
            : (v) => (v / 2 ** 30).toFixed(1) + " GiB",
        });
        // RAM: also show the upper bound (total RAM) on hover, as "used / total".
        if (name === "ram") {
          const totalKey = "system:ramTotalByHost:" + id;
          keys.push(totalKey);
          tipSpec.push({ key: totalKey, fmt: (v) => (v / 2 ** 30).toFixed(1) + " GiB" });
        }
      }
      const res = await fetch(`${API}/series?series=${encodeURIComponent(keys.join(","))}&since=${range}&step=5m`);
      const data = await res.json();
      const byName = {};
      for (const s of (data.series || [])) byName[s.name] = (s.points || []).map((p) => ({ t: new Date(p.t).getTime(), v: p.v }));
      const points = byName[keys[0]] || [];
      const tip = tipSpec.length
        ? tipSpec.map((t) => ({ points: byName[t.key] || [], fmt: t.fmt }))
        : undefined;
      const metric = svc.metrics.find((m) => m.name === name);
      window.AblCharts.areaChart(box, points, { height: 200, unit: AblCharts.metricUnit(metric), color: colorFor(i), id: "grad-" + name, tip, yMax: metric && metric.format === "pct" ? 100 : undefined });
      const legend = document.getElementById("legend-" + name);
      if (legend && points.length) {
        // now/avg/peak over the known (non-null) values only; "now" is the
        // last known value (the line breaks across down periods, so the last
        // point may be null while the service is down).
        const solid = points.filter((p) => p.v != null);
        if (solid.length) {
          const now = solid[solid.length - 1].v;
          const avg = solid.reduce((a, b) => a + b.v, 0) / solid.length;
          const max = solid.reduce((a, b) => Math.max(a, b.v), 0);
          const label = AblCharts.metricLabel(metric);
          legend.innerHTML = `
            <span class="item"><span class="swatch" style="background:${colorFor(i)}"></span>${esc(label)}</span>
            <span class="item">now <b class="mono">${AblCharts.fmtNum(now)}</b></span>
            <span class="item">avg <b class="mono">${AblCharts.fmtNum(avg)}</b></span>
            <span class="item">peak <b class="mono">${AblCharts.fmtNum(max)}</b></span>`;
        }
      }
    } catch (e) {
      box.innerHTML = '<div class="empty">no data</div>';
    }
  }

  async function renderCharts() {
    const metrics = visibleMetrics();
    await Promise.all([
      ...metrics.map((m, i) => loadChart(m.name, i)),
      loadLogStats(),
    ]);
    // Reflect the active range in every panel header.
    document.querySelectorAll(".range-meta").forEach((el) => { el.textContent = "last " + range; });
  }

  function addRangePicker() {
    const pick = $("#range-pick");
    if (!pick) return;
    pick.innerHTML = RANGES.map((r) =>
      `<button class="btn ${r.key === range ? "primary" : ""}" data-range="${r.key}" style="padding:5px 12px;font-size:12.5px;margin-left:6px">${r.label}</button>`
    ).join("");
    pick.querySelectorAll("button").forEach((b) => b.addEventListener("click", () => {
      range = b.dataset.range;
      pick.querySelectorAll("button").forEach((x) => x.classList.toggle("primary", x === b));
      renderCharts();
    }));
  }

  async function init() {
    // Hard dependency, no fallback: the range buttons and the uptime label are
    // derived from this, so a failure must abort init (blank page) rather
    // than silently render wrong windows.
    CONFIG = await fetch(API + "/config").then((r) => r.json());
    // The second range is the full retention window; drop it when it equals
    // the 24h range (retention configured to exactly 24h).
    RANGES = [{ key: "24h", label: "24h", since: "24h" }];
    if (CONFIG.retention !== "24h") {
      RANGES.push({ key: CONFIG.retention, label: CONFIG.retention, since: CONFIG.retention });
    }
    await loadNotice();
    await loadSource();
    const s = await loadService();
    if (s) {
      buildChartPanels();
      addRangePicker();
      await renderCharts();
      await loadEvents();
      if (logsEnabled()) {
        buildLogsPanel();
        await Promise.all([loadLogStreams(), loadLogStats()]);
        startLogTail();
      }
      // Keep the page live: re-fetch the service, its charts, the events and
      // the banners on the same cadence the collector ticks (30s).
      setInterval(async () => {
        await loadSource();
        const cur = await loadService();
        if (cur) await renderCharts();
        await loadEvents();
      }, REFRESH_MS);
      setInterval(loadNotice, 60000);
    }
  }
  document.addEventListener("DOMContentLoaded", init);
})();
