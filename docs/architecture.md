# Current architecture and event flow

These diagrams describe the implementation in this repository, not Motorola Solutions' internal platform or the [proposed large-scale design](system-design-100m.md). They use a C4-style container view and a sequence diagram so that the system boundary and event acknowledgements are visible. See the [R62212 alignment review](r62212-alignment.md) for job-specific evidence and gaps.

## Container view

```mermaid
flowchart LR
    browser["Browser / simulator<br/>Local motion detection; event metadata only"]
    trusted["Trusted local sender<br/>Loopback access only"]

    subgraph app["HomeSentinel .NET application"]
        api["API<br/>Bearer identity, roles, quotas, tenant-scoped reads"]
        gateway["Gateway<br/>Durable outbox and single publisher"]
        worker["Worker<br/>Event consumer, rules, synthetic enrichment"]
    end

    postgres[("PostgreSQL<br/>Identity, tenant data, outbox, results")]
    redis[("Redis<br/>Quotas, auth-version cache, completed-result cache")]
    kafka[("Kafka<br/>home-events and dead-letter topic")]

    browser -->|"UI and authenticated API requests"| api
    trusted -.->|"Direct /events; no bearer check"| gateway
    api -->|"Tenant derived from bearer session"| gateway
    api -->|"Identity and tenant-scoped data"| postgres
    api -->|"Quota and bounded caches"| redis
    gateway -->|"Commit outbox, then mark published"| postgres
    gateway -->|"Publish event"| kafka
    kafka -->|"Deliver event"| worker
    worker -->|"Commit events, alerts and enrichment results"| postgres
    worker -->|"Invalidate completed-result cache"| redis
    worker -->|"Invalid event to dead-letter topic"| kafka
```

The browser processes phone-camera frames locally and sends motion events or heartbeats, not images or video. Person and vehicle detections are simulated. The gateway also exposes a loopback-bound direct endpoint for trusted local senders; that path does not apply the API's bearer authorization. The API proxy supplies the tenant from the signed-in session. `SyntheticVehicleEnricher` runs inside the worker process; it is not an external AI service.

API, gateway and worker are separate processes using one application image. Default Compose runs one of each, plus one PostgreSQL, Redis and Kafka instance. The scale override adds an Nginx edge and supports API/worker replicas; the gateway remains single because its publisher has no coordinated claims. The optional observability profile adds Prometheus, Grafana, Jaeger and exporters. The [local Kubernetes bundle](../deploy/kubernetes/README.md) defines API/worker replicas, but application rollout and recovery have not been verified there.

## Event delivery and synthetic enrichment

```mermaid
sequenceDiagram
    autonumber
    actor Client as Browser / simulator
    participant API as API
    participant Redis as Redis
    participant Gateway as Gateway
    participant DB as PostgreSQL
    participant Kafka as Kafka
    participant Consumer as Home worker
    participant Enricher as Enrichment loop (same worker process)

    Client->>API: POST /api/gateway/events (bearer)
    API->>Redis: Check auth-version cache and quota
    Redis-->>API: Allowed
    API->>Gateway: POST /events with token-derived tenant
    Gateway->>DB: Insert pending outbox row
    DB-->>Gateway: Commit
    Gateway-->>API: 202 queued_locally
    API-->>Client: 202 queued_locally

    loop Publisher retries while an event is pending
        Gateway->>DB: Read next unpaused outbox row
        Gateway->>Kafka: Publish to home-events
        Kafka-->>Gateway: Broker acknowledgement
        Gateway->>DB: Mark row published
    end

    Kafka-->>Consumer: Deliver event
    alt Valid event
        Consumer->>DB: Transaction: event ID, history, alert, optional enrichment job
        DB-->>Consumer: Commit
        Consumer->>Kafka: Commit consumer offset
    else Invalid event
        Consumer->>Kafka: Publish to home-events-dead-letter
        Consumer->>Kafka: Commit consumer offset
    end

    opt Synthetic vehicle event
        Enricher->>DB: Claim pending job with SKIP LOCKED
        Note over Enricher: Deterministic synthetic provider; bounded retries
        alt Provider completed
            Enricher->>DB: Save completed result
            Enricher->>Redis: Invalidate completed-result cache
        else Provider failed
            Enricher->>DB: Schedule retry or mark failed
        end
    end

    Client->>API: Poll gateway outbox status
    API->>Gateway: Forward with token-derived tenant
    Gateway->>DB: Read tenant-scoped outbox state
    Client->>API: Poll event and enrichment status
    API->>Redis: Read completed-result cache
    API->>DB: Read tenant-scoped status/result on cache miss
    API-->>Client: Current status or synthetic result
```

The gateway returns after PostgreSQL commits the outbox row. Kafka acknowledgement occurs later and does not mean the worker processed the event. A crash between broker acknowledgement and marking the outbox row published can cause redelivery; the worker uses tenant-scoped event IDs to avoid duplicate database effects and commits the consumer offset after its database transaction. Completed enrichment results can be served from a bounded 60-second Redis cache; pending, failed and missing results are read from PostgreSQL. The direct `/api/home/events` route sends test events to Kafka without the gateway outbox.

## Limits of this implementation

- PostgreSQL must be available for the gateway to accept new events. If Kafka is unavailable or forwarding is paused, accepted events stay pending in the outbox; there is no automatic outbox retention policy.
- The default stack has one broker, database, cache and gateway. API/worker replicas in local Compose do not establish high availability or a measured throughput target.
- There is no RTSP ingestion, video storage, real ALPR, external AI provider or production cloud deployment. The Kubernetes bundle is a local demonstration, not verified failover.
- API access is authenticated and tenant-scoped. Direct gateway access assumes a trusted local network boundary; browser cameras have no separate device identity.
