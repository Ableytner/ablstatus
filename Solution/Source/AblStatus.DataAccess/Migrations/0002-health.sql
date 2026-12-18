-- ── health (heartbeat) ───────────────────────────────────────────────────
-- One row per tick per probed entity, written only on a successful probe; the
-- Reader decides "down" from the absence of a recent row. Identity mirrors
-- `events` minus type/counter: docker → entity = container, host = cAdvisor
-- instance; k8s → entity = workload, host = ''. The URL is never stored.
-- latency_ms is the probe round-trip (always present).
CREATE TABLE IF NOT EXISTS health (
    entity      TEXT NOT NULL,
    kind        TEXT NOT NULL,   -- 'docker' | 'k8s'
    host        TEXT NOT NULL DEFAULT '',
    fetched_at  TIMESTAMP NOT NULL,
    latency_ms  REAL NOT NULL,
    PRIMARY KEY (entity, kind, host, fetched_at)
);
CREATE INDEX IF NOT EXISTS idx_health_fetched_at ON health(fetched_at);
CREATE INDEX IF NOT EXISTS idx_health_identity ON health(entity, kind, host);
