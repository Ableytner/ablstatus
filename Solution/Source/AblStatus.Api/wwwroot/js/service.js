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
    $("#stats").innerHTML = cards.map((c) =>
      `<div class="stat ${c.cls || ""}"${c.title ? ` title="${c.title}"` : ""}><div class="label">${esc(c.label)}</div><div class="value">${c.raw ? c.value : esc(c.value)}</div>${c.sub ? `<div class="delta">${esc(c.sub)}</div>` : ""}</div>`
    ).join("");
    return s;
  }

  // ---------- events ----------
  // The events panel above the charts: the newest `eventsShown` events
  // (newest first), refreshed on the same cadence as the cards/charts.
  // "Load next 50" fetches one row beyond the visible range, so the button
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
            <thead><tr><th>Event</th><th>Time</th><th class="num">Count</th></tr></thead>
            <tbody>${rows.map((e) => `
              <tr>
                <td>${esc(e.type)}</td>
                <td class="mono" title="${esc(ago(e.occurredAt))}">${esc(fmtEventTime(e.occurredAt))}</td>
                <td class="num mono">${e.counter}</td>
              </tr>`).join("")}
            </tbody>
          </table>`
        : '<div class="empty">no events</div>';
      box.innerHTML = `
        <section class="panel">
          <div class="panel-head">
            <h2>Events</h2>
            <span class="meta">newest first</span>
          </div>
          <div class="panel-body">
            ${table}
            ${hasMore ? `<div style="text-align:center;margin-top:14px"><button class="btn" id="events-more" type="button">Load next ${EVENTS_PAGE}</button></div>` : ""}
          </div>
        </section>`;
      const more = document.getElementById("events-more");
      if (more) more.addEventListener("click", () => {
        eventsShown += EVENTS_PAGE;
        loadEvents();
      });
    } catch (e) { /* ignore */ }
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
    await Promise.all(metrics.map((m, i) => loadChart(m.name, i)));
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
