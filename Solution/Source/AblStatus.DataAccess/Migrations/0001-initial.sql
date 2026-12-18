PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

-- ── docker-compose services ──────────────────────────────────────────────
-- Identity: (host, container) — host is the raw cAdvisor instance (hostname),
-- container is the compose service name. One row per tick (fetched_at = tick
-- time); series are bucketed to 5-minute windows and averaged at read time.
-- restarts: not stored — derived from 'recreate' events (SUM of counters).
CREATE TABLE IF NOT EXISTS "docker-compose-services" (
    host            TEXT NOT NULL,
    container       TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    cpu_utilization REAL,
    ram_utilization REAL,
    PRIMARY KEY (host, container, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_docker_services_fetched_at ON "docker-compose-services"(fetched_at);

-- ── kubernetes workloads ─────────────────────────────────────────────────
-- Identity: (namespace, workload) — workload is the Deployment name (resolved
-- from ReplicaSet) or StatefulSet name. One row per tick; series bucketed to
-- 5-minute windows and averaged at read time.
-- restarts: not stored — derived from 'restart' events (SUM of counters).
CREATE TABLE IF NOT EXISTS "kubernetes-services" (
    namespace        TEXT NOT NULL,
    workload         TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    replicas_desired INTEGER,
    replicas_ready   INTEGER,
    cpu_utilization  REAL,
    ram_utilization  REAL,
    PRIMARY KEY (namespace, workload, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_k8s_services_fetched_at ON "kubernetes-services"(fetched_at);

-- ── hosts ────────────────────────────────────────────────────────────────
-- Identity: host (display hostname). One row per tick; series bucketed to
-- 5-minute windows and averaged at read time.
CREATE TABLE IF NOT EXISTS hosts (
    host            TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    cpu_utilization REAL,   -- 0-100 %, "<host>:cpu"
    cpu_cores       REAL,   -- cores in use, "system:cpuByHost:<host>"
    cpu_total_cores REAL,   -- total cores, "system:cpuTotalByHost:<host>"
    ram_total_bytes REAL,   -- "system:ramTotalByHost:<host>"
    ram_used_bytes  REAL,   -- "system:ramByHost:<host>"; "<host>:ram" = used/total*100
    PRIMARY KEY (host, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_hosts_fetched_at ON hosts(fetched_at);

-- ── disks ────────────────────────────────────────────────────────────────
-- Identity: (host, mount). One row per tick; series bucketed to 5-minute
-- windows and averaged at read time.
CREATE TABLE IF NOT EXISTS disks (
    host        TEXT NOT NULL,
    mount       TEXT NOT NULL,
    fetched_at  TIMESTAMP NOT NULL,
    total_bytes REAL,
    used_bytes  REAL,   -- "<host>:disk" = used/total*100
    PRIMARY KEY (host, mount, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_disks_fetched_at ON disks(fetched_at);

-- ── gpus ─────────────────────────────────────────────────────────────────
-- Identity: (host, gpu). One row per tick, full history (util, vram, temp,
-- power) — same shape as the other bucketed tables.
CREATE TABLE IF NOT EXISTS gpus (
    host             TEXT NOT NULL,
    gpu              TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    utilization      REAL,
    vram_total_bytes REAL,
    vram_used_bytes  REAL,
    temperature      REAL,
    power_watts      REAL,
    PRIMARY KEY (host, gpu, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_gpus_fetched_at ON gpus(fetched_at);

-- ── tokens ───────────────────────────────────────────────────────────────
-- Identity: name (the supplier's container name, e.g. "llama-server"). One row
-- per tick per supplier. The overview cell sums each supplier's latest total.
-- total_tokens: monotonically increasing (handles supplier restart/shrink).
-- reported_tokens: raw value reported by the supplier this fetch.
CREATE TABLE IF NOT EXISTS tokens (
    name             TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    total_tokens     INTEGER,
    reported_tokens  INTEGER,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_tokens_fetched_at ON tokens(fetched_at);

-- ── k3s cluster ──────────────────────────────────────────────────────────
-- Not keyed (only ever one cluster). One row per tick, pruned after the
-- configured retention window (AblStatus:PruneAfter).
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
-- Discrete changes, append-only. Identity mirrors the wide tables:
--   kind 'host'   → entity = host name
--   kind 'k8s'    → entity = workload name (namespace implicit; names are
--                   unique across namespaces)
--   kind 'docker' → entity = container name, host = host name
--   kind 'k3s'    → entity = 'k3s', host NULL
-- PK includes (occurred_at, type) so a restart and a scale at the same
-- timestamp do not collide. counter: restart/recreate = delta count;
-- scale = new targeted count (k8s spec / k3s node count); host-restart = 1.
-- host is NOT NULL (defaults to '') so the PK stays unique: SQLite treats NULLs
-- in a PK as distinct, which would break INSERT OR IGNORE idempotency for the
-- non-docker kinds (k8s/host/k3s) that carry no host.
CREATE TABLE IF NOT EXISTS events (
    entity      TEXT NOT NULL,
    kind        TEXT NOT NULL,   -- 'host' | 'k8s' | 'docker' | 'k3s'
    host        TEXT NOT NULL DEFAULT '',
    occurred_at TIMESTAMP NOT NULL,
    type        TEXT NOT NULL,   -- 'restart' | 'recreate' | 'scale' | 'host-restart'
    counter     INTEGER NOT NULL,
    PRIMARY KEY (entity, kind, host, occurred_at, type)
);
CREATE INDEX IF NOT EXISTS idx_events_entity_occurred ON events(entity, kind, occurred_at);
CREATE INDEX IF NOT EXISTS idx_events_occurred_at ON events(occurred_at);
