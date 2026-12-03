# Alignment with Motorola Solutions R62212

Reference: [Backend Software Engineer, R62212](https://motorolasolutions.wd5.myworkdayjobs.com/en-US/Careers/job/Backend-Software-Engineer_R62212). This project is an independent portfolio demonstration; the job posting does not disclose Motorola's internal architecture.

## Evidence in this repository

| Job focus | Current evidence | Gap |
| --- | --- | --- |
| C#/.NET backend services | ASP.NET Core API, gateway and background worker; all use the same application image with different process roles. | The roles are not separately versioned or deployed microservices. |
| Real-time event ingestion and messaging | Gateway publishes camera events to Apache Kafka; worker processes events into PostgreSQL. Duplicate delivery is handled with event IDs. | Local, single-broker setup; no evidence of production throughput or high availability. |
| Relational storage and Redis | PostgreSQL stores identities and home-domain data; Redis backs request quotas and a short-lived authorization-version cache. | No Redis cache for vehicle data or demonstrated distributed-cache design. |
| Docker and Kubernetes | Docker Compose runs the local services and supports multiple API/worker replicas. | No Kubernetes manifests or demonstrated Kubernetes deployment. |
| Vehicle intelligence and AI integration | The simulator emits vehicle-related events. | No real ALPR, vehicle recognition, AI enrichment service, or vehicle analytics pipeline. |
| Automated testing and CI | Python integration checks and a PWA shell check run in GitHub Actions. | No dedicated .NET unit test suite or measured unit test coverage. Some integration checks are not included in CI. |
| Cloud-native operations | Local metrics, dashboards, logs and optional tracing are configured. | No cloud deployment, multi-zone failover, or demonstrated availability target. |

## Gateway storage decision

The gateway now stores its outbox in PostgreSQL. It accepts events only after the database commits them and retries publication when Kafka is unavailable. PostgreSQL availability is required to accept new events. The previous SQLite volume is preserved but is not automatically migrated. The gateway remains a single publisher: concurrent replicas are not yet coordinated. The job posting does not disclose Motorola's internal architecture, so this design demonstrates the listed technologies rather than claiming to duplicate its platform.

## Suggested implementation order

1. Define a synthetic vehicle-detection event contract and build a documented ingestion-to-query flow, keeping simulated data clearly labelled.
2. Add focused .NET unit tests and coverage reporting to CI for validation, event rules and duplicate handling; retain integration tests for broker/database behavior.
3. Provide a reproducible local Kubernetes deployment for stateless API and worker replicas, with readiness, configuration and external stateful dependencies. Test it on a local cluster before claiming Kubernetes experience.
4. Add an asynchronous enrichment interface and a deterministic fake provider for testing. Integrate an actual AI provider only when its contract, credentials and data handling are defined; do not present the fake as ALPR.
5. Demonstrate a bounded Redis caching use case with expiry, invalidation and failure behavior, backed by tests and measurements.
6. Measure throughput and recovery using representative synthetic workloads; document the environment, bottlenecks and limitations. Cloud and multi-zone claims require deployments and failure tests in those environments.
