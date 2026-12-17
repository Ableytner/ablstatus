PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

-- ── docker-compose services ──────────────────────────────────────────────
-- Key: "instance:service name"  (e.g. "ainz:ollama") — instance is the raw
-- cAdvisor instance (hostname). One row per tick (fetched_at = tick time);
-- series are bucketed to 5-minute windows and averaged at read time.
-- restarts: not stored — derived from 'recreate' events (SUM of counters).
CREATE TABLE IF NOT EXISTS "docker-compose-services" (
    name            TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    cpu_utilization REAL,
    ram_utilization REAL,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_docker_services_fetched_at ON "docker-compose-services"(fetched_at);

-- ── kubernetes workloads ─────────────────────────────────────────────────
-- Key: "namespace:deployment-name" (Deployment resolved from ReplicaSet, or
-- StatefulSet name). One row per tick; series bucketed/averaged at read time.
CREATE TABLE IF NOT EXISTS "kubernetes-services" (
    name            TEXT NOT NULL,
    fetched_at      TIMESTAMP NOT NULL,
    replicas_desired INTEGER,
    replicas_ready   INTEGER,
    cpu_utilization  REAL,
    ram_utilization  REAL,
    restarts_total   INTEGER,
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_k8s_services_fetched_at ON "kubernetes-services"(fetched_at);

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
CREATE INDEX IF NOT EXISTS idx_hosts_fetched_at ON hosts(fetched_at);

-- ── disks ────────────────────────────────────────────────────────────────
-- Key: "hostname:mountpath" (e.g. "ableytner:/"). One row per fetch.
CREATE TABLE IF NOT EXISTS disks (
    name             TEXT NOT NULL,
    fetched_at       TIMESTAMP NOT NULL,
    total_bytes      REAL,
    used_bytes       REAL,   -- "<host>:disk" = used/total*100
    PRIMARY KEY (name, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_disks_fetched_at ON disks(fetched_at);

-- ── gpus ─────────────────────────────────────────────────────────────────
-- Key: "hostname:gpu name" (e.g. "ableytner:0"). One row per fetch, full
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
-- Key: hardcoded "llamacpp". One row per fetch.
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
-- Not keyed (only ever one cluster). One row per fetch, 7-day pruned.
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
