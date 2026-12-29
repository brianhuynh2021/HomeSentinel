# Concurrency benchmark notes

## Measured on this machine before the code change

- Date: 2026-12-29
- HEAD at baseline: `0887ddc89643a698d96559c949dd545bad0bf7ef`
- CPU: 13th Gen Intel Core i7-1355U, 10 cores, 12 logical processors
- RAM: 15.66 GB total, about 3.03 GB free when the demo stack was already up
- .NET SDK: 10.0.100 at `D:\Projects\HomeSentinel\.local\dot\dotnet.exe`
- Node: v26.15.1
- Docker client and engine: 29.10.2

`docker stats --no-stream` while the existing stack was idle:

| Container | CPU | Memory |
|---|---|---|
| homesentinel-api-1 | 0.26% | 65.22 MiB / 1.916 GiB |
| homesentinel-worker-1 | 0.64% | 88.14 MiB / 1.916 GiB |
| homesentinel-gateway-1 | 0.59% | 78.54 MiB / 1.916 GiB |
| homesentinel-postgres-1 | 0.56% | 50.63 MiB / 1.916 GiB |
| homesentinel-redis-1 | 1.00% | 24.79 MiB / 1.916 GiB |
| homesentinel-kafka-1 | 15.59% | 472.3 MiB / 1.916 GiB |

The 1.916 GiB figure is what Docker reported as the limit column. It was not changed.

Pixel loop, 64×48, 2,000 iterations, Node on this PC: 31.132 ms total, 15.566 µs per loop. That measurement is why motion detection was not moved to a Web Worker.

## Not measured

No before/after load test was run against the API, gateway, Kafka, or PostgreSQL. Throughput, p50/p95/p99, consumer lag, outbox depth under load, and duplicate counts at 10, 50, 100, 500, or 1,000 cameras are NOT MEASURED. The running demo was left in place. A second Compose stack was not started because free RAM was about 3 GB and Kafka was already using about 472 MiB.

`scripts/concurrency_bench.py` only simulates claim fencing and camera ordering in memory. It does not call the live server and does not report a camera capacity.
