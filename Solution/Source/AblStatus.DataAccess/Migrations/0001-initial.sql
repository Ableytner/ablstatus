-- History (unchanged shape)
CREATE TABLE metrics (
    series     TEXT NOT NULL,
    ts         TEXT NOT NULL,
    value      REAL NOT NULL,
    PRIMARY KEY (series, ts)
);
CREATE INDEX idx_metrics_series_ts ON metrics (series, ts);

-- Restart-safe cumulative counters (unchanged)
CREATE TABLE counters (
    key         TEXT NOT NULL PRIMARY KEY,
    value       REAL NOT NULL,
    updated_at  TEXT NOT NULL
);

-- Entities (current, raw — no display shaping)
CREATE TABLE hosts (
    id          TEXT PRIMARY KEY,
    instance    TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

CREATE TABLE kubernetes_services (
    id              TEXT NOT NULL,
    namespace       TEXT NOT NULL,
    spec            INTEGER NOT NULL,
    available       INTEGER NOT NULL,
    restarts        REAL NOT NULL,
    cpu             REAL,
    ram             REAL,
    last_problem_at TEXT,
    updated_at      TEXT NOT NULL,
    PRIMARY KEY (id, namespace)
);

CREATE TABLE docker_services (
    id          TEXT PRIMARY KEY,
    instance    TEXT NOT NULL,
    name        TEXT NOT NULL,
    project     TEXT,
    cpu         REAL,
    ram         REAL,
    updated_at  TEXT NOT NULL
);

CREATE TABLE gpu_service (
    id          TEXT PRIMARY KEY,
    util        REAL,
    vram_used   REAL,
    vram_total  REAL,
    temp        REAL,
    power       REAL,
    updated_at  TEXT NOT NULL
);

CREATE TABLE k3s_service (
    id              TEXT PRIMARY KEY,
    nodes_ready     INTEGER NOT NULL,
    nodes_total     INTEGER NOT NULL,
    pods            REAL,
    etcd_snapshot   REAL,
    cert_days       REAL,
    updated_at      TEXT NOT NULL
);

-- Current value of every metric the frontend reads (replaces the in-memory snapshot)
CREATE TABLE datapoints (
    series     TEXT NOT NULL,
    ts         TEXT NOT NULL,
    value      REAL NOT NULL,
    value2     REAL,
    detail     TEXT,
    PRIMARY KEY (series, ts)
);
CREATE INDEX idx_datapoints_series ON datapoints (series);
