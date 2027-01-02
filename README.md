# ablstatus

A self-hosted homelab status dashboard, displaying data provided by Prometheus.

This project is pure vibe-coded slop, no code in this repository should be trusted.

## Solution layout

The code follows the same `Solution/Source/*` conventions as the `ablapi`
project.

| Project | Responsibility |
|---|---|
| `AblStatus.Core` | Domain models (`Service`, `Group`, `Overview`, `Snapshot`, `Notice`, `Series`, `MetricPoint`), the **`ICollector`** interface, the `PrometheusCollector`, and the runtime configuration (`AblStatusOptions`). |
| `AblStatus.DataAccess` | SQLite persistence: `0001-initial.sql` migration (DbUp), the `Store` (metric time-series with pruning). |
| `AblStatus.Api` | The ASP.NET app: the background `CollectorService`, the read-only API controllers, the file-backed notice banner, and the embedded frontend in `wwwroot/`. |

```
Solution/
  AblStatus.slnx
  Source/
    AblStatus.Core/
      Models/          Status, Metric, Service, Notice
      Collectors/      ICollector, PrometheusCollector, ActiveServices
      Configuration/   AblStatusOptions
    AblStatus.DataAccess/
      Migrations/      0001-initial.sql
      DbMigrationHandler.cs
      Store.cs
    AblStatus.Api/
      Program.cs
      Services/        CollectorService, CyclicBackgroundService, CollectorStatus, InMemoryCache, LokiClient, NoticeFile, PruneService, SnapshotReader
      Controllers/     OverviewController, LogsController, StatusController
      wwwroot/         index.html, service.html, js/, css/
      Dockerfile
      appsettings.json
```

---

## Quick start

### With Docker (recommended)

```sh
# build the image
docker build -f Solution/Source/AblStatus.Api/Dockerfile -t ablstatus:dev Solution/

# run it
docker run --rm -p 8080:8080 ablstatus:dev
```

Or with the provided compose file:

```sh
cp .env.example .env      # set ABLSTATUS_PROMETHEUS_URL
docker compose up --build
```

Open <http://localhost:8080> for the overview.

### Without Docker

```sh
cd Solution
dotnet run --project Source/AblStatus.Api -c Release \
  --urls http://localhost:8080
```

### Configuration (environment variables)

All settings are read from the `AblStatus` section of `appsettings.json`, with
these environment variables taking precedence:

| Variable | Default | Description |
|---|---|---|
| `ABLSTATUS_INTERVAL` | `30s` | How often the collector refreshes the snapshot. |
| `ABLSTATUS_PRUNE_AFTER` | `7d` | Delete metric points older than this. The dashboard's rolling windows (uptime, energy card, chart range buttons, event list) span exactly this duration. Must be at least `24h` — the app refuses to start otherwise. |
| `ABLSTATUS_RESTART_GRACE` | `1h` | How long a service stays `degraded` after a detected restart/scale (k8s) or recreate (docker) event. |
| `ABLSTATUS_PROMETHEUS_URL` | `` | Prometheus-compatible query endpoint. |
| `ABLSTATUS_LOKI_URL` | `` | Loki endpoint for the service page's log frequency chart, log list, and live tail. Empty disables the logs features. |

The SQLite database path is hard-coded to `/data/ablstatus.db` (the container's
data volume). The status banner file is hard-coded to `/data/notice.json`.

The container runs as the non-root `app` user (UID 1654), and Docker bind
mounts take their ownership from the host — so the `./data` directory must be
writable by UID 1654 before the container starts. Create it once:

```sh
mkdir -p data && chmod 777 data
```

`777` lets the app write the SQLite DB *and* lets your host user write
`notice.json` directly. (If you'd rather not use `777`, `chown 1654:1654 data`
and update the banner via `docker exec` instead.)

Durations are single-segment strings (`30s`, `5m`, `24h`, `7d`, `1.5h`).

---

## Architecture

