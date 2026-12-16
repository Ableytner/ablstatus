# Plan: Decouple Collectors / DB / Controllers / Frontend

## Layering & dependency direction

```
Api  (Reader, Controller, CollectorService)
 ├─► Core  (Collector, display models: Metric/Service/Group/Overview/Snapshot/Status/Notice)
 └─► DataAccess  (Store, entity models, MetricPoint/Series, migrations)  ← references NOTHING
Core ─► DataAccess
```

- **DataAccess** is self-contained: `Store`, entity models, `MetricPoint`/`Series`, migrations. No `using` of Core.
- **Core** references DataAccess. The Collector uses the `Store` to persist. Core keeps the *display* models (the frontend contract) — the Reader (Api) builds them.
- **Api** references both. The Reader lives here.

## 1. Schema — single fresh `0001-initial.sql` (old migrations dropped, prod DB wiped)

One migration creating everything:

```sql
-- history (unchanged shape)
CREATE TABLE metrics (series TEXT NOT NULL, ts TEXT NOT NULL, value REAL NOT NULL,
    PRIMARY KEY (series, ts));
CREATE INDEX idx_metrics_series_ts ON metrics (series, ts);

-- restart-safe cumulative counters (unchanged)
CREATE TABLE counters (key TEXT NOT NULL PRIMARY KEY, value REAL NOT NULL, updated_at TEXT NOT NULL);

-- entities (current, raw — no display shaping)
CREATE TABLE hosts (id TEXT PRIMARY KEY, instance TEXT NOT NULL, updated_at TEXT NOT NULL);
CREATE TABLE kubernetes_services (
    id TEXT NOT NULL, namespace TEXT NOT NULL,
    spec INTEGER NOT NULL, available INTEGER NOT NULL, restarts REAL NOT NULL,
    cpu REAL, ram REAL, last_problem_at TEXT, updated_at TEXT NOT NULL,
    PRIMARY KEY (id, namespace));
CREATE TABLE docker_services (
    id TEXT PRIMARY KEY, instance TEXT NOT NULL, name TEXT NOT NULL,
    project TEXT, cpu REAL, ram REAL, updated_at TEXT NOT NULL);
CREATE TABLE gpu_service (
    id TEXT PRIMARY KEY, util REAL, vram_used REAL, vram_total REAL, temp REAL, power REAL,
    updated_at TEXT NOT NULL);
CREATE TABLE k3s_service (
    id TEXT PRIMARY KEY, nodes_ready INTEGER NOT NULL, nodes_total INTEGER NOT NULL,
    pods REAL, etcd_snapshot REAL, cert_days REAL, updated_at TEXT NOT NULL);

-- current value of every metric the frontend reads (replaces the in-memory snapshot)
CREATE TABLE datapoints (
    series TEXT NOT NULL, ts TEXT NOT NULL, value REAL NOT NULL, value2 REAL,
    PRIMARY KEY (series, ts));
CREATE INDEX idx_datapoints_series ON datapoints (series);
```

`datapoints` is separate from `metrics` because it carries `value2` (the `frac` wanted-replicas) and is the always-current value the Reader reads (not pruned to 7d, not bucketed).

**Entity model classes** (in `DataAccess.Models`): `Host`, `KubernetesService`, `DockerService`, `GpuService`, `K3sService`, `Datapoint`. `MetricPoint`/`Series` move here from Core.

## 2. Collector (Core) — "fetch raw → store"

`PrometheusCollector` keeps all **fetch** code (PromQL, `QueryAsync`, `QueryRange`, `ParseVector/Matrix`, pod→workload joins, `DiskFlt`) and all **backfill** code (`SeriesKeys`, `ResolveSeries`, `Backfill`).

`CollectAsync` is rewritten to:
1. Run the same instant queries.
2. Build **entities** with raw values only — **no** `Metric`/`Status`/`Uptime`/`Detail`/`Label`/`Unit`/`Format`/`Hidden`.
3. Build **datapoints** keyed by the same `{serviceId}:{metricName}` / `system:{name}` keys (including hidden byte-actuals and `value2` for `frac`), so the Reader can read them back.
4. **Persist** entities + datapoints to the `Store` (constructor-injected). The deployment grace state (`last_problem_at`, restart baseline) is computed here and stored as data on the entity.
5. **llamacppTokens**: the cumulative-total logic moves here. It reads the raw session counter, updates the `counters` table (restart-safe), and writes the cumulative total as a datapoint (freezing the last total when llamacpp is down). It no longer mutates a display `Metric`.

