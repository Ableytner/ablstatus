/* app.js — Overview page */
(function () {
  "use strict";

  const API = "/api/v1";
  const REFRESH_MS = 30000;
  const TOKENS_SERVICE = "llama-server";

  const STATUS_LABEL = {
    up: "Operational",
    degraded: "Degraded",
    down: "Outage",
    unknown: "Unknown",
    deleted: "Deleted",
  };
  const STATUS_WORD = { up: "Operational", degraded: "Degraded", down: "Down", unknown: "Unknown", deleted: "Deleted" };
  const PALETTE = ["#2f6fed", "#12c784", "#f5a623", "#e05297", "#8b5cf6", "#06b6d4", "#ef4444", "#84cc16", "#f97316", "#0ea5e9"];

  // Value formatters for the cluster charts: `fmt` (tooltip/legend, with unit)
  // and `axis` (compact label). RAM: the cluster series is stored in GiB
  // (FMT.gib); per-service / per-host overlays are bytes, converted here (FMT.gibB).
  const GiB = 2 ** 30;
  const FMT = {
    pct:   { fmt: (v) => v.toFixed(1) + "%",            axis: (v) => AblCharts.fmtAxis(v) },
    cores: { fmt: (v) => v.toFixed(2) + " cores",       axis: (v) => AblCharts.fmtAxis(v) },
    gib:   { fmt: (v) => v.toFixed(1) + " GiB",         axis: (v) => AblCharts.fmtAxis(v) },
    gibB:  { fmt: (v) => (v / GiB).toFixed(1) + " GiB", axis: (v) => AblCharts.fmtAxis(v / GiB) },
  };

  // Config from /api/v1/config (retention window); fetched once at init.
  // RANGES is built from it: the second range is always the full retention.
  let CONFIG = null;
  let RANGES = [];
  let lastUpdatedAt = null;
  let range = "24h";
  // Latest snapshot; range-picker clicks re-render the charts from it.
  let lastOverview = null;
  let lastServices = [];
  // Per-group column sort state. key = group id; value = { col, dir }
  // where dir is 1 (asc), -1 (desc) or 0 (default order).
  const sortState = {};

  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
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

  function dot(status, pulse) {
    return `<span class="dot ${status}${pulse ? " pulse" : ""}"></span>`;
  }

  // "7-day rolling" / "14-day rolling" from the configured retention window;
  // non-whole-day retentions fall back to the raw duration string.
  function rollingLabel() {
    const d = CONFIG.retentionDays;
    return Number.isInteger(d) ? `${d}-day rolling` : `${CONFIG.retention} rolling`;
  }

  // Recompute the "updated Xs ago" labels from the last snapshot's updatedAt;
  // called on a 1s timer so the counters keep advancing between 30s polls.
  function tickUpdated() {
    if (!lastUpdatedAt) return;
    const upd = ago(lastUpdatedAt);
    const top = document.getElementById("updated");
    const foot = document.getElementById("foot-updated");
    if (top) top.textContent = "updated " + upd;
    if (foot) foot.textContent = "updated " + upd;
  }

  // ---------- notice ----------
  async function loadNotice() {
    const box = document.getElementById("notice");
    try {
      const res = await fetch(API + "/notice");
      const n = await res.json();
      // JSON null body = no banner; otherwise the notice object is present.
      if (n && n.message) {
        box.innerHTML = `<div class="notice" data-status="${n.status}">
            <span class="notice-dot"></span>
            <span>${esc(n.message)}</span>
            <small>${esc(STATUS_WORD[n.status] || "")}</small>
          </div>`;
      } else {
        box.innerHTML = "";
      }
    } catch (e) { /* ignore */ }
  }

  // ---------- data-source banner ----------
  // Shown when the collector can no longer reach its data source: the page
  // keeps showing the last good (cached) snapshot.
  function renderSource(src) {
    const box = document.getElementById("source-banner");
    if (box && src && src.stale) {
      const last = src.lastSuccessAt ? ago(src.lastSuccessAt) : "never";
      box.innerHTML = `<div class="source-banner">
          <span class="notice-dot"></span>
          <span>Data source unreachable — showing last cached data <small>(last updated ${esc(last)})</small></span>
        </div>`;
    } else if (box) {
      box.innerHTML = "";
    }
    const fs = document.getElementById("foot-source");
    if (fs && src) fs.textContent = "data source: " + (src.collector || "unknown");
  }

  // ---------- overall ----------
  function renderOverall(ov) {
    const box = document.getElementById("overall");
    const st = ov.overallStatus;
    box.innerHTML = dot(st, st === "up") + `<span id="overall-label"></span>`;
    // Re-query after the innerHTML above: the span captured beforehand is
    // detached once the box is re-rendered.
    document.getElementById("overall-label").textContent = STATUS_LABEL[st] || st;
  }

  // ---------- stat cards ----------
  function renderStats(ov) {
    // Hidden metrics (per-host tooltip actuals) are persisted for the charts
    // but must not become stat cards.
    const sysCards = (ov.systemMetrics || []).filter((m) => !m.hidden).map((m) => ({
      label: AblCharts.metricLabel(m),
      value: m.name === "cpuCores"
        // The unit already shows in the card's sub-line; drop the redundant
        // " cores" suffix from the value.
        ? AblCharts.fmtMetric(m).replace(/\s*cores$/, "")
        : AblCharts.fmtMetric(m),
      cls: "",
      sub: m.unit || m.format || "",
      raw: true,
      href: m.name === "tokens" ? "/service/" + esc(TOKENS_SERVICE)
          : m.name === "gpuUtil" ? "/service/gpu" : null,
    }));
    const cards = [
      { label: "Operational", value: ov.up, cls: "up", sub: "services up" },
      { label: "Degraded", value: ov.degraded, cls: "degraded", sub: "reduced performance" },
      { label: "Down", value: ov.down, cls: "down", sub: "unavailable" },
      { label: "Avg uptime", value: ov.avgUptime != null ? ov.avgUptime.toFixed(2) + "<small>%</small>" : "–", cls: "", sub: rollingLabel(), raw: true },
      ...sysCards,
      { label: "Services", value: ov.totalServices, cls: "", sub: ov.unknown ? ov.unknown + " unknown" : "monitored", raw: true },
    ];
    document.getElementById("stats").innerHTML = cards.map((c) => {
      const tag = c.href ? "a" : "div";
      const attrs = c.href ? ` href="${c.href}"` : "";
      return `
      <${tag} class="stat ${c.cls}"${attrs}>
        <div class="label">${esc(c.label)}</div>
        <div class="value">${c.raw ? c.value : esc(c.value)}</div>
        <div class="delta">${esc(c.sub)}</div>
      </${tag}>`;
    }).join("");
  }

  // ---------- groups ----------
  // Groups whose overview table shows only a fixed set of columns.
  const GROUP_COLUMNS = {
    hosts: ["cpu", "ram", "disk"],
    kubernetes: ["replicas", "cpu", "ram", "restarts"],
    containers: ["cpu", "ram", "restarts"],
    gpu: ["util", "vram", "temp", "power"],
    k3s: ["nodes", "pods"],
  };

  function groupColumns(g) {
    const allowed = GROUP_COLUMNS[g.id];
    const seen = [];
    for (const s of g.services) {
      for (const m of s.metrics || []) {
        if (allowed && !allowed.includes(m.name)) continue;
        if (!seen.some((x) => x.name === m.name)) seen.push(m);
      }
    }
    return seen;
  }

  // ---------- column sorting ----------
  // Groups whose tables support click-to-sort columns.
  const SORTABLE_GROUPS = { kubernetes: 1, containers: 1 };
  // Groups whose single aggregate service has no uptime concept (no healthcheck
  // probe) — the uptime column is hidden for them.
  const NO_UPTIME_GROUPS = { gpu: 1, k3s: 1 };

  function metricVal(s, name) {
    const m = (s.metrics || []).find((x) => x.name === name);
    return m && m.value != null && isFinite(m.value) ? m.value : null;
  }

  function sortServices(services, col, dir) {
    if (!col || dir === 0) return services.slice();
    const val = (s) => {
      if (col === "name") return s.name.toLowerCase();
      if (col === "uptime") return s.uptime != null ? s.uptime : -1;
      const v = metricVal(s, col);
      return v == null ? -Infinity : v;
    };
    return services.slice().sort((a, b) => {
      const va = val(a), vb = val(b);
      if (va === vb) return 0;
      const c = typeof va === "string" ? va.localeCompare(vb) : va - vb;
      return dir * c;
    });
  }

  // 3-state sort cycle: default → first → second → default.
  // CPU/RAM/replicas/restarts start descending (top consumers first);
  // other columns start ascending.
  function nextSort(st, col) {
    const descFirst = col === "cpu" || col === "ram" || col === "replicas" || col === "restarts";
    if (!st || st.col !== col) return { col, dir: descFirst ? -1 : 1 };
    if (descFirst ? st.dir === -1 : st.dir === 1) {
      return { col, dir: descFirst ? 1 : -1 };
    }
    return { col: null, dir: 0 };
  }

  function renderGroups(ov) {
    const host = document.getElementById("groups");
    host.innerHTML = ov.groups.map((g) => {
      const cols = groupColumns(g);
      const sortable = !!SORTABLE_GROUPS[g.id];
      const showUptime = !NO_UPTIME_GROUPS[g.id];
      const st = sortState[g.id] || { col: null, dir: 0 };
      const svcs = sortable ? sortServices(g.services, st.col, st.dir) : g.services;
      const th = (key, label, opts) => {
        opts = opts || {};
        const cls = [];
        if (opts.num) cls.push("num");
        if (sortable) { cls.push("sortable"); if (st.col === key) cls.push("sorted"); }
        const sortAttr = sortable ? ` data-sort="${key}"` : "";
        const styleAttr = opts.style ? ` style="${opts.style}"` : "";
        const arrow = sortable ? `<span class="sort-arrow">${st.col === key ? (st.dir === 1 ? "▲" : st.dir === -1 ? "▼" : "▲▼") : ""}</span>` : "";
        return `<th${sortAttr}${styleAttr} class="${cls.join(" ")}">${esc(label)}${arrow}</th>`;
      };
      return `
      <section class="panel group" data-group="${esc(g.id)}">
        <div class="group-head">
          ${dot(g.status)}
          <h3>${esc(g.name)}</h3>
          <span class="count">${g.upCount}/${g.serviceCount} up</span>
          <span class="spacer"></span>
          <span class="uptime">${g.uptime != null ? g.uptime.toFixed(1) + "% uptime" : ""}</span>
        </div>
        <table class="svc">
          <thead>
            <tr>
              ${th("name", "Service")}
              ${cols.map((c) => th(c.name, AblCharts.metricLabel(c), { num: true })).join("")}
              ${showUptime ? th("uptime", "Uptime (" + CONFIG.retention + ")", { num: true, style: "width:140px" }) : ""}
            </tr>
          </thead>
          <tbody>
            ${svcs.map((s) => svcRow(s, cols)).join("")}
          </tbody>
        </table>
      </section>`;
    }).join("");

    // Attach click handlers to sortable headers (kubernetes / containers).
    host.querySelectorAll("th.sortable").forEach((thEl) => {
      thEl.addEventListener("click", () => {
        const section = thEl.closest("section.group");
        const gid = section ? section.dataset.group : null;
        if (!gid || !SORTABLE_GROUPS[gid]) return;
        const col = thEl.dataset.sort;
        sortState[gid] = nextSort(sortState[gid] || { col: null, dir: 0 }, col);
        renderGroups(ov);
      });
    });
  }

  function svcRow(s, cols) {
    const name = `<a href="/service/${esc(s.id)}">${esc(s.name)}</a>`;
    const ext = s.url ? ` <a class="ext" href="${esc(s.url)}" target="_blank" rel="noopener" title="open">↗</a>` : "";
    const cells = cols.map((c) => {
      const m = (s.metrics || []).find((x) => x.name === c.name);
      const title = m && m.detail ? ` title="${esc(m.detail)}"` : "";
      return `<td class="num mono"${title}>${m ? esc(AblCharts.fmtMetric(m)) : "–"}</td>`;
    }).join("");
    const showUptime = !NO_UPTIME_GROUPS[s.group];
    return `<tr>
      <td><div class="svc-row">${dot(s.status)}<div class="svc-name">${name}${ext}${s.description ? `<span class="desc">${esc(s.description)}</span>` : ""}</div></div></td>
      ${cells}
      ${showUptime ? `<td class="num">
        ${s.uptime != null ? `
        <div style="display:flex;align-items:center;gap:8px;justify-content:flex-end">
          <span class="mono">${s.uptime.toFixed(1)}%</span>
          <span class="bar"><i style="width:${Math.min(100, s.uptime)}%"></i></span>
        </div>` : '<span class="mono">–</span>'}
      </td>` : ""}
    </tr>`;
  }

  // ---------- cluster charts ----------
  function findSys(ov, name) {
    return (ov.systemMetrics || []).find((m) => m.name === name) || null;
  }

  function addRangePicker() {
    const pick = document.getElementById("range-pick");
    if (!pick) return;
    pick.innerHTML = RANGES.map((r) =>
      `<button class="btn ${r.key === range ? "primary" : ""}" data-range="${r.key}" style="padding:5px 12px;font-size:12.5px;margin-left:6px">${r.label}</button>`
    ).join("");
    pick.querySelectorAll("button").forEach((b) => b.addEventListener("click", () => {
      if (b.dataset.range === range) return;
      range = b.dataset.range;
      pick.querySelectorAll("button").forEach((x) => x.classList.toggle("primary", x === b));
      loadClusterCharts();
    }));
  }

  /** Load a single-series area chart (Cluster CPU / Cluster memory). */
  async function loadSingleChart(cfg) {
    const box = document.getElementById(cfg.box);
    if (!box) return;
    const metric = cfg.metric;
    try {
      const keys = [cfg.series].concat(cfg.tipKeys || []).filter((k, i, a) => a.indexOf(k) === i);
      const res = await fetch(API + "/series?series=" + encodeURIComponent(keys.join(",")) + "&since=" + cfg.since + "&step=5m");
      const data = await res.json();
      const byName = {};
      for (const s of (data.series || [])) {
        byName[s.name] = (s.points || []).map((p) => ({ t: new Date(p.t).getTime(), v: p.v }));
      }
      const f = cfg.fmt || FMT.pct;
      // Main series: plotted as-is, or (when cfg.pctOf is set) as the used/total
      // percentage at each timestamp — e.g. cluster memory plots % used so its
      // header/axis/legend match cluster CPU, while the hover sub-line keeps the
      // real GiB behind it.
      let points = byName[cfg.series] || [];
      if (cfg.pctOf) {
        const tot = byName[cfg.pctOf] || [];
        points = points.map((p) => {
          // Null points (missing buckets) stay null — don't divide them.
          if (p.v == null) return { t: p.t, v: null };
          const q = nearestIn(tot, p.t);
          return { t: p.t, v: q && q.v ? p.v * 100 / q.v : p.v };
        });
      }
      const tip = (cfg.tipKeys && cfg.tipKeys.length)
        ? cfg.tipKeys.map((k, i) => ({ points: byName[k] || [], fmt: (cfg.tipFmt || [])[i] || f.fmt }))
        : undefined;
      AblCharts.areaChart(box, points, { height: cfg.height, fmt: f.fmt, axisFmt: f.axis, id: cfg.gradId || "gradArea", tip, yMax: f === FMT.pct ? 100 : undefined });
      const legend = document.getElementById(cfg.legend);
      if (legend) {
        // now/avg over the known (non-null) values only — the line breaks
        // across missing-metric periods, so the last point may be null.
        const solid = points.filter((p) => p.v != null);
        if (solid.length) {
          const last = solid[solid.length - 1].v;
          const avg = solid.reduce((a, b) => a + b.v, 0) / solid.length;
          legend.innerHTML = `
            <span class="item"><span class="swatch" style="background:var(--accent)"></span>${esc(AblCharts.metricLabel(metric))}</span>
            <span class="item">now <b class="mono">${f.fmt(last)}</b></span>
            <span class="item">avg <b class="mono">${f.fmt(avg)}</b></span>`;
        }
      }
    } catch (e) {
      box.innerHTML = '<div class="empty">chart unavailable</div>';
    }
  }

  /** The point of a series nearest time t (null when the series is empty). */
  function nearestIn(pts, t) {
    if (!pts || !pts.length) return null;
    let best = pts[0], bd = Infinity;
    for (const p of pts) {
      const dx = Math.abs(p.t - t);
      if (dx < bd) { bd = dx; best = p; }
    }
    return best;
  }

  // Containers may share a bare name across hosts (the collector puts the host
  // in the description, e.g. "ainz"); prefix it to disambiguate. Kubernetes
  // deployments keep their bare name.
  function svcDisplayName(s) {
    if (s.group === "containers" && s.description) {
      const host = s.description.split("·")[0].trim();
      if (host) return host + " · " + s.name;
    }
    return s.name;
  }

  /**
   * Load a top-10 per-service overlay chart. Picks the `top` services whose
   * named metric uses the given format (so units are consistent), sorted by
   * current value descending, and overlays their history.
   */
  async function loadSvcOverlay(cfg) {
    const box = document.getElementById(cfg.box);
    if (!box) return;
    const cands = (cfg.services || [])
      .map((s) => ({ s, m: (s.metrics || []).find((m) => m.name === cfg.metricName) }))
      .filter((x) => x.m && x.m.format === cfg.format && x.m.value != null && isFinite(x.m.value))
      .sort((a, b) => b.m.value - a.m.value)
      .slice(0, cfg.top || 10);
    if (cands.length === 0) {
      box.innerHTML = '<div class="empty">no data</div>';
      const legend = document.getElementById(cfg.legend);
      if (legend) legend.innerHTML = "";
      return;
    }
    const names = cands.map((c) => c.s.id + ":" + cfg.metricName);
    try {
      const res = await fetch(API + "/series?series=" + encodeURIComponent(names.join(",")) + "&since=" + cfg.since + "&step=5m");
      const data = await res.json();
      const byName = {};
      for (const s of (data.series || [])) {
        byName[s.name] = (s.points || []).map((p) => ({ t: new Date(p.t).getTime(), v: p.v }));
      }
      const series = cands.map((c, i) => ({
        name: svcDisplayName(c.s),
        points: byName[c.s.id + ":" + cfg.metricName] || [],
        color: PALETTE[i % PALETTE.length],
      }));
      const f = cfg.fmt || FMT.cores;
      AblCharts.multiChart(box, series, { height: cfg.height, fmt: f.fmt, axisFmt: f.axis, id: cfg.gradId });
      const legend = document.getElementById(cfg.legend);
      if (legend) {
        legend.innerHTML = cands.map((c, i) =>
          `<span class="item"><span class="swatch" style="background:${PALETTE[i % PALETTE.length]}"></span>${esc(svcDisplayName(c.s))}</span>`
        ).join("");
      }
    } catch (e) {
      box.innerHTML = '<div class="empty">chart unavailable</div>';
    }
  }

  /**
   * Load a per-host overlay chart (one line per host, plotted as a percentage).
   * `cfg.seriesFor(host)` returns the plotted series key (defaults to
   * "<hostId>:<metricName>"). When `cfg.tipSeriesFor` is set, that per-host
   * series (the real cores / GiB) is fetched too and shown in the hover
   * tooltip instead of the percentage (formatted by `cfg.tipFmt`).
   */
  async function loadHostOverlay(cfg) {
    const box = document.getElementById(cfg.box);
    if (!box) return;
    const seriesFor = cfg.seriesFor || ((s) => s.id + ":" + cfg.metricName);
    const tipSeriesFor = cfg.tipSeriesFor || null;
    const cands = (cfg.hosts || []).filter((s) => (s.metrics || []).some((m) => m.name === cfg.metricName));
    if (cands.length === 0) {
      box.innerHTML = '<div class="empty">no data</div>';
      const legend = document.getElementById(cfg.legend);
      if (legend) legend.innerHTML = "";
      return;
    }
    const names = cands.map((c) => seriesFor(c));
    if (tipSeriesFor) names.push(...cands.map((c) => tipSeriesFor(c)));
    try {
      const res = await fetch(API + "/series?series=" + encodeURIComponent(names.join(",")) + "&since=" + cfg.since + "&step=5m");
      const data = await res.json();
      const byName = {};
      for (const s of (data.series || [])) {
        byName[s.name] = (s.points || []).map((p) => ({ t: new Date(p.t).getTime(), v: p.v }));
      }
      const series = cands.map((c, i) => ({
        name: c.name,
        points: byName[seriesFor(c)] || [],
        tip: tipSeriesFor ? (byName[tipSeriesFor(c)] || []) : undefined,
        color: PALETTE[i % PALETTE.length],
      }));
      const f = cfg.fmt || FMT.pct;
      AblCharts.multiChart(box, series, { height: cfg.height, fmt: f.fmt, axisFmt: f.axis, tipFmt: cfg.tipFmt, id: cfg.gradId, yMax: f === FMT.pct ? 100 : undefined });
      const legend = document.getElementById(cfg.legend);
      if (legend) {
        legend.innerHTML = cands.map((c, i) =>
          `<span class="item"><span class="swatch" style="background:${PALETTE[i % PALETTE.length]}"></span>${esc(c.name)}</span>`
        ).join("");
      }
    } catch (e) {
      box.innerHTML = '<div class="empty">chart unavailable</div>';
    }
  }

  async function loadClusterCharts() {
    if (!lastOverview) return;
    const ov = lastOverview;
    const services = lastServices;

    // Row 1: cluster CPU (single) + cluster memory (single, GiB).
    // Row 2: top-10 services by CPU (overlay, cores) + top-10 by RAM (overlay, GiB).
    // Row 3: per-host CPU (%) + per-host memory (%) overlays. Each line is a
    // host's own percentage (<host>:cpu / <host>:ram); the hover tooltip shows
    // the real cores / GiB behind it (system:cpuByHost / system:ramByHost).
    const hosts = (ov.groups || []).find((g) => g.id === "hosts");
    const hostSvcs = hosts ? hosts.services : [];
    await Promise.all([
      loadSingleChart({ box: "chart-cpu", legend: "chart-cpu-legend", series: "system:cpu", metric: findSys(ov, "cpu"), since: range, height: 180, fmt: FMT.pct, tipKeys: ["system:cpuCores", "system:cpuTotal"], tipFmt: [FMT.cores.fmt, FMT.cores.fmt] }),
      loadSvcOverlay({ box: "chart-cpu-svc", legend: "chart-cpu-svc-legend", services, metricName: "cpu", format: "cores", since: range, height: 180, fmt: FMT.cores, top: 10 }),
      loadSingleChart({ box: "chart-ram", legend: "chart-ram-legend", series: "system:ram", metric: findSys(ov, "ram"), since: range, height: 180, gradId: "gradRam", fmt: FMT.pct, pctOf: "system:ramTotal", tipKeys: ["system:ram", "system:ramTotal"], tipFmt: [FMT.gib.fmt, FMT.gib.fmt] }),
      loadSvcOverlay({ box: "chart-ram-svc", legend: "chart-ram-svc-legend", services, metricName: "ram", format: "bytes", since: range, height: 180, fmt: FMT.gibB, top: 10 }),
      loadHostOverlay({ box: "chart-cpu-host", legend: "chart-cpu-host-legend", hosts: hostSvcs, metricName: "cpu", since: range, height: 180, fmt: FMT.pct, tipSeriesFor: (s) => "system:cpuByHost:" + s.id, tipFmt: FMT.cores.fmt }),
      loadHostOverlay({ box: "chart-ram-host", legend: "chart-ram-host-legend", hosts: hostSvcs, metricName: "ram", since: range, height: 180, fmt: FMT.pct, tipSeriesFor: (s) => "system:ramByHost:" + s.id, tipFmt: FMT.gibB.fmt, gradId: "gradRamHost" }),
    ]);
  }

  // ---------- main ----------
  async function refresh() {
    try {
      const res = await fetch(API + "/overview");
      const data = await res.json();
      renderSource(data.source);
      const ov = data.overview || data;
      const services = data.services || [];
      if (!ov || !ov.overallStatus) return; // no snapshot yet (first tick pending)
      renderOverall(ov);
      renderStats(ov);
      renderGroups(ov);
      lastUpdatedAt = Date.now();
      tickUpdated();
      lastOverview = ov;
      lastServices = services;
      loadClusterCharts();
    } catch (e) {
      const top = document.getElementById("updated");
      if (top) top.textContent = "error loading data";
    }
  }

  async function init() {
    // Hard dependency, no fallback: the labels and range buttons below are
    // derived from this, so a failure must abort init (blank page) rather
    // than silently render wrong windows.
    CONFIG = await fetch(API + "/config").then((r) => r.json());
    // The second range is the full retention window; drop it when it equals
    // the 24h range (retention configured to exactly 24h).
    RANGES = [{ key: "24h", label: "24h" }];
    if (CONFIG.retention !== "24h") {
      RANGES.push({ key: CONFIG.retention, label: CONFIG.retention });
    }
    addRangePicker();
    await loadNotice();
    await refresh();
    setInterval(refresh, REFRESH_MS);
    setInterval(loadNotice, 60000);
    setInterval(tickUpdated, 1000);
  }

  document.addEventListener("DOMContentLoaded", init);
})();
