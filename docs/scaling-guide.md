# Scaling guide

Defaults favor a laptop or a small VPS. Higher concurrency is not automatically better.

| Setting | Default | Allowed | Where |
|---|---|---|---|
| `DB_POOL_MAX` | 10 | 1–100 | each process |
| `GATEWAY_PUBLISH_CONCURRENCY` | 1 | 1–8, and not above `DB_POOL_MAX` | gateway |
| `VEHICLE_ENRICHMENT_CONCURRENCY` | 1 | 1–4 | worker |
| `VEHICLE_ENRICHMENT_LEASE_SECONDS` | 20 | 6–120 | worker |
| `OFFLINE_SCAN_INTERVAL_SECONDS` | 30 | 5–3600 | worker |
| `SMTP_MAX_CONCURRENCY` | 2 | 1–4 | API and Lite |
| `SMTP_QUEUE_CAPACITY` | 4 | 0–32 | API and Lite |
| `SMTP_QUEUE_WAIT_MS` | 2000 | 0–4000, and wait + 15000 < 20000 | API and Lite |
| `AUTH_HASH_MAX_CONCURRENCY` | 1 | 1–4 | API |
| `AUTH_HASH_QUEUE_LIMIT` | 8 | 0–64 | API |
| `AUTH_HASH_QUEUE_WAIT_MS` | 2000 | 0–10000 | API |
| `PUSH_WORKER_CONCURRENCY` | 8 | 1–8 | API |

Connection budget is roughly:

`api replicas × DB_POOL_MAX + gateway replicas × DB_POOL_MAX + worker replicas × DB_POOL_MAX`

plus admin and exporter connections. The default one-of-each stack is 30 application connections. PostgreSQL in the Compose file uses the image default max connections. Do not raise pool size until that server limit is known.

Kafka scale stays multi-process. `home-events` has 12 partitions, so more than 12 workers will not gain partitions. Example, only when you mean to change the local stack:

```bash
docker compose -f compose.yaml -f compose.scale.yaml up -d --scale worker=2
```

Ordering for one camera stays on one partition because the message key is `tenant:camera`.

Gateway concurrency above 1 lets different cameras publish together. It does not reorder one camera. Leave it at 1 until an isolated benchmark shows a gain. That benchmark was not run here.

Email limits are per process. Two API replicas can send `SMTP_MAX_CONCURRENCY` each. The Redis script is still the per-tenant and per-camera cap. Those are different limits.

`WORKER_SHUTDOWN_TIMEOUT_SECONDS` is not applied unless you set the host option yourself. The code does not change the framework shutdown timeout, so the current host default stays.

Do not point a load test at the Compose project that is serving a real camera or a real mailbox.