```
                  ┌─────────────────────────────────────────────┐
                  │                ablstatus                    │
                  │                                             │
    browser ───►  │  ASP.NET (Kestrel)                          │
                  │   ├── /            Overview page (SPA)      │
                  │   ├── /service/:id  Service detail page     │
                  │   └── /api/v1/...  JSON API (read-only)     │
                  │                                             │
                  │  ┌──────────────┐   ┌────────────────────┐  │
                  │  │ Controllers  │   │ ICollector         │  │
                  │  │  • latest    │◄──┤  (interface)       │  │
                  │  │  • handlers  │   │  └─ Prometheus     │  │
                  │  └──────┬───────┘   └────────────────────┘  │
                  │         │                                   │
                  │  ┌──────▼───────┐   ┌────────────────────┐  │
                  │  │ Store        │   │ NoticeFile         │  │
                  │  │ (SQLite)     │   │ /data/notice.json  │  │
                  │  └──────────────┘   └────────────────────┘  │
                  └─────────────────────────────────────────────┘
```

### Data flow

1. On startup the `CollectorService` (a `CyclicBackgroundService`) performs its
   first collection immediately, so charts start populating without waiting
   for an interval to elapse.
2. A background loop then re-collects every `ABLSTATUS_INTERVAL` and persists
   one point per metric at the current 5-minute bucket (idempotent — repeated
   ticks in a bucket overwrite).
3. The public API reads the latest bucketed rows from SQLite on every request
   (`SnapshotReader`); charts read from the same tables. Only the entities
   reported by the **last successful fetch** are displayed — an in-memory
   `ActiveServices` registry (updated by the collector after each persisted
   tick) hides entities that are no longer reported, e.g. deleted services.
   Their history stays in the database, so a service that comes back
   reappears with its data intact; a failed fetch keeps the last good set.
4. Metric points older than `ABLSTATUS_PRUNE_AFTER` are pruned by a dedicated
   `PruneService`, which runs once at startup and then exactly once per day.
5. The status banner is read from the mounted `/data/notice.json` file on
   every `GET /api/v1/notice` request; the file is hot-reloaded when its
   content changes.

### Status model

Each service has a `Status` of `up` / `degraded` / `down` / `unknown`. A group's
status is the worst of its members; the overall status is the worst across all
services. The status banner carries its own status that tints the banner.

A service the last successful fetch no longer reports (e.g. deleted) is hidden
from the overview and the services list, but `GET /api/v1/services/{id}` still
returns it — with its last stored data and `status: "deleted"` — so the detail
page stays reachable by direct link.

### JSON contract

The API serialises exactly what the frontend expects:

- `MetricPoint` → `{"t": "<RFC3339>", "v": <double>}`.
- Enums → lowercase strings (`"up"`, `"degraded"`, ...).
- `Overview` → camelCase (`totalServices`, `avgUptime`, `overallStatus`,
  `updatedAt`, `systemMetrics`, ...).
- `GET /api/v1/notice` → the active notice object, or a JSON `null` body (200)
  when none is set.

---

## Data source

The dashboard is source-agnostic: everything (API, auth, store, UI) works off
the **`ICollector`** interface. `AblStatus.Core` ships one collector:

- **`PrometheusCollector`** — live data from a Prometheus-compatible query
  endpoint. Point `ABLSTATUS_PROMETHEUS_URL` at your Prometheus.

### Prometheus collector

Set the URL and the dashboard renders your real resources:

```sh
ABLSTATUS_PROMETHEUS_URL=<yoururl>
```

The collector queries the endpoint's `/api/v1/query` (instant) and
`/api/v1/query_range` (history) and maps the results into the
`Snapshot`/`Service`/`Metric` model. The frontend is
**metric-generic** — it renders a stat card, a table column and a chart for
whatever `Name`/`Label`/`Format` each metric carries, so no UI change is needed
for new metrics.

It produces five groups:

