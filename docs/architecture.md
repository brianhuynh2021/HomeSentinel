# Current architecture and detailed flows

These diagrams describe the code in this repository, not Motorola Solutions' internal platform or the [proposed large-scale design](system-design-100m.md). The container view shows process boundaries; each following diagram traces one implemented flow, including decisions and durable state. For a step-by-step explanation and interview narrative, see the [Vietnamese walkthrough](architecture-walkthrough-vi.md). See the [R62212 alignment review](r62212-alignment.md) for job-specific evidence and gaps.

## Container view and trust boundary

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

The API and gateway are separate processes. Direct gateway access is loopback-bound and assumes a trusted local sender; it does not apply API bearer authorization. The API proxy overwrites the event tenant with the tenant in the authenticated session. The worker runs both the Kafka consumer and the synthetic vehicle enrichment loop. There is no image or video upload in the browser-camera flow.

API, gateway and worker are separate processes using one application image. Default Compose runs one of each, plus one PostgreSQL, Redis and Kafka instance. The scale override adds an Nginx edge and supports API/worker replicas; the gateway remains single because its publisher has no coordinated claims. The optional observability profile adds Prometheus, Grafana, Jaeger and exporters. The [local Kubernetes bundle](../deploy/kubernetes/README.md) defines API/worker replicas, but application rollout and recovery have not been verified there.

## End-to-end event journey (summary)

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

The gateway returns after PostgreSQL commits the outbox row. Kafka acknowledgement occurs later and does not mean the worker processed the event. A crash between broker acknowledgement and marking the outbox row published can cause redelivery; the worker uses tenant-scoped event IDs to avoid duplicate database effects and commits the consumer offset after its database transaction. Completed enrichment results can be served from a bounded 60-second Redis cache; pending, failed and missing results are read from PostgreSQL. The direct `/api/home/events` route sends test events to Kafka without the gateway outbox. The flows below expand each branch and state transition.

## 1. Sign-in and protected API request

```mermaid
sequenceDiagram
    autonumber
    actor User as Browser
    participant API as API middleware / identity
    participant Redis as Redis
    participant DB as PostgreSQL

    User->>API: POST /api/auth/login (username, password, optional tenant)
    API->>Redis: Increment per-IP and per-username minute counters
    alt Redis unavailable
        API-->>User: 503, Retry-After
    else Either login quota exceeded
        API-->>User: 429, Retry-After
    else Login quota allowed
        API->>DB: Find active user and tenant membership
        DB-->>API: Password hash, role, auth version
        alt Credentials or membership invalid
            API-->>User: 401
        else Credentials valid
            API->>Redis: Prime 5-second auth-version cache
            alt Cache unavailable
                API-->>User: 503
            else Cache available
                API-->>User: 200 signed 15-minute bearer token
            end
        end
    end

    User->>API: Protected /api request with bearer token
    alt Signature, issuer, audience or expiry invalid
        API-->>User: 401
    else Token structurally valid
        API->>Redis: Read current auth version
        opt Cache miss
            API->>DB: Read canonical auth version
            DB-->>API: Version or absent user
            API->>Redis: Cache version for 5 seconds
        end
        alt Version mismatch or user absent
            API-->>User: 401
        else Version check dependency unavailable
            API-->>User: 503
        else Version current
            API->>Redis: Increment per-tenant minute request counter
            alt Quota exceeded
                API-->>User: 429, Retry-After
            else Redis unavailable
                API-->>User: 503
            else Allowed
                API->>API: Apply route role and tenant scope
                API-->>User: Route response, or 403 if role denied
            end
        end
    end
```

Login and protected-request counters are separate. A role, password or membership change increments the PostgreSQL auth version and updates its short Redis cache. Protected routes fail closed during Redis/PostgreSQL version-check outages. `owner` and `member` can write events; `viewer` can read. Tenant-scoped API routes derive their tenant from the bearer token, not from a client-supplied tenant ID.

## 2. Event acceptance and outbox publication

