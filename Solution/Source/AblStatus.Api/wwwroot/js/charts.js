/* charts.js — tiny dependency-free SVG area/line chart with hover tooltip. */
(function (global) {
  "use strict";

  const NS = "http://www.w3.org/2000/svg";

  function el(name, attrs) {
    const e = document.createElementNS(NS, name);
    for (const k in attrs) e.setAttribute(k, attrs[k]);
    return e;
  }

  function fmtNum(v) {
    if (v == null || isNaN(v)) return "–";
    const a = Math.abs(v);
    if (a >= 1e6) return (v / 1e6).toFixed(1) + "M";
    if (a >= 1e3) return (v / 1e3).toFixed(1) + "k";
    if (a >= 100) return v.toFixed(0);
    if (a >= 10) return v.toFixed(1);
    return v.toFixed(2);
  }

  /** Abbreviated large-total formatting (K/M/B/T) for unbounded counters, e.g.
   *  cumulative tokens: 42K, 592M, 3B, 256T. One decimal, trailing ".0" dropped.
   *  Uses the largest unit that keeps the rounded value under 1000 (999,999 → 1M). */
  function fmtTokens(v) {
    if (v == null || isNaN(v)) return "–";
    const a = Math.abs(v);
    if (a < 1e3) return Math.round(v).toString();
    const tiers = [[1e12, "T"], [1e9, "B"], [1e6, "M"], [1e3, "K"]];
    for (const [div, unit] of tiers) {
      const s0 = (v / div).toFixed(1);
      const n = parseFloat(s0);
      if (n >= 1 && n < 1000) {
        let s = s0;
        if (s.endsWith(".0")) s = s.slice(0, -2);
        return s + unit;
      }
    }
    return Math.round(v).toString();
  }

  /** Compact number for axis labels: whole numbers only, no unit. */
  function fmtAxis(v) {
    if (v == null || isNaN(v)) return "–";
    return Math.round(v).toString();
  }

  // Rendered width of a string in the axis-label font (monospace 10.5px, per
  // .chart .axis-label), measured with a shared canvas so the left gutter can
  // be sized to the widest y-axis label instead of clipping long units.
  let _measureCtx = null;
  function labelWidth(s) {
    s = String(s == null ? "" : s);
    if (typeof document === "undefined") return s.length * 6.4;
    if (!_measureCtx) _measureCtx = document.createElement("canvas").getContext("2d");
    _measureCtx.font = '10.5px "SF Mono", ui-monospace, "JetBrains Mono", Menlo, Consolas, monospace';
    return _measureCtx.measureText(s).width;
  }

  /** Human-readable byte size (B/KB/MB/GB/TB). */
  function fmtBytes(v) {
    if (v == null || isNaN(v)) return "–";
    const units = ["B", "KB", "MB", "GB", "TB"];
    let x = Math.abs(v);
    let u = 0;
    while (x >= 1024 && u < units.length - 1) { x /= 1024; u++; }
    return (u === 0 ? x.toFixed(0) : x.toFixed(1)) + " " + units[u];
  }

  function fmtTime(t) {
    const d = new Date(t);
    const hh = String(d.getHours()).padStart(2, "0");
    const mm = String(d.getMinutes()).padStart(2, "0");
    return hh + ":" + mm;
  }

  const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

  /** Date label for multi-day charts: "Dec 20". */
  function fmtDate(t) {
    const d = new Date(t);
    return MONTHS[d.getMonth()] + " " + d.getDate();
  }

  /** Date + clock time for tooltips on multi-day charts: "Dec 20 14:35". */
  function fmtDateTime(t) {
    return fmtDate(t) + " " + fmtTime(t);
  }

  /** Round a number to 1/2/5×10^n — the building block of a "nice" axis. */
  function niceNum(range, round) {
    if (range <= 0 || !isFinite(range)) return 1;
    const exp = Math.floor(Math.log10(range));
    const f = range / Math.pow(10, exp);
    let nf;
    if (round) nf = f < 1.5 ? 1 : f < 3 ? 2 : f < 7 ? 5 : 10;
    else nf = f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10;
    return nf * Math.pow(10, exp);
  }

  /**
   * Compute a "nice" axis range for [vmin, vmax]: a step and rounded min/max
   * that produce ~`ticks` evenly spaced gridlines. When the data is a narrow
   * band far from zero (e.g. cluster RAM 88–101 GiB) the baseline is lifted to
   * just under vmin so the variation is legible instead of a flat mid-chart
   * line; values that can legitimately approach 0 keep a 0 baseline.
   */
  function niceScale(vmin, vmax, ticks) {
    ticks = ticks || 5;
    if (!isFinite(vmin) || !isFinite(vmax)) return { min: 0, max: 1, step: 1 };
    if (vmax < vmin) { var t = vmin; vmin = vmax; vmax = t; }
    if (vmin === vmax) vmax = vmin + Math.abs(vmin) * 0.1 || 1;
    const step = niceNum(niceNum(vmax - vmin, false) / (ticks - 1), true);
    const lift = (vmax - vmin) < vmax * 0.25 && vmin > 0;
    const min = lift ? Math.floor(vmin / step) * step : Math.min(0, Math.floor(vmin / step) * step);
    const max = Math.ceil(vmax / step) * step;
    return { min, max: max > min ? max : min + step, step };
  }

  /**
   * Render an area chart into a container element.
   * @param {HTMLElement} container
   * @param {Array<{t:number,v:number}>} points  t = epoch ms
   * @param {object} opts {height, unit, color, id}
   */
  function areaChart(container, points, opts) {
    opts = opts || {};
    const H = opts.height || 180;
    const W = container.clientWidth || 800;
    const padR = 14, padT = 14, padB = 26;

    container.innerHTML = "";
    // A point may carry a null value (a grid-filled bucket with no data —
    // a down period on a latency series). The line breaks across null runs
    // and they are shaded as down-bands.
    const solid = (points || []).filter((p) => p.v != null);
    if (!points || points.length < 2 || solid.length < 2) {
      container.innerHTML = '<div class="empty">no data</div>';
      return;
    }

    const t0 = points[0].t, t1 = points[points.length - 1].t;
    const span = Math.max(1, t1 - t0);
    const multiDay = span >= 48 * 3600000;
    const xFmt = multiDay ? fmtDate : fmtTime;
    const tFmt = multiDay ? fmtDateTime : fmtTime;
    let vmin = Infinity, vmax = -Infinity;
    for (const p of solid) { if (p.v < vmin) vmin = p.v; if (p.v > vmax) vmax = p.v; }
    if (opts.zeroBaseline !== false) vmin = Math.min(0, vmin);
    const sc = (opts.yMax != null)
      ? niceScale(0, Math.max(opts.yMax, vmax), 5)
      : niceScale(vmin, vmax, 5);
    const yMin = sc.min, yMax = sc.max;
    // axisFmt: compact y-axis labels. fmt: tooltip/legend values (with unit).
    const axisFmt = opts.axisFmt || fmtNum;
    const fmt = opts.fmt || ((v) => fmtNum(v) + (opts.unit ? " " + opts.unit : ""));

    const rows = Math.max(1, Math.round((yMax - yMin) / sc.step));
    let widest = 0;
    for (let i = 0; i <= rows; i++) widest = Math.max(widest, labelWidth(axisFmt(yMin + i * sc.step)));
    const padL = Math.max(32, Math.ceil(widest) + 8);
    const iw = W - padL - padR;
    const ih = H - padT - padB;

    const x = (t) => padL + ((t - t0) / span) * iw;
    const y = (v) => padT + ih - ((v - yMin) / (yMax - yMin)) * ih;

    // The rendered box must be exactly W×H so the viewBox maps 1:1 to CSS
    // pixels — the shared `.chart { height:180px }` rule would otherwise
    // letterbox it and drift the hover crosshair. The inline height and
    // preserveAspectRatio="none" guarantee the exact mapping on every page.
    const svg = el("svg", { class: "chart", width: W, height: H, viewBox: `0 0 ${W} ${H}`, preserveAspectRatio: "none" });
    svg.style.height = H + "px";

    // defs: gradient
    const defs = el("defs", {});
    const grad = el("linearGradient", { id: opts.id || "gradArea", x1: 0, y1: 0, x2: 0, y2: 1 });
    grad.appendChild(el("stop", { offset: "0%", "stop-color": opts.color || "#2f6fed", "stop-opacity": "0.28" }));
    grad.appendChild(el("stop", { offset: "100%", "stop-color": opts.color || "#2f6fed", "stop-opacity": "0.02" }));
    defs.appendChild(grad);
    svg.appendChild(defs);

    // horizontal grid + y labels
    for (let i = 0; i <= rows; i++) {
      const gv = yMin + i * sc.step;
      const gy = y(gv);
      svg.appendChild(el("line", { class: "grid-line", x1: padL, y1: gy, x2: W - padR, y2: gy }));
      const lbl = el("text", { class: "axis-label", x: padL - 8, y: gy + 3.5, "text-anchor": "end" });
      lbl.textContent = axisFmt(gv);
      svg.appendChild(lbl);
    }

    // x labels (5 ticks)
    const xt = 5;
    for (let i = 0; i <= xt; i++) {
      const tt = t0 + (span / xt) * i;
      const tx = x(tt);
      const lbl = el("text", { class: "axis-label", x: tx, y: H - 8, "text-anchor": i === 0 ? "start" : (i === xt ? "end" : "middle") });
      lbl.textContent = xFmt(tt);
      svg.appendChild(lbl);
    }

    // Maximal null runs (down periods), shaded as bands.
    const nullRuns = [];
    for (let i = 0; i < points.length; i++) {
      if (points[i].v == null) {
        let j = i;
        while (j < points.length && points[j].v == null) j++;
        nullRuns.push({ start: i > 0 ? points[i - 1].t : t0, end: j < points.length ? points[j].t : t1 });
        i = j - 1;
      }
    }
    for (const r of nullRuns) {
      svg.appendChild(el("rect", { class: "down-band", x: x(r.start), y: padT, width: Math.max(0, x(r.end) - x(r.start)), height: ih }));
    }

    // line + area paths, broken across null runs (no interpolation over gaps)
    let d = "", areaD = "";
    let run = [];
    const closeRun = () => {
      if (run.length === 0) return;
      let seg = `M ${x(run[0].t)} ${y(run[0].v)}`;
      for (let i = 1; i < run.length; i++) {
        seg += ` L ${x(run[i].t)} ${y(run[i].v)}`;
      }
      d += seg + " ";
      areaD += seg + ` L ${x(run[run.length - 1].t)} ${y(yMin)} L ${x(run[0].t)} ${y(yMin)} Z `;
      run = [];
    };
    for (const p of points) {
      if (p.v == null) closeRun();
      else run.push(p);
    }
    closeRun();
    const gid = opts.id || "gradArea";
    svg.appendChild(el("path", { class: "area", d: areaD, fill: `url(#${gid})` }));
    svg.appendChild(el("path", { class: "line", d, stroke: opts.color || "#2f6fed" }));

    // hover overlay
    const hoverLine = el("line", { class: "hover-line", x1: 0, y1: padT, x2: 0, y2: padT + ih, visibility: "hidden" });
    const hoverDot = el("circle", { class: "hover-dot", r: 4, visibility: "hidden" });
    svg.appendChild(hoverLine);
    svg.appendChild(hoverDot);

    const tip = document.createElement("div");
    tip.className = "chart-tip";
    // Colors (background/text/shadow) come from the .chart-tip CSS rule so the
    // tooltip follows the light/dark theme.
    tip.style.cssText = "position:absolute;pointer-events:none;font-size:12px;padding:6px 9px;border-radius:6px;transform:translate(0,-140%);white-space:nowrap;display:none;z-index:5;font-variant-numeric:tabular-nums;";
    container.style.position = "relative";
    container.appendChild(tip);

    const overlay = el("rect", { x: padL, y: padT, width: iw, height: ih, fill: "transparent" });
    svg.appendChild(overlay);

    // The SVG renders at the container's live width (CSS width:100%), not its
    // viewBox W×H, so convert between CSS pixels and user units to keep the
    // hover indicator exactly under the cursor.
    function toUser(clientX, clientY) {
      const rect = svg.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return { x: 0, y: 0 };
      return {
        x: (clientX - rect.left) * (W / rect.width),
        y: (clientY - rect.top) * (H / rect.height),
      };
    }

    function nearest(clientX) {
      const u = toUser(clientX, 0).x;
      // linear scan is fine for our sizes; null points (down periods) are
      // skipped so the crosshair snaps to the nearest known value
      let best = solid[0], bd = Infinity;
      for (const p of solid) {
        const dx = Math.abs(x(p.t) - u);
        if (dx < bd) { bd = dx; best = p; }
      }
      return best;
    }
    // Nearest point of an arbitrary series to a time (for parallel tip series).
    // Null points (missing buckets) are skipped, like the main line's hover,
    // so a tip formatter never receives a null value.
    function nearestIn(pts, t) {
      let best = null, bd = Infinity;
      for (const p of pts) {
        if (p.v == null) continue;
        const dx = Math.abs(p.t - t);
        if (dx < bd) { bd = dx; best = p; }
      }
      return best;
    }
    overlay.addEventListener("mousemove", (ev) => {
      const p = nearest(ev.clientX);
      const px = x(p.t), py = y(p.v);
      hoverLine.setAttribute("x1", px); hoverLine.setAttribute("x2", px);
      hoverLine.setAttribute("visibility", "visible");
      hoverDot.setAttribute("cx", px); hoverDot.setAttribute("cy", py);
      hoverDot.setAttribute("visibility", "visible");
      const rect = container.getBoundingClientRect();
      // The tooltip is clipped by the nearest overflow-hidden ancestor (the
      // .panel), so it must be kept inside that box — not just the chart box.
      let clip = rect;
      const panel = container.closest(".panel");
      if (panel) {
        const pr = panel.getBoundingClientRect();
        clip = { left: pr.left, top: pr.top, width: pr.width, height: pr.height };
      }
      const cx = ev.clientX - rect.left;
      // Main line: plotted value + time. When the chart carries parallel tip
      // series (opts.tip = [{points, fmt}]), add a second line with their
      // values at the hovered time — e.g. the real "used / total" bytes behind
      // a disk percentage.
      const main = fmt(p.v) + " · " + tFmt(p.t);
      if (opts.tip && opts.tip.length) {
        const parts = [];
        for (const ts of opts.tip) {
          const q = nearestIn(ts.points, p.t);
          if (q) parts.push(ts.fmt(q.v));
        }
        tip.innerHTML = `<div>${main}</div>` +
          (parts.length ? `<div class="tip-sub">${parts.join(" / ")}</div>` : "");
      } else {
        tip.textContent = main;
      }
      tip.style.display = "block";
      // Left border on the cursor's vertical line; on the right side of the
      // graph flip it so the right border is on the cursor instead. The
      // transform's -140% keeps it above the hovered point either way.
      const tw = tip.offsetWidth;
      tip.style.left = (cx + tw > clip.left + clip.width - rect.left ? cx - tw : cx) + "px";
      tip.style.top = (py * (rect.height / H)) + "px";
    });
    overlay.addEventListener("mouseleave", () => {
      hoverLine.setAttribute("visibility", "hidden");
      hoverDot.setAttribute("visibility", "hidden");
      tip.style.display = "none";
    });

    container.appendChild(svg);

    // Re-render when the container width changes (window resize, panel
    // collapse, etc.) so the viewBox matches the live width and the hover
    // mapping stays 1:1.
    if (typeof ResizeObserver !== "undefined") {
      // Disconnect a previous observer (a re-render already made one) so we
      // never stack multiple observers on the same container.
      if (container.__chartRO) container.__chartRO.disconnect();
      let lastW = W;
      const ro = new ResizeObserver(() => {
        const w = container.clientWidth;
        if (w > 0 && w !== lastW) {
          lastW = w;
          areaChart(container, points, opts);
        }
      });
      container.__chartRO = ro;
      ro.observe(container);
    }
  }

  /**
   * Render a multi-series line chart (overlay) into a container.
   * @param {HTMLElement} container
   * @param {Array<{name:string, points:Array<{t:number,v:number}>, color:string}>} series
   * @param {object} opts {height, unit, id}
   * On hover the tooltip lists every series at the nearest time, sorted
   * most→least by value.
   */
  function multiChart(container, series, opts) {
    opts = opts || {};
    const H = opts.height || 180;
    const W = container.clientWidth || 800;
    const padR = 14, padT = 14, padB = 26;

    container.innerHTML = "";
    // A point may carry a null value (a grid-filled bucket with no data — a
    // missing-metric period). Series need at least two known points to draw.
    const all = (series || []).filter((s) => s.points && s.points.filter((p) => p.v != null).length >= 2);
    if (all.length === 0) {
      container.innerHTML = '<div class="empty">no data</div>';
      return;
    }

    let t0 = Infinity, t1 = -Infinity, vmin = Infinity, vmax = -Infinity;
    for (const s of all) {
      for (const p of s.points) {
        if (p.t < t0) t0 = p.t;
        if (p.t > t1) t1 = p.t;
        if (p.v == null) continue;
        if (p.v < vmin) vmin = p.v;
        if (p.v > vmax) vmax = p.v;
      }
    }
    const span = Math.max(1, t1 - t0);
    // hh:mm labels are unambiguous only within a two-day span; wider ranges
    // show dates on the axis and date + time in the tooltip.
    const multiDay = span >= 48 * 3600000;
    const xFmt = multiDay ? fmtDate : fmtTime;
    const tFmt = multiDay ? fmtDateTime : fmtTime;
    // 0-to-max is the default (see areaChart); opt out with zeroBaseline:false.
    if (opts.zeroBaseline !== false) vmin = Math.min(0, vmin);
    // A known upper bound pins the top of the axis (see areaChart).
    const sc = (opts.yMax != null)
      ? niceScale(0, Math.max(opts.yMax, vmax), 5)
      : niceScale(vmin, vmax, 5);
    const yMin = sc.min, yMax = sc.max;
    const axisFmt = opts.axisFmt || fmtNum;
    const fmt = opts.fmt || ((v) => fmtNum(v) + (opts.unit ? " " + opts.unit : ""));

    // Size the left gutter to the widest y-axis label (8px gap + a little
    // margin) so long units like "101 GiB" are never clipped at the edge.
    const rows = Math.max(1, Math.round((yMax - yMin) / sc.step));
    let widest = 0;
    for (let i = 0; i <= rows; i++) widest = Math.max(widest, labelWidth(axisFmt(yMin + i * sc.step)));
    const padL = Math.max(32, Math.ceil(widest) + 8);
    const iw = W - padL - padR;
    const ih = H - padT - padB;

    const x = (t) => padL + ((t - t0) / span) * iw;
    const y = (v) => padT + ih - ((v - yMin) / (yMax - yMin)) * ih;

    const svg = el("svg", { class: "chart", width: W, height: H, viewBox: `0 0 ${W} ${H}`, preserveAspectRatio: "none" });
    svg.style.height = H + "px";

    // grid + y labels
    for (let i = 0; i <= rows; i++) {
      const gv = yMin + i * sc.step;
      const gy = y(gv);
      svg.appendChild(el("line", { class: "grid-line", x1: padL, y1: gy, x2: W - padR, y2: gy }));
      const lbl = el("text", { class: "axis-label", x: padL - 8, y: gy + 3.5, "text-anchor": "end" });
      lbl.textContent = axisFmt(gv);
      svg.appendChild(lbl);
    }
    // x labels
    const xt = 5;
    for (let i = 0; i <= xt; i++) {
      const tt = t0 + (span / xt) * i;
      const tx = x(tt);
      const lbl = el("text", { class: "axis-label", x: tx, y: H - 8, "text-anchor": i === 0 ? "start" : (i === xt ? "end" : "middle") });
      lbl.textContent = xFmt(tt);
      svg.appendChild(lbl);
    }

    // Down-bands: maximal runs of buckets where every series is missing (a
    // null point or no point at all) — the overlay equivalent of areaChart's
    // null-run shading. The band spans from the last known bucket before the
    // run to the first known one after (the domain edges when a run touches
    // them), same convention as areaChart.
    const tsAll = [...new Set(all.flatMap((s) => s.points.map((p) => p.t)))].sort((a, b) => a - b);
    const knownTs = new Set();
    for (const s of all) {
      for (const p of s.points) if (p.v != null) knownTs.add(p.t);
    }
    let mi = 0;
    while (mi < tsAll.length) {
      if (knownTs.has(tsAll[mi])) { mi++; continue; }
      let mj = mi;
      while (mj < tsAll.length && !knownTs.has(tsAll[mj])) mj++;
      const start = mi > 0 ? tsAll[mi - 1] : tsAll[0];
      const end = mj < tsAll.length ? tsAll[mj] : tsAll[tsAll.length - 1];
      svg.appendChild(el("rect", { class: "down-band", x: x(start), y: padT, width: Math.max(0, x(end) - x(start)), height: ih }));
      mi = mj;
    }

    // one line per series, broken across null runs (no interpolation over gaps)
    for (const s of all) {
      let d = "";
      let run = [];
      const closeRun = () => {
        if (run.length === 0) return;
        let seg = `M ${x(run[0].t)} ${y(run[0].v)}`;
        for (let i = 1; i < run.length; i++) seg += ` L ${x(run[i].t)} ${y(run[i].v)}`;
        d += seg + " ";
        run = [];
      };
      for (const p of s.points) {
        if (p.v == null) closeRun();
        else run.push(p);
      }
      closeRun();
      if (d) svg.appendChild(el("path", { class: "line", d, stroke: s.color || "#2f6fed", "stroke-width": 1.5 }));
    }

    const hoverLine = el("line", { class: "hover-line", x1: 0, y1: padT, x2: 0, y2: padT + ih, visibility: "hidden" });
    svg.appendChild(hoverLine);

    const tip = document.createElement("div");
    tip.className = "chart-tip";
    // Colors (background/text/shadow) come from the .chart-tip CSS rule so the
    // tooltip follows the light/dark theme.
    tip.style.cssText = "position:absolute;pointer-events:none;font-size:12px;padding:7px 10px;border-radius:6px;white-space:nowrap;display:none;z-index:5;font-variant-numeric:tabular-nums;text-align:left;";
    container.style.position = "relative";
    container.appendChild(tip);

    const overlay = el("rect", { x: padL, y: padT, width: iw, height: ih, fill: "transparent" });
    svg.appendChild(overlay);

    function toUser(clientX, clientY) {
      const rect = svg.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return { x: 0, y: 0 };
      return {
        x: (clientX - rect.left) * (W / rect.width),
        y: (clientY - rect.top) * (H / rect.height),
      };
    }

    // value of a series (or a bare points array) at the nearest known point to
    // time t; null points (missing buckets) are skipped, null when the series
    // has no known value at all
    function valueAt(s, t) {
      const pts = Array.isArray(s) ? s : s.points;
      let best = null, bd = Infinity;
      for (const p of pts) {
        if (p.v == null) continue;
        const dx = Math.abs(p.t - t);
        if (dx < bd) { bd = dx; best = p; }
      }
      return best;
    }

    overlay.addEventListener("mousemove", (ev) => {
      const u = toUser(ev.clientX, 0).x;
      // nearest time across the shared domain
      let t = t0;
      // use the first series' points to locate the nearest timestamp
      const ref = all[0].points;
      let bd = Infinity;
      for (const p of ref) {
        const dx = Math.abs(x(p.t) - u);
        if (dx < bd) { bd = dx; t = p.t; }
      }
      const px = x(t);
      hoverLine.setAttribute("x1", px); hoverLine.setAttribute("x2", px);
      hoverLine.setAttribute("visibility", "visible");

      // gather + sort most→least; each value rendered with the chart's value
      // formatter so per-service overlays show exact, unit-correct numbers. A
      // series may carry a parallel `tip` points array (the per-host charts
      // plot % but want the real cores / GiB on hover); when present and the
      // chart supplies a tipFmt, the tooltip shows that instead.
      const tipFmt = opts.tipFmt;
      const vals = all.map((s) => {
        const p = valueAt(s, t);
        const tp = (s.tip && s.tip.length) ? valueAt(s.tip, t) : null;
        return { name: s.name, v: p ? p.v : null, tv: tp ? tp.v : null };
      }).sort((a, b) => (b.v == null ? -Infinity : b.v) - (a.v == null ? -Infinity : a.v));
      tip.innerHTML = `<div class="tip-sub" style="margin-bottom:4px;font-size:11px">${tFmt(t)}</div>` +
        vals.map((r) => {
          // A series missing at the hovered time (down period) shows "–".
          const shown = r.v == null ? "–" : ((r.tv != null && tipFmt) ? tipFmt(r.tv) : fmt(r.v));
          return `<div>${esc(r.name)}: <b>${shown}</b></div>`;
        }).join("");
      // Follow the cursor: the tooltip's left border sits on the pointer's
      // vertical line (flipped to the right border on the right side of the
      // graph); vertically it goes above the pointer when it fits, otherwise
      // below it. Show the tooltip first so offsetWidth/Height reflect the
      // new content, then position (same task, no flicker).
      tip.style.display = "block";
      const rect = container.getBoundingClientRect();
      // The tooltip is clipped by the nearest overflow-hidden ancestor (the
      // .panel), so it must be kept inside that box — not just the chart box,
      // which is smaller (a 10-series tooltip is taller than the chart).
      let clip = rect;
      const panel = container.closest(".panel");
      if (panel) {
        const pr = panel.getBoundingClientRect();
        clip = { left: pr.left, top: pr.top, width: pr.width, height: pr.height };
      }
      const cx = ev.clientX - rect.left;
      const cy = ev.clientY - rect.top;
      const gap = 12;
      const m = 4; // margin kept from the clip edges
      const th = tip.offsetHeight;
      // vertical: above the pointer when it fits, otherwise below, clamped to
      // the clip box either way
      const cTop = clip.top - rect.top + m;
      const cBot = clip.top + clip.height - rect.top - m;
      let top = cy - th - gap;
      if (top < cTop) top = cy + gap;
      top = Math.max(cTop, Math.min(top, cBot - th));
      // horizontal: left border on the cursor, flipped to the right border on
      // the right side of the graph so the tooltip stays inside the clip box
      const tw = tip.offsetWidth;
      tip.style.left = (cx + tw > clip.left + clip.width - rect.left ? cx - tw : cx) + "px";
      tip.style.top = top + "px";
    });
    overlay.addEventListener("mouseleave", () => {
      hoverLine.setAttribute("visibility", "hidden");
      tip.style.display = "none";
    });

    container.appendChild(svg);

    if (typeof ResizeObserver !== "undefined") {
      if (container.__chartRO) container.__chartRO.disconnect();
      let lastW = W;
      const ro = new ResizeObserver(() => {
        const w = container.clientWidth;
        if (w > 0 && w !== lastW) {
          lastW = w;
          multiChart(container, series, opts);
        }
      });
      container.__chartRO = ro;
      ro.observe(container);
    }
  }

  function esc(s) {
    return String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  /**
   * Human label for a metric: prefer the collector-provided label, fall back to
   * the metric name (capitalised).
   */
  function metricLabel(m) {
    if (!m) return "";
    if (m.label) return m.label;
    return m.name ? m.name.charAt(0).toUpperCase() + m.name.slice(1) : "";
  }

  /**
   * Render a metric value for display, driven by the collector-provided
   * `format` (pct/num/ms/s/w/c/d/reqs) or, when absent, by the unit string.
   */
  function fmtMetric(m) {
    if (!m || m.value == null || isNaN(m.value)) return "–";
    const v = m.value;
    switch (m.format) {
      case "pct":   return v.toFixed(1) + "%";
      case "num":   return Math.round(v).toString();
      case "ms":    return v.toFixed(0) + " ms";
      case "s":     return v.toFixed(2) + " s";
      case "w":     return v.toFixed(0) + " W";
      case "c":     return v.toFixed(0) + " °C";
      case "d":     return v.toFixed(0) + " d";
      case "reqs":  return v.toFixed(1) + " /s";
      case "bytes": return fmtBytes(v);
      case "bps":   return fmtBytes(v) + "/s";
      case "gib":   return v.toFixed(1) + " GiB";
      case "kwh":   return v.toFixed(2) + " kWh";
      case "cores": return (Math.abs(v) < 0.01 ? v.toFixed(3) : v.toFixed(2)) + " cores";
      // Unbounded integer total (e.g. cumulative tokens): abbreviated K/M/B,
      // no unit suffix (the card's sub-line already shows the unit).
      case "tokens": return fmtTokens(v);
      // Composite "a/b" (e.g. replicas/wanted): value / value2.
      case "frac": {
        const a = Math.round(v);
        const b = (m.value2 == null || isNaN(m.value2)) ? 0 : Math.round(m.value2);
        return a + "/" + b;
      }
      default:
        if (m.unit) return (Math.abs(v) >= 100 ? v.toFixed(0) : v.toFixed(1)) + " " + m.unit;
        return v.toFixed(Math.abs(v) < 10 ? 1 : 0);
    }
  }

  /** Short unit token for chart tooltips (e.g. "%", "ms", "W"). */
  function metricUnit(m) {
    if (!m) return "";
    switch (m.format) {
      case "pct":   return "%";
      case "ms":    return "ms";
      case "s":     return "s";
      case "w":     return "W";
      case "c":     return "°C";
      case "d":     return "d";
      case "reqs":  return "/s";
      case "bytes": return "B";
      case "bps":   return "/s";
      case "gib":   return "GiB";
      case "kwh":   return "kWh";
      case "cores": return "cores";
      case "tokens": return "tokens";
      case "num":   return "";
      case "frac":  return "";
      default:
        return m.unit || "";
    }
  }

  global.AblCharts = { areaChart, multiChart, fmtNum, fmtBytes, fmtAxis, fmtMetric, metricUnit, metricLabel };
})(typeof window !== "undefined" ? window : globalThis);
