# Concurrency architecture

This page describes what the code does after the concurrency pass on commit `0887ddc` and the uncommitted follow-up. It separates implemented behavior from proposals. Measurements that were not taken are marked NOT MEASURED.

## Processes

One image runs three processes:

| Process | Command | Background work |
|---|---|---|
| API | default | Web Push worker, native-guard sweep, evidence cleanup |
| Gateway | `--gateway` | Outbox publishers and one broker-health loop |
| Worker | `--worker` | Kafka consumer, offline monitor, vehicle enrichment |

A C# `lock` or `SemaphoreSlim` applies only inside one process. Replicas coordinate with PostgreSQL (`FOR UPDATE SKIP LOCKED`, advisory locks, unique keys) and Redis Lua. Kafka ordering is the partition key `tenant:camera` in the consumer group `homesentinel-home-workers`. `home-events` is created with 12 partitions.

## What runs where

- Async I/O: database commands, Redis, HTTP, Kafka produce, SMTP send.
- CPU-bound: PBKDF2 password hashing (600,000 iterations, unchanged). It runs on the ThreadPool behind `PasswordHasherGate`, default 1 slot, queue 8, wait 2 seconds. The login reads the hash, closes the connection, then hashes.
- Parallel, bounded: Web Push deliveries in one claim batch (default 8), SMTP sends (default 2), optional gateway publishers (default 1), optional enrichment workers (default 1).
- Sequential on purpose: events for one camera in the outbox, and Kafka records inside one partition. The consumer does not call `Task.Run` per message. Offset commit happens after the database transaction.
- Distributed: push claim version is the incremented `attempts` column. Enrichment ownership is `claim_version`, which increases on every claim and is not reset when a failed job is retried. `attempts` only counts retries. The claim reader is closed before the transaction commits, then the provider runs. Offline scans take advisory lock `918277` and skip when `home_offline_scans.last_success_at` is inside the current interval.

## Web Push fencing

`PushStore.Claim` sets `due = now() + 20 seconds` and `attempts = attempts + 1`. That returned `attempts` value is the claim version. `Finish` updates or deletes only `WHERE id = @id AND attempts = @attempt`. A Gone or NotFound response deletes the subscription only from that same owned delete. A late worker therefore cannot delete a newer claim or change its retry time. The 20 second lease is longer than the 8 second HTTP timeout. This is at-least-once push, not exactly-once. The provider is not idempotent end to end.

## Offline monitor

`HomeOfflineMonitor` is a separate `BackgroundService`. It uses `PeriodicTimer` at `OFFLINE_SCAN_INTERVAL_SECONDS` (default 30, the previous loop interval). A scan no longer runs inside `Consumer.Consume`. An in-process `SemaphoreSlim(1,1)` skips an overlapping scan. The advisory lock plus `last_success_at` stops two replicas from scanning the same cycle back to back. The insert is still `ON CONFLICT DO NOTHING` with the existing offline id.

## Gateway publishers

`GATEWAY_PUBLISH_CONCURRENCY` defaults to 1, which keeps the previous single-row loop. Values 2 to 8 are allowed only when they do not exceed `DB_POOL_MAX`. Each publish opens its own connection and transaction. The `NOT EXISTS` earlier-pending predicate still blocks a later event for the same camera while an earlier row is locked. The Kafka producer is the Confluent.Kafka 2.6.1 client; `ProduceAsync` is safe to call from those publisher tasks. Broker metadata is checked on a separate loop, not once per publisher. The transaction still covers the produce call. A lease design was not adopted because the current lock already preserves order and crash recovery, and there is no isolated fault test that would justify changing it.

## Vehicle enrichment

The worker claims one pending row, commits, then calls the provider. The provider timeout stays 5 seconds and is no longer inside the claim transaction. Completion requires the same `attempts` value. `VEHICLE_ENRICHMENT_CONCURRENCY` defaults to 1. The provider in this repository is synthetic. No GPU runtime was added.

## Email

SMTP uses a new `SmtpClient` per send. A process gate limits concurrency (default 2) and queue wait (default 2 seconds). The gate is taken before the Redis or Lite cooldown reservation, so a full queue returns HTTP 503 without consuming the 2 or 30 second camera window. If a send is refused before SMTP starts after a reservation was taken, that reservation is released only when its ownership token still matches. A late release does not delete a newer camera reservation or decrement a newer tenant window. The event is marked `failed`, which can be tried again. Queue wait plus the 15 second SMTP timeout must stay under the 20 second Redis `sending` reservation. A disconnected SMTP attempt after the client has started still becomes `unknown` and is not retried. There is no durable JPEG queue: storing the photo for restart recovery would change retention, so that queue stays proposed and off.

## Browser

Motion sampling on the laptop page compares a 64×48 gray frame. A local Node loop of 2,000 iterations measured 31.132 ms total, 15.566 µs per frame, on this machine before any edit. That is smaller than a worker postMessage, so pixel work stayed on the main thread. `guardSampling` already allows one sample at a time. TensorFlow.js stays on the main page. The regression file covers a slow detector, a late result after disarm, and repeated detector failures in addition to the original 24 scenarios.

## Not tested here

Android and Mac were reviewed, not built. Docker fault injection against a second stack was not run: the user's Compose stack was already up and free RAM was about 3 GB. Integration tests that need `TEST_DATABASE_URL` and `TEST_REDIS_URL` stayed skipped. Live load against the running demo was not run.
