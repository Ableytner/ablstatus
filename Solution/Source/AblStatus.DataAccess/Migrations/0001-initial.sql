CREATE TABLE IF NOT EXISTS metrics (
    series     TEXT NOT NULL,
    ts         TEXT NOT NULL,
    value      REAL NOT NULL,
    PRIMARY KEY (series, ts)
);

CREATE INDEX IF NOT EXISTS idx_metrics_series_ts ON metrics (series, ts);