| Group | Services | Metrics (series key → display) |
|---|---|---|
| `hosts` | one per node-exporter `instance` | `cpu`, `ram`, `disk` (%) |
| `kubernetes` | one per `kube_deployment_*` deployment and `kube_statefulset_*` statefulset | `replicas`, `replicasSpec`, `restarts` |
| `containers` | one per Docker container on **both** hosts (cAdvisor, keyed by `instance` + `name`) | `cpu` (cores), `ram` (bytes), `restarts` |
| `gpu` | the GPU | `util`, `vram`, `temp`, `power` |
| `k3s` | the cluster | `nodes`, `etcdSnapshot`, `certDays` |

System-level metrics (the overview stat cards + activity chart) are
`system:cpu` (cluster CPU, average across hosts) and `system:gpuUtil`.

Service status is derived from the metric values: a k8s workload is
`degraded` when replicas are short, a container shows `degraded` for
`ABLSTATUS_RESTART_GRACE` (default 1h) after a detected recreate, mirroring
the k8s grace rule. Labelled services additionally get active down
detection via health probes — see [Healthchecks](#healthchecks-container-labels).

**History.** Nothing is seeded retroactively: charts start empty and fill up
from the first tick, with one point per metric persisted at the current
5-minute bucket.

**Label caveats** (verified against the live endpoint):

- Per-deployment **CPU/RAM** is not reliably mappable — cAdvisor's docker
  series carry no `pod`/`deployment` label, so deployments show status
  (`replicas` vs `replicasSpec`) + `restarts` only. Per-container CPU/RAM with
  readable names lives in the separate `containers` group.
- The `containers` group covers **both** hosts via
  `job=~"cadvisor-docker(-fith)?"` (ainz + fith) and is keyed by
  `instance` + `name`. A container name that is unique across hosts keeps a
  plain `name` id (e.g. `jellyfin`); a name that exists on more than one host
  gets an `instance+name` id (e.g. `fith+cadvisor`) so its series never mix.
- **Restart history** accumulates via ticks: k8s restarts come from a monotonic
  counter with no `deployment` label to range-query, and container restarts
  are *derived* — cAdvisor exposes no docker restart counter, only the
  `container_start_time_seconds` gauge, so the collector increments the count
  whenever the start time changes between ticks. The displayed restart counter
  ("Restarts (24h)" — overview column + service card) counts only events from
  the last 24h; the service page lists all retained events above its charts.
- **Container restart state is durable across `compose down && up`**: the
  cumulative count and last-seen start time live in the `counters` table keyed
  by container id, so a container that is stopped and recreated with the same
  name keeps its count (and registers one restart). A name change re-baselines
  at 0. Restarts while the dashboard is down collapse into one detected change.

### The `ICollector` interface

A collector produces a point-in-time `Snapshot` (overview + flat service list):

```csharp
public interface ICollector
{
    string Name { get; }
    Task<Snapshot> CollectAsync(CancellationToken ct = default);
}
```

`PrometheusCollector` implements `ICollector`. It is registered directly in `Program.cs`:

```csharp
builder.Services.AddSingleton<ICollector>(sp => new PrometheusCollector(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("prometheus"),
    options.PrometheusUrl));
```

### Keeping it reachable when the homelab is down

Because `ablstatus` lives **outside** the homelab, the Prometheus endpoint must
be reachable through a tunnel that survives a full homelab outage. A
`tailscale` / `wg` mesh or an SSH reverse tunnel from the homelab to the
always-up host works well:

```
 homelab prometheus  ──(tailscale/ssh, encrypted)──►  always-up host:ablstatus
```

The tunnel dials **out** from the homelab, so no inbound firewall rule is
needed. If the tunnel (or Prometheus itself) goes down, the collector keeps
serving the **last good snapshot** — the UI renders a sticky
"Data source unreachable — showing last cached data" banner (driven by
`GET /api/v1/source`, which reports `stale` once the last successful
collection is older than two intervals) so "no data for 10 minutes" is
visible rather than silently showing old green.

> A future in-cluster **agent** (Kubernetes API + HTTP probes exposing a single
> `GET /snapshot`) is also a valid alternative to the Prometheus path; it would
> plug in as another `ICollector` implementation.

### Loki logs

With `ABLSTATUS_LOKI_URL` set, the service detail page gains a logs section
below the charts: a frequency chart (following the range picker) and a log
stream — the last 50 lines per container, newest at the bottom, opened at
the newest line. Scrolling to the top of the loaded range loads the next
older page (infinite scroll, limited only by Loki's query window); loaded
lines accumulate client-side. A live tail (Loki's `/loki/api/v1/tail`
WebSocket, relayed to the browser as SSE with automatic reconnect) appends
new lines.
Lines are colour-coded by Loki's `detected_level`. The total line count and
current rate appear as **Total log lines** / **Logs rate** cards in the top
stats row.

The selector right of the search box restricts the log list and the live tail
to one container of the service (Loki's `container_name` label — the
workload's containers for kubernetes, the container's own name for docker,
whatever the journal streams carry for hosts); **all** (the default) shows
every matching stream. The filtering happens in the browser over the loaded
lines — switching containers never re-queries Loki, and older pages still
load on scroll. The frequency chart and the total/rate cards stay
service-level and ignore the selector.

The search box in the Logs panel filters the log list and the live tail —
the filtering happens in Loki, not in the browser. By default the term is a
literal, case-sensitive substring (`|= "term"`); the `.*` toggle switches to
a regular expression (RE2, `|~`) and `Aa` to case-insensitive matching
(`(?i)`). The search runs automatically 1s after typing stops, or
immediately via Enter / the search button; the ⓘ button lists the supported
options. The frequency chart and the total/rate cards stay service-level and
are not affected by the search.

All Loki traffic is proxied through the API; logs are never stored in SQLite.
The stream selector per service type:

| Service | Selector |
|---|---|
| docker container | `{container_name="NAME", source=~".+-docker"}` (plus `instance="HOST"` for host-disambiguated `host+name` ids) |
| kubernetes workload | `{job="loki.source.kubernetes.pods", pod=~"NAME-<hash>-<suffix>\|NAME-<ordinal>"}` — all containers of the workload's pods, sidecars included |
| host | `{job="loki.source.journal.journal", instance="HOST"}` |

The `gpu` and `k3s` aggregates have no logs. Loki's max query range (30d on the
reference instance) bounds how far back "Load older" can page.

---

## Healthchecks (labels / annotations)

Services opt into active health probing with a healthcheck key: a **container
label** for docker, a **pod annotation** for Kubernetes — K8s label values may
not contain the `:` and `/` a URL needs, so annotations (arbitrary strings) are
used there. The collector discovers every labelled container / annotated pod,
probes it once per tick, and stores a heartbeat per success — that heartbeat
drives the service's `down` detection, its rolling uptime % and its latency
metric. The `syncwith` key is the exception: it opts out of probing — the
service displays the status, uptime % and latency of another service instead.

### The healthcheck keys

| Key | Value | Purpose |
|---|---|---|
| `healthcheck.ablstatus.url` | the service's **base URL** — scheme + host (optionally port), no path, e.g. `https://jellyfin.example` or `http://10.0.0.5:8096` | The collector appends `/ablstatus-health/backend` (or the sidecar endpoints) to it. |
| `healthcheck.ablstatus.fullurl` | a **complete** URL including subpath, e.g. `https://couchdb.example/_up` | Probed **as-is** — nothing is appended. Takes precedence over `url` and bypasses the sidecar dual-probe (a sidecar carrying `fullurl` is probed once, as a normal service). |
| `healthcheck.ablstatus.expectedstatus` | comma-separated status codes / `Nxx` wildcards, e.g. `401` or `2xx,404` | Which response codes count as "up". Defaults to `2xx` when absent. Malformed tokens are logged and ignored; if nothing valid remains it falls back to `2xx`. |
| `healthcheck.ablstatus.syncwith` | the name of another service on this dashboard, e.g. `ablapi` | The service displays the referenced service's **status, uptime % and latency** (its own infrastructure metrics are unaffected). Resolved at display time — no probe runs and nothing is stored for the synced service. Mutually exclusive with `url`/`fullurl` (see below). |

A container/pod is probed when it carries `url` **or** `fullurl`;
`expectedstatus` alone does not trigger a probe. Setting both `url` and
`fullurl` is undefined behavior — the collector logs a warning and probes
`fullurl` only. `syncwith` is a separate, non-probing mode: the entity is
discovered (so the relationship reaches the dashboard) but never probed. It
is mutually exclusive with `url`/`fullurl` — when both are set the collector
logs a warning, probes the URL as usual and ignores `syncwith`.

`syncwith` mirrors the referenced service's **health display** — status,
rolling uptime % and probe latency (stat card and chart) — onto the synced
service, at display time only: the relationship is passed in-memory from the
collector to the reader each tick and is never persisted. The mirror is a
single hop — the target's own computed values are used, so chains and cycles
are never followed — and the synced service keeps its own values when the
target is missing or references itself. Its own infrastructure metrics
(replicas, CPU, RAM, restarts) are unaffected. Removing the annotation stops
the mirror on the next successful tick; after an app restart the mirror is
inactive until the first tick lands.

How the keys reach Prometheus differs per platform:

- **Docker** — cAdvisor exposes container labels with a `container_label_`
  prefix (dots → underscores), so they appear as
  `container_label_healthcheck_ablstatus_url` etc. on the docker cAdvisor job.
- **Kubernetes** — annotations are only exported when opted in. Add the keys to
  kube-state-metrics' `--metric-annotations-allowlist` (e.g.
  `pods=[healthcheck.ablstatus.fullurl,healthcheck.ablstatus.expectedstatus,healthcheck.ablstatus.syncwith]`)
  and they surface as `kube_pod_annotations` series with one label per allowed
  annotation: `annotation_healthcheck_ablstatus_fullurl` etc. (dots →
  underscores). Without the allowlist entry the pod is simply not probed (or
  synced).

