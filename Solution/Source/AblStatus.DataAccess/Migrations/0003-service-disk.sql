-- ── per-service disk I/O throughput ──────────────────────────────────────
-- Adds cAdvisor fs read/write throughput (bytes/sec, rate[5m]) to the docker
-- and kubernetes service tables. Nullable: a service without fs samples leaves
-- the column NULL (no metric, no card, no chart for it). Rates are bucketed
-- with AVG at read time (same model as cpu_utilization).
ALTER TABLE "docker-compose-services" ADD COLUMN fs_read_bytes REAL;
ALTER TABLE "docker-compose-services" ADD COLUMN fs_write_bytes REAL;
ALTER TABLE "kubernetes-services" ADD COLUMN fs_read_bytes REAL;
ALTER TABLE "kubernetes-services" ADD COLUMN fs_write_bytes REAL;
