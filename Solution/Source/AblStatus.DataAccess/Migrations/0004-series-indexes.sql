-- ── series-resolution probes ──────────────────────────────────────────────
-- TryResolveSeries maps frontend ids onto tables by probing these identity
-- columns (K8sExists / DockerExists), and per-entity series queries filter on
-- them too. Neither column is a PK prefix (the PKs are
-- (namespace, workload, fetched_at) / (host, container, fetched_at)), so
-- without these indexes every probe and every per-entity series scan walks
-- the whole retained table. With them both become index seeks.
CREATE INDEX IF NOT EXISTS idx_kubernetes_services_workload ON "kubernetes-services"(workload, fetched_at);
CREATE INDEX IF NOT EXISTS idx_docker_services_container ON "docker-compose-services"(container, fetched_at);