**Docker** — labels are fixed at container creation, so a recreate is needed:

```yaml
services:
  jellyfin:
    labels:
      healthcheck.ablstatus.url: "https://jellyfin.example"
  couchdb:
    labels:
      healthcheck.ablstatus.fullurl: "https://couchdb.example/_up"
      healthcheck.ablstatus.expectedstatus: "401"
  edge-proxy:
    labels:
      healthcheck.ablstatus.syncwith: "ablapi"
```

**Kubernetes** — put them on the pod template's **annotations** (not labels —
label values reject URLs); a rollout is needed:

```yaml
      annotations:
        healthcheck.ablstatus.fullurl: "https://couchdb.example/_up"
        healthcheck.ablstatus.expectedstatus: "401"
        # …or, to mirror another service's status instead of probing:
        # healthcheck.ablstatus.syncwith: "ablapi"
```

### What the service must serve

With `url`, the collector appends the probe path to the base URL:

| Probed entity | Endpoint |
|---|---|
| Regular docker container | `<base-url>/ablstatus-health/backend` |
| `mtls-sidecar-<name>` container | `/ablstatus-health/sidecar` (the sidecar itself) **and** `/ablstatus-health/backend` (the backend it fronts, reported as entity `<name>`) |
| Kubernetes pod | `<base-url>/ablstatus-health/backend` |

