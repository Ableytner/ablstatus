-- Persistent running counters that must survive pruning (unlike the `metrics`
-- time series). Holds restart-safe cumulative totals, e.g. the llamacpp token
-- total. Not touched by PruneMetrics.
CREATE TABLE IF NOT EXISTS counters (
    key         TEXT NOT NULL PRIMARY KEY,
    value       REAL NOT NULL,
    updated_at  TEXT NOT NULL
);