```mermaid
sequenceDiagram
    autonumber
    actor Client as Browser / simulator
    participant API as API proxy
    participant Gateway as Gateway
    participant DB as PostgreSQL outbox
    participant Kafka as Kafka home-events

    Client->>API: POST /api/gateway/events (bearer, event ID, camera, type)
    API->>API: Authenticate, check quota and owner/member role
    alt Auth, quota or role denied
        API-->>Client: 401 / 429 / 403 (or 503 dependency outage)
    else Allowed
        API->>Gateway: POST /events with token-derived tenant
        Gateway->>Gateway: Validate event, camera and timestamp
        alt Invalid event
            Gateway-->>API: 400
        else Valid event
            Gateway->>DB: Insert pending row, unique by tenant + event ID
            alt New row committed
                Gateway-->>API: 202 queued_locally
            else Same ID and same serialized payload
                Gateway-->>API: 200 already_queued
            else Same ID, different payload
                Gateway-->>API: 409 conflict
            end
        end
        API-->>Client: Forward gateway result
    end

    loop Single publisher polls pending rows
        Gateway->>DB: Select oldest pending event from unpaused tenant
        alt No eligible row
            Gateway->>Gateway: Wait 1 second
        else Eligible row
            Gateway->>Kafka: Produce with Acks.All
            alt Publish fails or Kafka unavailable
                Gateway->>Gateway: Log error, wait 2 seconds, retry pending row
            else Broker acknowledges
                Gateway->>DB: Mark row published
            end
        end
    end
```

`202 queued_locally` means the outbox insert committed; it does **not** mean Kafka or the worker has processed the event. A paused tenant keeps its row pending. If the gateway crashes after Kafka acknowledges but before `published` is saved, it may publish the row again. Kafka's idempotent producer does not make the PostgreSQL outbox and Kafka one atomic transaction. Direct `/events` uses the trusted local boundary shown above; `/api/home/events` publishes straight to Kafka and bypasses this outbox.

## 3. Consume, validate, apply rules and commit

```mermaid
flowchart TD
    A["Kafka delivers home-events message"] --> B["Deserialize event; validate fields and tenant camera"]
    B -->|"Invalid JSON or event / unknown camera"| C["Publish original payload to home-events-dead-letter"]
    C -->|"Dead-letter publish succeeds"| D["Commit Kafka offset"]
    C -->|"Publish fails"| R["Do not commit offset; retry after worker recovery"]
    B -->|"Valid"| E["Begin PostgreSQL transaction"]
    E --> F["Insert tenant + event ID into processed-events ledger"]
    F -->|"Already exists"| G["Commit no-op transaction"]
    F -->|"New event"| H["Insert event history; update camera last_seen"]
    H --> I{"Synthetic vehicle event?"}
    I -->|"Yes"| J["Insert pending enrichment job"]
    I -->|"No"| K["Read tenant rules; evaluate alert"]
    J --> K
    K -->|"Rule matches"| L["Insert alert in 5-minute event-time bucket"]
    K -->|"No match"| M["Mark event processed"]
    L --> M
    M --> N["Commit PostgreSQL transaction"]
    G --> O["Commit Kafka offset"]
    N --> O
    E -->|"Database/process error"| R
    H -->|"Database/process error"| R
    O --> P["Tenant-scoped /api/events/{id} can report processed"]
```

The processed-events ledger uses `(tenant_id, event_id)` to make database effects idempotent across Kafka redelivery. Event history, camera last-seen, optional enrichment job, matching alert and processed status commit together. Alerts of the same kind and camera are deduplicated within fixed five-minute event-time buckets. The worker commits the Kafka offset only after the database transaction or dead-letter publish succeeds; on failure it logs, waits and resubscribes without committing. It also checks roughly every 30 seconds for cameras whose last event was more than five minutes ago and adds an offline alert if that tenant's rule is enabled.

## 4. Synthetic vehicle enrichment, retries and reads

