# ablstatus

A self-hosted homelab status dashboard, displaying data provided by Prometheus.

This project is pure vibe-coded slop, no code in this repository should be trusted.

## Solution layout

The code follows the same `Solution/Source/*` conventions as the `ablapi`
project.

| Project | Responsibility |
|---|---|
| `AblStatus.Core` | Domain models (`Service`, `Group`, `Overview`, `Snapshot`, `Notice`, `Series`, `MetricPoint`), the **`ICollector`** interface, and the `PrometheusCollector`. |
| `AblStatus.DataAccess` | SQLite persistence: `0001-initial.sql` migration (DbUp), the `Store` (metric time-series with pruning). |
| `AblStatus.Api` | The ASP.NET app: configuration, the background `CollectorService`, the read-only API controllers, the file-backed notice banner, and the embedded frontend in `wwwroot/`. |

```
Solution/
  AblStatus.slnx
  Source/
    AblStatus.Core/
      Models/          Status, Metric, Service, Notice
      Collectors/      ICollector, PrometheusCollector, ActiveServices
    AblStatus.DataAccess/
      Migrations/      0001-initial.sql
      DbMigrationHandler.cs
      Store.cs
    AblStatus.Api/
      Program.cs
      Configuration/   AblStatusOptions
      Services/        CollectorService, CyclicBackgroundService, CollectorStatus, NoticeFile, PruneService, SnapshotReader
      Controllers/     OverviewController, StatusController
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
| `ABLSTATUS_PRUNE_AFTER` | `7d` | Delete metric points older than this. The dashboard's rolling windows (uptime, restart counters, energy card, chart range buttons) span exactly this duration. Must be at least `24h` — the app refuses to start otherwise. |
| `ABLSTATUS_RESTART_GRACE` | `1h` | How long a service stays `degraded` after a detected restart/scale (k8s) or recreate (docker) event. |
| `ABLSTATUS_PROMETHEUS_URL` | `` | Prometheus-compatible query endpoint. |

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
  whenever the start time changes between ticks.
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

---

## Healthchecks (container labels)

Services opt into active health probing with a single container label. The
collector discovers every labelled container/pod through cAdvisor, probes it
once per tick, and stores a heartbeat per success — that heartbeat drives the
service's `down` detection, its rolling uptime % and its latency metric.

### The label

| | |
|---|---|
| Label key | `healthcheck.ablstatus.url` |
| Label value | the service's **base URL** — scheme + host (optionally port), no path, e.g. `https://jellyfin.example` or `http://10.0.0.5:8096` |

cAdvisor exposes container labels with a `container_label_` prefix and
converts dots to underscores, so the label is discovered in Prometheus as
`container_label_healthcheck_ablstatus_url` (on both the docker and the
kubelet cAdvisor jobs — a container/pod without the label is simply not
probed).

**Docker** — labels are fixed at container creation, so a recreate is needed:

```yaml
services:
  jellyfin:
    labels:
      healthcheck.ablstatus.url: "https://jellyfin.example"
```

**Kubernetes** — put it on the pod template's labels; a rollout is needed:

```yaml
      labels:
        healthcheck.ablstatus.url: "https://app.example"
```

### What the service must serve

The collector appends the probe path to the label value:

| Probed entity | Endpoint |
|---|---|
| Regular docker container | `<base-url>/ablstatus-health/backend` |
| `mtls-sidecar-<name>` container | `/ablstatus-health/sidecar` (the sidecar itself) **and** `/ablstatus-health/backend` (the backend it fronts, reported as entity `<name>`) |
| Kubernetes pod | `<base-url>/ablstatus-health/backend` |

The endpoint must answer **2xx within 1 s** (the probe timeout). Any other
status, connection error or timeout silently writes no heartbeat for that
tick — nothing is persisted on failure.

### How detection and status work

1. **Discovery** — every tick the collector queries cAdvisor for containers
   with a non-empty `container_label_healthcheck_ablstatus_url`:
   - **docker**: `job=~"cadvisor-docker(-fith)?"` — one probe per labelled
     container, keyed by container name + host instance.
   - **kubernetes**: `job="kubelet-cadvisor"` — one probe per labelled pod,
     but the identity is the **owning workload** (deployment/statefulset,
     resolved via `kube_pod_info`), so the workload is up as soon as any
     replica answers. Bare pods without a workload owner are not probed.
2. **Probing** — plain `GET` with a hard 1 s timeout; 2xx = up. Only
   successes become heartbeat rows (with the measured latency).
3. **Status** — a probed service is forced `down` when its last successful
   heartbeat is older than two collection intervals (default 60 s),
   overriding the metric-derived status. It also gains a rolling **uptime %**
   (successful ticks ÷ expected ticks over the retention window) and a
   **latency** metric. Unlabelled services keep their derived status and
   show `-` for uptime.

> The probe runs **from the ablstatus host**, so the base URL must be
> reachable from there — through the same tunnel described in *Keeping it
> reachable when the homelab is down* if the service lives in the homelab.

### Adding a healthcheck — checklist

1. Serve `GET <base-url>/ablstatus-health/backend` returning 200 while the
   service is ready (plus `/ablstatus-health/sidecar` if it is an
   `mtls-sidecar-*` container).
2. Set `healthcheck.ablstatus.url` on the container (compose `labels:`) or
   pod (template `labels:`), then recreate/rollout so cAdvisor picks the
   label up.
3. Make sure the base URL is reachable from the ablstatus host.
4. Verify: the service page gains an uptime % and a latency card, and
   Prometheus has `container_label_healthcheck_ablstatus_url!=""` for the
   container/pod.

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

- **One image, one SQLite file.** Back up the `/data` volume to preserve
  metric history. The notice file is separate and not backed up here.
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
