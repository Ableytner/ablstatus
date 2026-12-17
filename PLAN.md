# AblStatus Rewrite Plan

Rewrite the backend + database around a **bucketed wide-table** topology, drop the
backfill machinery, and keep the frontend visually identical. Production DB is reset
(no migration path); the DB builds up gradually from tick 1.

This document is the single source of truth for the implementation. Sections:

1. [New schema](#1-new-schema)
2. [What gets deleted](#2-what-gets-deleted)
3. [Collector changes](#3-collector-changes)
4. [Store changes](#4-store-changes)
5. [SnapshotReader changes](#5-snapshotreader-changes)
6. [API / `/series` changes](#6-api--series-changes)
7. [Event computation rules](#7-event-computation-rules)
8. [Visual-parity checklist](#8-visual-parity-checklist)
9. [Risks & open items](#9-risks--open-items)
10. [Implementation order](#10-implementation-order)

---

## 1. New schema

Single migration file `Solution/Source/AblStatus.DataAccess/Migrations/0001-initial.sql`
(replaces the current `0001-initial.sql` + `0002-docker-restarts.sql`). All tables are
per-fetch **history** tables, pruned after 7 days. `events` is append-only and pruned
the same way.

```sql
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

-- ── docker-compose services ──────────────────────────────────────────────
-- Key: "instance:service name"  (e.g. "ainz:ollama") — instance is the RAW
-- cAdvisor instance (hostname), matching the old collector's id scheme
-- ("{inst}+{n}" when disambiguated, else bare "{n}"). One row per tick;
-- series are bucketed to 5-minute windows and averaged at read time.
-- (The compose `project` label was dropped — the description is just the host.)
CREATE TABLE IF NOT EXISTS docker-compose-services (
    name            TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    cpu_utilization REAL,
    ram_utilization REAL,   -- container_memory_working_set_bytes (raw bytes, not a %)
    PRIMARY KEY (name, fetched_at)
);
-- restarts: not stored — derived from 'recreate' events (SUM of counters).
CREATE INDEX IF NOT EXISTS idx_docker_services_fetched_at ON docker-compose-services(fetched_at);

-- ── kubernetes workloads ─────────────────────────────────────────────────
-- Key: "namespace:deployment-name" (Deployment resolved from ReplicaSet, or
-- StatefulSet name). One row per tick; series bucketed/averaged at read time.
CREATE TABLE IF NOT EXISTS kubernetes-services (
    name            TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    replicas_desired INTEGER,
    replicas_ready   INTEGER,
    cpu_utilization  REAL,
    ram_utilization  REAL,
    restarts_total   INTEGER,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_k8s_services_fetched_at ON kubernetes-services(fetched_at);

-- ── hosts ────────────────────────────────────────────────────────────────
-- Key: hostname. One row per tick; series bucketed/averaged at read time.
CREATE TABLE IF NOT EXISTS hosts (
    name                 TEXT NOT NULL,
    fetched_at           TIMESTAMP NOT NULL,
    cpu_utilization      REAL,   -- 0-100 %, "<host>:cpu"
    cpu_cores            REAL,   -- cores in use, "system:cpuByHost:<host>"
    cpu_total_cores      REAL,   -- total cores, "system:cpuTotalByHost:<host>"
    ram_total_bytes      REAL,   -- "system:ramTotalByHost:<host>"
    ram_used_bytes       REAL,   -- "system:ramByHost:<host>"; "<host>:ram" = used/total*100
    disk_total_bytes     REAL,   -- root disk, "<host>:diskTotal"
    disk_used_bytes      REAL,   -- root disk, "<host>:diskUsed"
    PRIMARY KEY (name, fetched_at)
);
-- ram/disk utilization % are NOT stored — computed as used/total*100.
-- node_boot_time_seconds is NOT stored — read live for host-restart detection.
CREATE INDEX IF NOT EXISTS idx_hosts_fetched_at ON hosts(fetched_at);

-- ── disks ────────────────────────────────────────────────────────────────
-- Key: "hostname:mountpath" (e.g. "ableytner:/"). One row per tick.
CREATE TABLE IF NOT EXISTS disks (
    name             TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    total_bytes      REAL,
    used_bytes       REAL,   -- "<host>:disk" = used/total*100 (computed, not stored)
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_disks_fetched_at ON disks(fetched_at);

-- ── gpus ─────────────────────────────────────────────────────────────────
-- Key: "hostname:gpu name" (e.g. "ableytner:0"). One row per tick, full
-- history (util, vram, temp, power) — same shape as the other bucketed tables.
CREATE TABLE IF NOT EXISTS gpus (
    name             TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    utilization      REAL,
    vram_total_bytes REAL,
    vram_used_bytes  REAL,
    temperature      REAL,
    power_watts      REAL,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_gpus_fetched_at ON gpus(fetched_at);

-- ── tokens ───────────────────────────────────────────────────────────────
-- Key: hardcoded "llamacpp". One row per tick.
-- total_tokens: monotonically increasing (handles llamacpp restart/shrink).
-- reported_tokens: raw value reported by llamacpp this fetch.
CREATE TABLE IF NOT EXISTS tokens (
    name             TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    total_tokens     INTEGER,
    reported_tokens  INTEGER,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_tokens_fetched_at ON tokens(fetched_at);

-- ── k3s cluster ──────────────────────────────────────────────────────────
-- Not keyed (only ever one cluster). One row per tick, 7-day pruned.
-- Preserves the existing "k3s" group + detail page rendering.
CREATE TABLE IF NOT EXISTS k3s (
    fetched_at              TIMESTAMP NOT NULL PRIMARY KEY,
    node_count              INTEGER,   -- total nodes (status: ready < total => degraded)
    ready_node_count        INTEGER,   -- "k3s:nodes"
    pod_count               INTEGER,   -- "k3s:pods"
    etcd_snapshot_seconds   REAL,      -- "k3s:etcdSnapshot"
    cert_days               REAL       -- "k3s:certDays" (status: < 7 => degraded)
);
CREATE INDEX IF NOT EXISTS idx_k3s_fetched_at ON k3s(fetched_at);

-- ── events ───────────────────────────────────────────────────────────────
-- Key: "hostname:service name" (docker/k8s) or "hostname" (host-only events).
-- One row per occurrence. PK = (name, occurred_at, type) so a pod restart and
-- a scale at the same timestamp do not collide.
--   counter: restart/recreate = 1; scale = new targeted pod count; host restart = 1.
CREATE TABLE IF NOT EXISTS events (
    name         TEXT NOT NULL,
    occurred_at  TIMESTAMP NOT NULL,
    type         TEXT NOT NULL,   -- 'restart' | 'recreate' | 'scale' | 'host-restart'
    counter      INTEGER NOT NULL,
    PRIMARY KEY (name, occurred_at, type)
);
CREATE INDEX IF NOT EXISTS idx_events_name_occurred ON events(name, occurred_at);
CREATE INDEX IF NOT EXISTS idx_events_occurred_at ON events(occurred_at);
```

### Column → frontend series mapping (per table)

The reader exposes each column as a `<name>:<metric>` series (see §6). The metric
suffixes below are what the frontend already consumes:

| Table | Column | Series suffix | Notes |
|---|---|---|---|
| docker-compose-services | cpu_utilization | `cpu` | |
| docker-compose-services | ram_utilization | `ram` | raw bytes (working set), not a % |
| docker-compose-services | (events: recreate) | `restarts` | cumulative SUM of recreate counters; not a stored column |
| kubernetes-services | replicas_desired | `replicas` | |
| kubernetes-services | replicas_ready | `replicas` (ready) | reader emits `replicas` = ready/desired as two series or a single "ready" series — match current contract |
| kubernetes-services | cpu_utilization | `cpu` | |
| kubernetes-services | ram_utilization | `ram` | |
| kubernetes-services | restarts_total | `restarts` | |
| hosts | cpu_utilization | `<host>:cpu` | host cpu % |
| hosts | cpu_cores | `system:cpuByHost:<host>` | cores in use |
| hosts | cpu_total_cores | `system:cpuTotalByHost:<host>` | total cores |
| hosts | ram_used_bytes / ram_total_bytes | `<host>:ram` | host ram % = used/total×100 (computed) |
| hosts | ram_total_bytes | `system:ramTotalByHost:<host>` | bytes |
| hosts | ram_used_bytes | `system:ramByHost:<host>` | bytes |
| hosts | disk_used_bytes / disk_total_bytes | `<host>:disk` | root disk % = used/total×100 (computed) |
| hosts | disk_total_bytes | `<host>:diskTotal` | root disk bytes |
| hosts | disk_used_bytes | `<host>:diskUsed` | root disk bytes |
| disks | used_bytes / total_bytes | `<host>:disk<mount>` | per-mount % = used/total×100 (computed) |
| disks | total_bytes | `<host>:diskTotal<mount>` | |
| disks | used_bytes | `<host>:diskUsed<mount>` | |
| gpus | utilization | `gpu:util` | aggregate across all GPUs (max) |
| gpus | vram_total_bytes | — | internal; used to compute `gpu:vram` pct |
| gpus | vram_used_bytes | `gpu:vram` | pct = used/total×100 (computed in reader) |
| gpus | temperature | `gpu:temp` | |
| gpus | power_watts | `gpu:power` | |
| tokens | total_tokens | `system:llamacppTokens` | restart-safe cumulative total |
| tokens | reported_tokens | — | internal; raw value, shown as the token detail |
| k3s | ready_node_count | `k3s:nodes` | |
| k3s | pod_count | `k3s:pods` | |
| k3s | etcd_snapshot_seconds | `k3s:etcdSnapshot` | avg reconcile seconds |
| k3s | cert_days | `k3s:certDays` | min cert expiry days |
| k3s | node_count | — | internal; status only (ready < total ⇒ degraded) |
| events | (all) | — | rendered as spikes in the relevant series (see §6) |

> **Note on `hosts`/`disks` split:** the current `Host` entity carries both
> host-level CPU/RAM *and* aggregate disk stats. The new schema splits these into
> `hosts` (cpu/ram + aggregate disk) and `disks` (per-mount). The reader must
> re-derive the same series names the frontend expects (e.g. `<host>:disk` for the
> aggregate, `<host>:disk<mount>` for per-mount overlays). Keep the exact series
> names from the current `SnapshotReader`/`/series` output (see §8).

---

## 2. What gets deleted

| Item | Location | Reason |
|---|---|---|
| `metrics` table | old `0001-initial.sql` | replaced by bucketed wide tables |
| `datapoints` table | old `0001-initial.sql` | replaced by bucketed wide tables |
| `counters` table | old `0001-initial.sql` | restart state now lives in `events` |
| `hosts` (old entity table) | old `0001-initial.sql` | replaced by new `hosts` |
| `kubernetes_services` | old `0001-initial.sql` | replaced by new `kubernetes-services` |
| `docker_services` | old `0001-initial.sql` | replaced by new `docker-compose-services` |
| `gpu_service` | old `0001-initial.sql` | replaced by new `gpus` |
| `k3s_service` | old `0001-initial.sql` | replaced by new `k3s` |
| `0002-docker-restarts.sql` | migration file | dropped; recreate detection is in `events` |
| `IBackfillable` interface | `AblStatus.Core/Collectors/ICollector.cs` | no backfill |
| `BackfillAsync` (first-run) | `AblStatus.Api/Services/CollectorService.cs` | no backfill |
| `AblStatusOptions.Backfill` | `AblStatus.Api/Configuration/AblStatusOptions.cs` | no backfill |
| `"Backfill"` key | `AblStatus.Api/appsettings.json` | no backfill |
| `LastProblemAt` field + grace logic | `SnapshotReader.cs` | replaced by 1h event grace (§5) |
| `Store.PruneMetrics` | `Store.cs` | replaced by `Store.PruneAll` |
| `Store.ReadDatapoints` / `ReadCounters` / entity-specific reads | `Store.cs` | replaced by `ReadSeries` adapter |

---

## 3. Collector changes

File: `Solution/Source/AblStatus.Core/Collectors/PrometheusCollector.cs`

### 3.1 Remove
- `IBackfillable` implementation and `BackfillAsync` / `SeriesKeys` backfill path.
- All backfill-related state and options.

### 3.2 Keep
- All Prometheus queries (node_exporter, cAdvisor, kube-state-metrics, llamacpp).
- Series-key naming for **fetch** (the Prometheus side) — unchanged.
- The per-tick collection loop.

### 3.3 Change: persist phase
Instead of writing `metrics`/`datapoints`/`counters`, the collector now:

1. **Builds one row per entity per table** for the current fetch:
   - `hosts`: one row per hostname (cpu, cores, ram, aggregate disk; boot time read live, not stored).
   - `disks`: one row per `hostname:mountpath`.
   - `docker-compose-services`: one row per `hostname:service`.
   - `kubernetes-services`: one row per `namespace:workload`.
   - `gpus`: one row per `hostname:gpu name`.
   - `tokens`: one row for `llamacpp`.
   - `k3s`: one row (cluster-wide).
2. **Computes events** by comparing the current fetch against the previous stored
   row (and previous events) — see §7.
3. **Persists** rows + events via `Store` (new methods, §4).

The collector no longer tracks `LastProblemAt` or any in-memory "problem" state;
that moves to the reader (§5).

### 3.4 Token monotonicity
- `reported_tokens` = raw llamacpp value this fetch (a counter that resets to ~0
  on a llamacpp process restart).
- `total_tokens` = lifetime cumulative total. Each tick we add the per-tick
  delta: `reported - previous_reported`. On a detected reset (`reported <
  previous_reported`) we add the full new `reported` value instead. This keeps
  the total monotonic across restarts without missing tokens.

### 3.5 Host restart detection
- `node_boot_time_seconds` is read live from Prometheus (NOT persisted). A
  `host-restart` event (counter 1) fires when the boot time falls after the
  previous row's `fetched_at` — the same rule as docker recreates (the machine
  came up since we last saw it).

---

## 4. Store changes

File: `Solution/Source/AblStatus.DataAccess/Store.cs`

### 4.1 New write methods (one per table)
Each is an `INSERT ... ON CONFLICT(name, fetched_at) DO UPDATE` (upsert) of a
**per-tick** row — `fetched_at` is the actual tick time, so every tick appends a
new row (the PK stays unique per tick). For `k3s` the conflict target is
`fetched_at` alone.

- `UpsertHost(HostRow row)`
- `UpsertDisk(DiskRow row)`
- `UpsertDockerService(DockerServiceRow row)`
- `UpsertK8sService(K8sServiceRow row)`
- `UpsertGpu(GpuRow row)`
- `UpsertToken(TokenRow row)`
- `UpsertK3s(K3sRow row)`

### 4.2 New event methods
- `InsertEvent(EventRow row)` — `INSERT OR IGNORE` (PK = name+occurred_at+type).
- `ReadEventsSince(string name, DateTime since)` — for event computation (prev
  scale counter, prev restart, etc.).
- `ReadLatestRow<T>(string table, string name)` — latest bucketed row for a name
  (for event computation baseline).

### 4.3 New read method: `ReadSeries`
The single adapter that serves `/series`. Given a time range + optional name
filter, it:

1. Queries the relevant per-tick table(s) for rows in range.
2. **Buckets the ticks into 5-minute windows at read time** (a `strftime`
   floor on `fetched_at`) and aggregates per bucket:
   - **gauges** → `AVG` across the ticks in the window (a true average);
   - **cumulative counters** (`total_tokens`, `reported_tokens`) → `MAX` (the window's last value — averaging a running
     total is meaningless).
   - **cross-entity series** (`system:*`, `gpu:*`) → per-entity bucket value
     first, then the cross-entity aggregate (`sum`/`avg`/`max`) over those, so a
     SUM is not multiplied by the tick count. The innermost subquery aliases the
     column as `col`; the middle layer must aggregate `col` (not the raw column
     name, which is out of scope there) — e.g. `AVG(col)`, `MAX(col)`.
   - **k3s** (un-keyed, no `name` column) → the bucket aggregate over its ticks.
3. Emits one point per 5-min bucket (so the controller's `Downsample` is a
   no-op for the default 5m step).
4. **Event series** (docker `restarts`): a cumulative **step line** — a baseline
   point at `since` (restarts before the window), one point per event in range
   (value = running `SUM(counter)` up to and including that event), and a hold
   point at `now` (the last total). The baseline + hold guarantee ≥2 points, so a
   container with no restarts renders a **flat 0 line**, not "no data".

### 4.4 New prune method
- `PruneAll()` — `DELETE` rows older than 7 days from **every** table
  (`hosts`, `disks`, `docker-compose-services`, `kubernetes-services`, `gpus`,
  `tokens`, `k3s`, `events`). Called by `PruneService` (renamed from
  `PruneMetrics`).

### 4.5 Entity POCOs
`Solution/Source/AblStatus.DataAccess/Models/Entities.cs` — replace current
entity POCOs with row POCOs matching the new columns:
`HostRow`, `DiskRow`, `DockerServiceRow`, `K8sServiceRow`, `GpuRow`, `TokenRow`,
`K3sRow`, `EventRow`.

---

## 5. SnapshotReader changes

File: `Solution/Source/AblStatus.Api/Services/SnapshotReader.cs`

The reader shapes the **current snapshot** (latest state) for `/overview` and the
detail pages. It must keep the exact same output shape (visual parity).

### 5.1 Read latest rows
For each group, read the **latest** bucketed row per name (not a range):
- `hosts` → host list (cpu, ram, disk, cores).
- `disks` → per-mount disk stats.
- `docker-compose-services` → docker service list.
- `kubernetes-services` → k8s workload list.
- `gpus` → gpu list.
- `tokens` → token totals.
- `k3s` → cluster row.

### 5.2 Status computation (unchanged rules, new data source)
- **k8s**: `down` if `replicas_ready == 0`; `degraded` if `replicas_ready <
  replicas_desired` **or** a `restart`/`scale` event for this name within the last
  1h (replaces `LastProblemAt` grace).
- **docker**: `degraded` if a `restart`/`recreate` event for this name within the
  last 1h.
- **host**: `degraded` if `cpu_utilization >= 95` or any per-mount disk
  `used/total >= 95%` (utilization computed, not stored).
- **gpu / k3s**: as current (value-based).

### 5.3 Cluster aggregates
Total cluster CPU/RAM/etc. computed by **summing/averaging each host's latest
row** (same as current).

### 5.4 Restart / scale cells
The overview column + detail stat card for restarts/scales = **`SUM(counter)`** of
`events` for that name (all time, or the visible window — match current behavior).
Not `COUNT(*)`.

### 5.5 Events in graphs
Events are rendered as **spikes** in the graphs (see §6). No total
restart/scale counter is shown in the graph itself.

---

## 6. API / `/series` changes

File: `Solution/Source/AblStatus.Api/Controllers/OverviewController.cs`

- `/series` switches from `store.ReadDatapoints` to `store.ReadSeries` (§4.3).
- **Series names must be byte-for-byte identical** to the current contract. The
  frontend is metric-generic and depends on the free-form `<service>:<metric>`
  names. Keep serving:
  - `system:*` (cluster-wide)
  - `<host>:cpu`, `<host>:ram`, `<host>:disk*`
  - `<svc>:replicas`, `<svc>:cpu`, `<svc>:ram`, `<svc>:restarts`
  - `gpu:*`
  - `k3s:*`
- `Downsample` stays as-is.

### Event → series spike mapping
| Event type | Series it spikes in | Spike value |
|---|---|---|
| `restart` (k8s/docker) | `<svc>:restarts` | current cumulative restarts (or +1) |
| `recreate` (docker) | `<svc>:restarts` | same |
| `scale` (k8s) | `<svc>:replicas` | new targeted pod count (`counter`) |
| `host-restart` | `<host>:cpu` (or a dedicated host series) | spike marker |

> The exact spike semantics (value injected) should match how the current charts
> render restarts/scales so the visual is identical. If the current charts show
> restarts as a step/cumulative line, keep that; events just provide the
> occurrence points.

---

## 7. Event computation rules

Computed in the collector persist phase (§3.3), comparing current fetch vs
previous stored row + previous events.

### 7.1 k8s pod restart
- Source: cumulative `kube_pod_container_status_restarts_total`.
- If `current_restarts > previous_restarts` (from the previous bucketed row's
  `restarts_total`), emit a `restart` event (counter 1) per additional restart.
  (If multiple restarts between fetches, one event with counter = delta, or one
  per restart — pick one and document; current behavior emits per restart.)

### 7.2 k8s pod scale (bidirectional)
- Baseline = `counter` of the last `scale` event for this name, **or** the
  first-seen `replicas_desired` if no prior scale event.
- If `current_replicas_desired != baseline`, emit a `scale` event with
  `counter = current_replicas_desired`.
- **Both scale-up and scale-down produce an event** (every change).

### 7.3 docker recreate
- Source: cAdvisor `container_start_time_seconds`.
- If the container start time is **between** the last DB entry time and the
  current fetch time, emit a `recreate` event (counter 1).

### 7.4 host restart
- Source: `node_boot_time_seconds` (read live from Prometheus, not persisted).
- If the boot time falls after the previous row's `fetched_at` (the machine came
  up since we last saw it — the same rule as docker recreates), emit a
  `host-restart` event (counter 1) for that hostname.

### 7.5 Event identity
- PK = `(name, occurred_at, type)`. A pod restart and a scale at the same
  timestamp are distinct rows (different `type`).

---

## 8. Visual-parity checklist

The frontend (`wwwroot/js/app.js`, `service.js`, `charts.js`) must render
identically. Verify:

- [ ] All series names served by `/series` match the current set exactly.
- [ ] Overview group columns (hosts, k8s, docker, gpu, k3s, tokens) render with
      the same headers and value formats.
- [ ] Status badges (ok / degraded / down) use the same thresholds and the same
      1h grace semantics (now event-based).
- [ ] Restart/scale cells show `SUM(counter)`.
- [ ] Detail pages (per-service, per-host) show the same stat cards and charts.
- [ ] Events appear as spikes in the graphs (no extra total counter in the graph).
- [ ] Cluster-wide totals (CPU/RAM) match current computation.
- [ ] 5-min bucketing (now computed at read time over per-tick rows) + 30s
      fetch interval unchanged.
- [ ] 7-day pruning unchanged.

---

## 9. Risks & open items

| # | Item | Status |
|---|---|---|
| 1 | Exact `<svc>:replicas` series contract (ready vs desired vs both) | **Verify** against current `SnapshotReader`/`/series` output before implementing. The frontend may expect a single "ready" line + a "desired" step line. |
| 2 | `hosts` vs `disks` series split — current aggregate `<host>:disk` must still be served from `hosts.disk_*`, per-mount from `disks.*` | **Verify** current series names. |
| 3 | Restart event granularity (one event per restart vs one per fetch-delta) | **Pick** per-restart to match current `counters` behavior; document. |
| 4 | `restarts_total` (k8s) is a stored cumulative counter → step line. Docker has **no** stored column; its `restarts` series is the cumulative SUM of `recreate` events (see §7). | Resolved. |
| 5 | `k3s` single-row-per-fetch table: reader must pick the latest row for the snapshot and serve the full history for `/series`. | Straightforward. |
| 6 | Token `total_tokens` accumulates per-tick deltas; on a llamacpp restart (counter reset) the new reported value is added in full, so no tokens are missed. | Resolved. |
| 7 | `events` PK uses `occurred_at` (fetch time). Two events of the same type for the same name at the same fetch time collide — acceptable (they're the same occurrence). | Documented. |
| 8 | Bucket "average" was actually the last tick's value (write-time `ON CONFLICT` overwrite → one row per bucket). Changed to **per-tick rows + read-time `AVG`** over 5-min windows (counters keep the window's `MAX`). | Resolved (verification). |
| 9 | Docker `project` column dropped — the container description is just the host now; the frontend builds "host · container" from it. | Resolved (verification). |
| 10 | `system:ram` series was served in raw bytes but the (unchanged) frontend formats it with `FMT.gib` (expects GiB) → "Cluster memory" showed ~1.2e11 "GiB". The resolver now serves `ram_used_bytes / 1073741824.0` (GiB), matching the old contract. | Resolved (verification). |
| 11 | Docker `restarts` series was empty (→ "no data") when a container had <2 `recreate` events, because the chart needs ≥2 points. Now built as a cumulative **step line** (baseline at `since` + one point per event + hold at `now`), so no restarts → flat 0 line. | Resolved (verification). |

---

## 10. Implementation order

1. **Schema**: write new `0001-initial.sql` (8 tables). Drop `0002-docker-restarts.sql`.
2. **Entity POCOs**: replace `Entities.cs` with row POCOs.
3. **Store**: implement upserts, event insert/read, `ReadSeries` adapter, `PruneAll`.
4. **Collector**: remove backfill; rewrite persist phase to build rows + compute events; token monotonicity; host-restart detection.
5. **SnapshotReader**: read latest rows; status via stored rows + 1h event grace; cluster aggregates; `SUM(counter)` cells.
6. **API**: `/series` → `ReadSeries`; keep names byte-for-byte; `Downsample` unchanged.
7. **PruneService**: call `PruneAll`.
8. **Config**: remove `Backfill` option + appsettings key.
9. **Verify**: run the visual-parity checklist (§8) against a live instance; compare
   `/series` output and `/overview` JSON before/after.