```mermaid
flowchart TD
    A["Processed vehicle_detected_synthetic event"] --> B["PostgreSQL job: pending, attempts 0"]
    B --> C["Worker selects due pending job FOR UPDATE SKIP LOCKED"]
    C --> D["Call deterministic synthetic enricher, 5-second timeout"]
    D -->|"Valid result"| E["Commit completed class, provider and time"]
    E --> F["Invalidate Redis result key"]
    D -->|"Timeout, exception or invalid result"| G["Increment attempt count"]
    G -->|"Attempt 1 or 2"| H["Keep pending; retry after 1 or 2 seconds"]
    H --> C
    G -->|"Attempt 3"| I["Commit failed status"]
    I -->|"Owner/member POST retry"| J["Reset attempts to 0 and status to pending"]
    J --> C
    F --> K["GET /api/vehicles/events/{id}, tenant from token"]
    I --> K
    B --> K
    K --> L{"Completed result in Redis?"}
    L -->|"Yes"| M["Return cached completed result"]
    L -->|"No or Redis error"| N["Read tenant-scoped PostgreSQL row"]
    N -->|"Completed"| O["Attempt bounded 60-second Redis cache write; return result"]
    N -->|"Pending or failed"| P["Return uncached status"]
    N -->|"No row"| Q["404"]
```

The enricher maps the event ID to a deterministic `simulated-car` or `simulated-truck` label. It does not inspect images, read a license plate or call an external AI provider. The Redis cache holds only completed results, at most 256 entries for 60 seconds; PostgreSQL remains the source of truth. A Redis read/write failure falls back to PostgreSQL for this result route. Retry is allowed only for a failed job and only for an owner or member of its tenant.

## 5. Phone-browser camera and event journey

```mermaid
flowchart TD
    A["User starts phone camera or enables local schedule"] --> B{"HTTPS/localhost, permission, visible Home view?"}
    B -->|"No"| C["Show error or wait for scheduled visible window"]
    B -->|"Yes"| D["getUserMedia: video only; no audio"]
    D --> E["Every 1 second: sample 64 x 48 frame locally"]
    E --> F["Compare grayscale pixels with previous frame"]
    F --> G{"More than 15% changed pixels and 30 seconds since motion?"}
    G -->|"Yes"| H["Create motion_detected event with new UUID"]
    G -->|"No"| R{"60 seconds since last heartbeat?"}
    R -->|"Yes"| I["Create heartbeat event with new UUID"]
    R -->|"No"| E
    H --> J["POST event metadata to authenticated gateway proxy"]
    I --> J
    J -->|"Accepted"| K["UI polls outbox, processed event and alerts"]
    J -->|"Request fails"| L["Show send error; no media saved"]
    K --> E
    L --> E
    E -->|"Tab hidden, leaves Home, track ends or schedule closes"| M["Stop media tracks and sampling timer"]
    M -->|"Scheduled window returns while Home view visible"| B
```

Frame comparison is a simple browser motion signal, not person or vehicle detection. The browser submits camera ID, event type, timestamp and event ID; it does not submit frames or video. A motion event takes priority over a heartbeat when both are due. The UI tracks the latest event in the current tab and polls gateway state separately from worker processing state. The optional schedule lives in page memory, checks every 10 seconds, and stops the camera when the page is hidden or outside the selected window. Browser notifications depend on visible-page polling; there is no background push.

## State and acknowledgement reference

| Stage | Durable state / signal | What it proves |
| --- | --- | --- |
| API `202 queued_locally` | PostgreSQL `gateway_outbox.state=pending` | The gateway accepted and stored the event. |
| Gateway `published` | Kafka acknowledged; PostgreSQL outbox updated | Kafka received a publish attempt. Worker processing is still separate. |
| Worker `processed` | Tenant event ledger and history committed | Event and matching rule effects were saved; offset commit follows. |
| Dead-letter publish | Original invalid message sent to `home-events-dead-letter` | Validation failed; no normal event history was written. |
| Enrichment `pending` / `failed` / `completed` | PostgreSQL `vehicle_enrichments` row | Synthetic result is queued, exhausted retries, or available. |

## Limits of this implementation

- PostgreSQL must be available for the gateway to accept new events. If Kafka is unavailable or forwarding is paused, accepted events stay pending in the outbox; there is no automatic outbox retention policy.
- The default stack has one broker, database, cache and gateway. API/worker replicas in local Compose do not establish high availability or a measured throughput target.
- There is no RTSP ingestion, video storage, real ALPR, external AI provider or production cloud deployment. The Kubernetes bundle is a local demonstration, not verified failover.
- API access is authenticated and tenant-scoped. Direct gateway access assumes a trusted local network boundary; browser cameras have no separate device identity.