With `fullurl`, the collector probes that exact URL — the service does **not**
need to serve `/ablstatus-health/*`. This is the option for services that can't
expose an unauthenticated health endpoint (e.g. CouchDB, which answers `401` to
every unauthenticated request, including `/_up`): point `fullurl` at any real
endpoint and set `expectedstatus` to the code that proves the service is
answering — CouchDB's `401` means "up", while a connection error or a 5xx from
the proxy still means "down".

The endpoint must answer with an **expected status within 5 s** (the probe
timeout) — `2xx` by default, or whatever `expectedstatus` allows. Any other
status, connection error or timeout silently writes no heartbeat for that tick —
nothing is persisted on failure.

### How detection and status work

1. **Discovery** — every tick the collector queries Prometheus:
   - **docker**: cAdvisor for containers with a non-empty
     `container_label_healthcheck_ablstatus_url`,
     `container_label_healthcheck_ablstatus_fullurl` **or**
     `container_label_healthcheck_ablstatus_syncwith`
     (`job=~"cadvisor-docker(-fith)?"`) — one probe per labelled container,
     keyed by container name + host instance; `syncwith` containers are
     discovered for status mirroring only (no probe).
   - **kubernetes**: `kube_pod_annotations` for pods with a non-empty
     `annotation_healthcheck_ablstatus_url`,
     `annotation_healthcheck_ablstatus_fullurl` **or**
     `annotation_healthcheck_ablstatus_syncwith` — one probe per annotated
     pod, but the identity is the **owning workload** (deployment/statefulset,
     resolved via `kube_pod_info`), so the workload is up as soon as any
     replica answers. Bare pods without a workload owner are not probed (and
     not synced); a `syncwith` annotation mirrors the owning workload's status.
