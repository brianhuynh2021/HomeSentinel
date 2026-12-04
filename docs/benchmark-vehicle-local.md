# Synthetic vehicle event benchmark: local exploratory run

Run on 2026-12-03 on macOS 26.6.2, Apple M1 (8 logical CPUs, 16 GiB RAM), .NET SDK 8.0.428 and runtime 8.0.34, Kafka 4.1.2, PostgreSQL 14.19, Redis 8.0.0 and Java 24.0.1. These were native temporary processes on one machine, not Kubernetes or Docker. One gateway, API, worker, Kafka broker, PostgreSQL and Redis were used; the API tenant limit was raised to 100,000 requests/minute for this isolated run. The Kafka topic had 12 partitions and replication factor one. Other activity and the existing Docker containers were not controlled.

After a synthetic end-to-end integration check, `scripts/vehicle_benchmark.py` ran once each at 1, 10, 50 and 100 events, with `CONCURRENCY=4` and a 60-second per-event timeout. The script submits a new event only when a concurrent slot completes; throughput includes client polling, and each latency starts before gateway submission and ends when the enrichment query returns `completed`. Polling every 0.5 seconds quantizes the latter. These are numbers of **events, not cameras or video streams**. The 1-event percentiles are just that one observation.

| Synthetic events | Completed / failed | Elapsed (s) | Completed/s | Gateway ack p50/p95/p99 (ms) | Enriched p50/p95/p99 (ms) | Pause recovery (ms) |
| ---: | ---: | ---: | ---: | --- | --- | ---: |
| 1 | 1 / 0 | 1.03 | 0.97 | 6.6 / 6.6 / 6.6 | 1026.0 / 1026.0 / 1026.0 | 1528.3 |
| 10 | 10 / 0 | 3.08 | 3.25 | 5.8 / 8.3 / 8.3 | 1021.9 / 1025.4 / 1025.4 | 1020.4 |
| 50 | 50 / 0 | 14.35 | 3.48 | 4.9 / 10.7 / 12.4 | 1023.0 / 2063.3 / 2069.4 | 1015.0 |
| 100 | 100 / 0 | 34.70 | 2.88 | 4.6 / 11.3 / 19.5 | 1026.0 / 2042.0 / 2044.0 | 1012.7 |

Recovery is measured from resuming a deliberately paused tenant gateway until one queued event is enriched. It is a forwarding pause, not a broker/network failure or camera reconnection test. During the 100-event phase, `ps` sampled each named process 65 times at approximately 0.5-second intervals: peak observed CPU percentages for API/worker/gateway/Kafka/Redis were 58.7/12.8/10.6/32.7/0.5, and peak RSS was 97,728/73,824/81,056/240,772/5,728 KiB respectively. CPU values are per-process `ps` observations, not total system utilization; PostgreSQL, disk, network and aggregate memory were not sampled. These sparse peaks are not necessarily concurrent.

There is no video here, so FPS and dropped frames are not applicable. Queue depth, consumer lag, PostgreSQL pressure and cache hit/miss latency were not measured. Gateway and enrichment loops each wait up to one second when idle, and client polling adds up to 0.5 seconds, so these intervals are plausible contributors to observed latency; this run does not isolate or prove the bottleneck. Repeated warm runs, a controlled baseline, queue/lag and database measurements, representative event distributions and broker-failure tests are needed before drawing capacity or optimization conclusions. No claim is made about 1,000 cameras, high availability or production SLOs.

A separate one-off fault check on a fresh, isolated native stack stopped its Kafka process, submitted one synthetic event while the broker port was closed, observed it pending in the PostgreSQL outbox, restarted the same broker and observed completed enrichment. Restart-to-enrichment took 18,832.5 ms once, including broker startup, retry and polling. This is not a distribution or an HA measurement. For the Docker stack, `tests/gateway_integration.py` provides a separate broker stop/restart check; it must only be run on a stack that can tolerate that interruption.

## Redis cache admission probe

On the same machine, a separate isolated native Redis 8.0.0 instance was tested after implementing bounded admission. One run of `scripts/cache_benchmark.py` sent 2,048 Lua admission calls with eight client connections over 512 synthetic keys in 0.082 seconds: 1,024 calls were admitted, the final admission index contained 256 keys, and observed call latency p50/p95/p99 was 0.266/0.572/0.731 ms. This is a short loopback microbenchmark, including Python client and Lua execution, without network, PostgreSQL fallback, full API processing, eviction pressure or mixed Redis traffic. It does not establish a throughput ceiling or cache speedup; results depend on workload and hardware. The earlier event numbers above predate the bounded-admission change; the follow-up below is a separate run, not a controlled comparison.

## Follow-up with bounded cache and retries

A separate isolated native-stack run on the same host, after bounded cache and retry changes, sent 100 synthetic events with four concurrent client slots. It completed 100/100 in 30.60 seconds (3.27 completed/s), with gateway acknowledgement p50/p95/p99 of 3.6/9.8/12.6 ms and enrichment p50/p95/p99 of 1,022.1/2,033.6/2,038.9 ms. A queued event completed 1,036.1 ms after resuming the per-tenant forwarding pause. Across 58 `ps` samples during the event phase, observed maximum CPU percentages for API/worker/gateway/Kafka/Redis were 99.3/20.3/41.5/29.2/0.4, with peak RSS 113,424/96,528/105,776/303,324/6,112 KiB respectively. PostgreSQL and total host utilization were not sampled. This was one short run with client polling and concurrent unrelated machine activity; it is not a controlled comparison with the earlier run and does not establish an improvement, bottleneck, capacity or availability target.

## Approximate stage timing

A separate fresh native-stack run after the bounded-cache change completed 100/100 synthetic events in 34.20 seconds (2.92 completed/s). Gateway acknowledgement p50/p95/p99 was 4.5/21.3/32.3 ms; client-observed enrichment p50/p95/p99 was 1,025.4/2,037.1/2,043.6 ms. The recovery probe added one more event, so the subsequent `scripts/vehicle_stage_metrics.sql` query covered **101** events:

| Approximate interval | p50 (ms) | p95 (ms) |
| --- | ---: | ---: |
| Gateway outbox creation to marked published | 596.4 | 866.7 |
| Marked published to worker transaction timestamp | 4.3 | 12.4 |
| Worker transaction timestamp to enrichment transaction timestamp | 409.3 | 943.7 |

In this run the outbox and enrichment intervals were much larger than the middle interval. The publisher and enrichment loops each sleep for up to one second when idle, which is consistent with the observed delays, but these measurements do not isolate the effect or establish a bottleneck at higher load. `published_at` is recorded after Kafka acknowledgement, so the worker can start first and the middle interval can be negative; this run had zero negative values. PostgreSQL `now()` is the transaction start timestamp, not the exact commit time. Percentiles are calculated independently, not summed; the sample includes one deliberately paused event. Client polling adds up to 0.5 seconds of observation delay. Use a fresh isolated dataset, repeated runs and additional instrumentation before making optimization or capacity claims.

For example, on a dedicated Compose test stack using its default database/user, after a benchmark run use `docker compose exec -T postgres psql -U homesentinel -d homesentinel < scripts/vehicle_stage_metrics.sql`. The query reads all matching `bench-*` events in that database, including prior runs and the recovery probe; it does not modify data.