What **leaves** the collector: all `Metric(...)` construction, `Status`/`Uptime` derivation, group assembly, overview aggregation, detail-string formatting → all move to the Reader.

## 3. Reader (Api) — derive the display `Snapshot` from the DB

New `SnapshotReader` in **Api**. It reads all entities + current datapoints from the `Store` and reconstructs the **exact** `Snapshot` the collector used to build:
- Same group order (`hosts`, `gpu`, `kubernetes`, `containers`, `k3s`), same service ids/names/descriptions.
- Same metric names/labels/formats/units/hidden/detail (re-expressing every `Metric(...)` call the collector made).
- Same status rules (host disk/cpu ≥95, deployment `last_problem_at` 1-hour grace, gpu, k3s nodes/certs) and `Uptime = 100.0`.
- Same overview aggregation.
- Returns `Snapshot?` (null when no entities yet — first tick pending).

This is a **pure relocation** of the collector's shaping code. The detail-string helpers (`FmtBytes`, `ToGiB`, `cpuDetail`/`ramDetail`/disk `used/total`) move here.

## 4. Controller + service wiring (Api)

- `OverviewController`: `overview`/`services`/`services/{id}` now call the **Reader** (via `Store`) instead of `LatestSnapshot`. `source` still from `CollectorStatus`; `series` still from `Store.ReadMetrics`; `notice` unchanged.
- `CollectorService` tick: `collector.CollectAsync()` (fetch + store) → `status.RecordSuccess()`, or `status.RecordFailure()` on throw. **Drops** `LatestSnapshot` and `PersistSnapshot` (the collector persists). Backfill + prune stay (backfill still writes `metrics` history).
- `LatestSnapshot` is **deleted**.
- DI in `Program.cs`: register the `Store` (already done) and inject it into the Collector; register the Reader; drop `LatestSnapshot`.

## 5. Project references

- `AblStatus.Core.csproj`: **add** `<ProjectReference>` to `AblStatus.DataAccess`.
- `AblStatus.DataAccess.csproj`: **remove** the reference to Core; drop the `using AblStatus.Core.Models` from `Store.cs` (it uses its own `MetricPoint`/`Series` now).
- `AblStatus.Api.csproj`: unchanged (already references both).
- No new packages.

## 6. Cutover

- **Wipe and rebuild**: delete `data/ablstatus.db`; on first run the new schema is created and history re-backfills from Prometheus (24h). The `counters` table resets (llamacpp total re-accumulates from the live session counter) — acceptable for an internal restructure.
- Retention unchanged: 7d prune, 5m bucketing, 24h backfill.

## 7. Verification (no behavior change)

- `dotnet build -c Release` compiles.
- Run the **current** build against the real Prometheus; snapshot `GET /api/v1/overview`, `/source`, `/services`, `/services/{id}`, `/series?series=...&since=24h&step=5m`, `/notice`.
- Run the **new** build; capture the same endpoints.
- **Diff** the JSON — must be identical modulo `updatedAt`/timestamps and the backfill window.
- Confirm the frontend renders identically (groups, cards, charts, tooltips, statuses).

## Frontend contract (must stay byte-for-byte identical)

- `GET /api/v1/overview` → `{ overview, services, source }`
- `GET /api/v1/source` → `{ collector, reachable, stale, lastSuccessAt, lastAttemptAt, lastError, intervalSeconds }`
- `GET /api/v1/services`, `/services/{id}`
- `GET /api/v1/series?series=<names>&since=<dur>&step=5m` → `{ series: [{ name, points: [{t,v}] }] }`
- `GET /api/v1/notice`
- camelCase + null-ignoring JSON, `Status` enum → lower-case string, `Metric.Format` vocabulary (pct/num/ms/s/w/c/d/reqs/bytes/gib/cores/tokens/frac), `Hidden` metrics persisted but not rendered.