2. **Probing** — plain `GET` with a hard 5 s timeout; an expected status = up.
   Only successes become heartbeat rows (with the measured latency).
3. **Status** — a probed service is forced `down` when its last successful
   heartbeat is older than two collection intervals (default 60 s),
   overriding the metric-derived status. It also gains a rolling **uptime %**
   (successful ticks ÷ expected ticks over a window that starts at the
   service's first recorded heartbeat, clamped to the retention period — so
   newly added services don't start at 0%) and a **latency** metric.
   Unlabelled services keep their derived status and show `-` for uptime.
4. **Sync** — a service carrying `syncwith` displays the referenced service's
   status, uptime % and latency instead of its own (see [The healthcheck
   keys](#the-healthcheck-keys)); the mirror is applied when the snapshot is
   read, so group and overall statuses reflect it too.

> The probe runs **from the ablstatus host**, so the base URL must be
> reachable from there — through the same tunnel described in *Keeping it
> reachable when the homelab is down* if the service lives in the homelab.

### Adding a healthcheck — checklist

1. Serve `GET <base-url>/ablstatus-health/backend` returning 200 while the
   service is ready (plus `/ablstatus-health/sidecar` if it is an
   `mtls-sidecar-*` container) — **or**, if the service can't expose an
   unauthenticated health endpoint, pick any real endpoint and use `fullurl`
   + `expectedstatus` instead — **or** set `syncwith` to mirror another
   service's status (no endpoint or probe needed).
2. Set the key(s) on the container (compose `labels:`) or pod (template
   `annotations:` — Kubernetes label values can't hold a URL), then
   recreate/rollout. On Kubernetes the keys must also be in kube-state-metrics'
   `--metric-annotations-allowlist`, or they never reach Prometheus.
3. Make sure the URL is reachable from the ablstatus host.
4. Verify: the service page gains an uptime % and a latency card, and
   Prometheus carries the key for the container/pod —
   `container_label_healthcheck_ablstatus_url!=""` (docker) or a
   `kube_pod_annotations` series with an `annotation_healthcheck_ablstatus_*`
   label (kubernetes).

---

## API reference

Public:

| Method | Path | Description |
|---|---|---|
| GET | `/healthz` | Liveness. |
| GET | `/api/v1/overview` | `{ overview, services, source }` — the current snapshot plus data-source health. `overview`/`services` are `null`/`[]` until the first tick succeeds. |
| GET | `/api/v1/source` | Data-source health: `{ collector, reachable, stale, lastSuccessAt, lastAttemptAt, lastError, intervalSeconds }`. `stale` is true when the last successful collection is older than two intervals (or never succeeded) — the UI's "cached data" banner signal. |
| GET | `/api/v1/services` | Flat list of services. |
| GET | `/api/v1/services/{id}` | One service. Deleted services are returned with their last stored data and `status: "deleted"`; ids never seen return 404. |
| GET | `/api/v1/services/{id}/events?limit=N` | The service's events (restarts, recreates, scales, host restarts), newest first: `{ events: [{ type, occurredAt, counter }] }`. Ids with no events return an empty list. |
| GET | `/api/v1/services/{id}/logs?limit=N&before=TS&q=TERM&regex=bool&ci=bool&container=NAME` | Recent Loki log lines, newest first: `{ lines: [{ ts, line, container, level }], hasMore }`. `before` (a `ts` value or RFC3339) pages backwards; `q` is the search term — substring by default, `regex=true` switches Loki to a regular expression (`|~`, RE2), `ci=true` to case-insensitive matching (`(?i)`); `container` restricts the lines to one container of the service (the detail page pages each container separately). Proxied to Loki; 503 when `ABLSTATUS_LOKI_URL` is unset. |
| GET | `/api/v1/services/{id}/logs/stats?since=24h&step=5m` | Log frequency for the detail-page chart: `{ points: [{ t, v }], total }` via `count_over_time`. |
| GET | `/api/v1/services/{id}/logs/containers` | The service's containers: `{ containers: [...] }` — the distinct `container_name` values across the service's Loki streams. |
| GET | `/api/v1/services/{id}/logs/tail?q=TERM&regex=bool&ci=bool` | Live tail as Server-Sent Events, relaying Loki's `/loki/api/v1/tail` WebSocket frames with automatic reconnect. Applies the same search params as the logs endpoint. |
| GET | `/api/v1/series?series=NAME&since=24h&step=5m` | Historical points. `since` accepts a duration (`24h`, `7d`) or RFC3339. Series names are free-form `<service>:<metric>` (e.g. `ainz:cpu`, `gpu:util`, `cdn:replicas`, `jellyfin:ram`) or `system:<metric>` (e.g. `system:cpu`). |
| GET | `/api/v1/notice` | The status banner from the mounted notice file, or `null`. |

Errors are returned as `{"error": "<message>"}` with the appropriate 4xx status.

### Status banner

The banner is driven by a mounted JSON file at `/data/notice.json` (path
hard-coded). Create the file to show a banner, delete it to hide one. The file
is hot-reloaded — a changed file is picked up on the next
`GET /api/v1/notice` request, no restart needed.

```json
{ "message": "Maintenance window until 18:00", "status": "degraded" }
```

`message` is required; `status` is optional (`up` / `degraded` / `down`,
defaults to `degraded`). A missing, empty, or invalid file shows no banner.

---

## Deployment notes

- **One image, one SQLite file.** The database uses SQLite's rollback journal,
  so `/data` holds a single `ablstatus.db` — no WAL/SHM side files. A copy taken
  between writes is fully consistent; one landing mid-write can be stale or,
  rarely, torn (the live database is never affected). For a guaranteed-consistent
  snapshot use `sqlite3 .backup`. Back up the `/data` volume to preserve metric
  history. The notice file is separate and not backed up here.
- The container runs as the non-root `app` user (UID 1654). Bind mounts take
  host ownership, so pre-create `./data` writable by UID 1654
  (`mkdir -p data && chmod 777 data`) before the first start.
- Put it behind TLS (Caddy/nginx) in production. The API is same-origin by
  default; CORS is permissive only when an `Origin` header is present (for the
  tunnel/iframe case).

## What is intentionally not here yet

- Additional collectors — `prometheus` ships in `AblStatus.Core`; see
  *Data source*.
- Alerting (webhook/notify on status change) — natural next step once a real
  collector reports `down`.
- Per-service SLA/uptime history beyond the stored metric points.
