# Alignment with Motorola Solutions R62212

Reference: [Backend Software Engineer, R62212](https://motorolasolutions.wd5.myworkdayjobs.com/en-US/Careers/job/Backend-Software-Engineer_R62212). This project is an independent portfolio demonstration; the job posting does not disclose Motorola's internal architecture.

The [current architecture and event-flow diagrams](architecture.md) map the implemented services. Alignment here means relevant technical evidence for the role, not proof of production scale, high availability, real AI integration or cloud experience.

## Evidence in this repository

| Job focus | Current evidence | Gap |
| --- | --- | --- |
| C#/.NET backend services | ASP.NET Core API, gateway and background worker; all use the same application image with different process roles. | The roles are not separately versioned or deployed microservices. |
| Real-time event ingestion and messaging | Gateway publishes camera events to Apache Kafka; worker processes events into PostgreSQL. Duplicate delivery is handled with event IDs. | Local, single-broker setup; no evidence of production throughput or high availability. |
| Relational storage and Redis | PostgreSQL stores identities and home-domain data; Redis backs request quotas, authorization-version caching and a 256-entry, 60-second completed vehicle-result cache with PostgreSQL fallback. | The cache index assumes no independent eviction, and total Redis memory remains unbounded by the application. |
| Docker and Kubernetes | Docker Compose runs the local services and supports multiple API/worker replicas. | A temporary local kind control-plane reached Ready, but loading application images was stopped because free disk fell to 1.7 GiB and swap reached about 7 GiB. All 13 rendered resources passed strict Kubernetes 1.32 schema validation; application rollout and recovery remain unverified. |
| Vehicle intelligence and AI integration | The existing simulator emits vehicle-related events; a synthetic detection event now has asynchronous deterministic enrichment and a tenant-scoped query API. | No real ALPR, vehicle recognition, external AI provider, or production vehicle analytics. |
| Automated testing and CI | Python integration checks, PWA and UI interaction checks, and .NET tests with coverage collection are configured in GitHub Actions. | An isolated local run of the .NET suite reported 46.07% overall instrumented line coverage; this is not high coverage. Some integration checks are not included in CI. |
| Cloud-native operations | Local metrics, dashboards, logs and optional tracing are configured. | No cloud deployment, multi-zone failover, or demonstrated availability target. |

## Gateway storage decision

The gateway now stores its outbox in PostgreSQL. It accepts events only after the database commits them and retries publication when Kafka is unavailable. Multiple publisher replicas coordinate with `FOR UPDATE SKIP LOCKED` and preserve sequence per tenant/camera; PostgreSQL availability is required to accept new events. The previous SQLite volume is preserved but is not automatically migrated. The job posting does not disclose Motorola's internal architecture, so this design demonstrates the listed technologies rather than claiming to duplicate its platform.

## Remaining verification and work

- The synthetic end-to-end test passed against isolated native Kafka/PostgreSQL/Redis; the store integration tests separately covered concurrent claims, tenant isolation, cache TTL and fallback. Repeat these checks on the Kubernetes stack when available.
- A temporary kind control-plane reached Ready on 2026-12-03, but the image load was cancelled under disk and swap pressure; the cluster was removed and Compose restored. When sufficient disk and memory are available, run the [local Kubernetes demo](../deploy/kubernetes/README.md) and verify rollout, routing, replica replacement and event processing.
- The [local vehicle benchmark](benchmark-vehicle-local.md) records a small synthetic event workload and a forwarding-pause recovery probe. A separate single native broker stop/restart test also observed recovery. Neither establishes a bottleneck, HA or production capacity; repeat with representative workloads and failures.
- Extend meaningful test coverage, evaluate a real AI integration only when its contract and data handling are defined, and verify cloud/HA requirements in the relevant environment before making claims.

The project cannot establish an applicant's degree, professional experience, cloud experience, spoken English or collaboration history.
