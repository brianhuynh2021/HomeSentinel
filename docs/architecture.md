# Current architecture and detailed flows

These diagrams were checked against repository revision `4c2174ad1cb78bf56dc6410898395c022eeb2e0f` on 2026-12-05. Recheck source and update this document when behavior changes. They describe the code in this repository, not Motorola Solutions' internal platform or the [proposed large-scale design](system-design-100m.md). The container view shows process boundaries; each following diagram traces one implemented flow, including decisions and durable state. For a step-by-step explanation and interview narrative, see the [Vietnamese walkthrough](architecture-walkthrough-vi.md). See the [R62212 alignment review](r62212-alignment.md) for job-specific evidence and gaps.

## Container view and trust boundary

```mermaid
flowchart LR
    browser["Browser / simulator<br/>Event demo and local person detection"]
    mac["Standalone Mac Guard<br/>AVFoundation and Vision"]
    mail["SMTP / Gmail recipients"]
    trusted["Trusted local sender<br/>Loopback access only"]

    subgraph app["HomeSentinel .NET application"]
        api["API<br/>Bearer identity, roles, quotas, tenant-scoped reads"]
        gateway["Gateway replicas<br/>Durable, row-locked outbox publishers"]
        worker["Worker<br/>Event consumer, rules, synthetic enrichment"]
    end

    postgres[("PostgreSQL<br/>Identity, tenant data, outbox, results")]
    redis[("Redis<br/>Quotas, auth-version cache, completed-result cache")]
    kafka[("Kafka<br/>home-events and dead-letter topic")]

    browser -->|"UI, events and guard JPEG"| api
    api -->|"Guard JPEG by SMTP"| mail
    mac -->|"Direct Gmail SMTP with local settings"| mail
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

The API and gateway are separate processes. Direct gateway routes require a shared internal bearer token. The API proxy authenticates the user and role, overwrites the event tenant with the tenant in the session, then calls the gateway with the service token. The service token can act across tenants and must remain in the API/gateway secret store. The worker runs both the Kafka consumer and the synthetic vehicle enrichment loop. The event-only phone demo sends no frames; the separate browser guard uploads a bounded JPEG to the API for email. The Mac guard sends JPEGs directly to Gmail and is independent of the API, gateway, Kafka and Docker. See the guard flows below.

API, gateway and worker are separate processes using one application image. Default Compose runs one of each, plus one PostgreSQL, Redis and Kafka instance. The scale override adds an Nginx edge and supports API, gateway and worker replicas. Gateway publishers coordinate through PostgreSQL row locks and preserve order per tenant/camera; a broker ACK followed by a failed database commit can still redeliver. The optional observability profile adds Prometheus, Grafana, Jaeger and exporters. The [local Kubernetes bundle](../deploy/kubernetes/README.md) defines API/gateway/worker replicas, but cluster rollout and stateful-service recovery have not been verified there.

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

`202 queued_locally` means the outbox insert committed; it does **not** mean Kafka or the worker has processed the event. A paused tenant keeps its row pending. Multiple publishers lock different cameras concurrently; an earlier pending row prevents a later event for the same tenant/camera from being claimed. The database transaction stays open through Kafka publish and the `published` update, bounding duplicate risk to a crash after Kafka ACK. Kafka's idempotent producer does not make the PostgreSQL outbox and Kafka one atomic transaction. Direct gateway routes require a private API-to-gateway bearer token; the browser API proxy derives tenant scope from the verified user session before forwarding. `/api/home/events` publishes straight to Kafka and bypasses this outbox.

The gateway maintains `gateway_outbox_stats` per tenant/camera in the same database transaction as enqueue and publish. The status endpoint sums the camera-level counters instead of counting every historical outbox row. A one-time, advisory-locked migration backfills camera IDs and counters for existing rows. This bounds status work by the household's camera count. Operators can preview and delete up to 500 old published payload rows per run with `scripts/retain_gateway_outbox.sql`; pending rows and the separate processed event history are not selected. Heartbeat history and its processed receipt have a separate tenant-scoped 500-row cleanup in `scripts/retain_heartbeats.sql`; after its chosen expiry, `/api/events/{id}` returns 404 for that heartbeat. Incident history and receipts are not selected. Both procedures are manual and preview-first; there is no automatic retention or archive policy for long-running deployments.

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

## 5. Event-only phone camera and event journey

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

## 6. Browser guard: person detection and photo email

```mermaid
sequenceDiagram
    participant U as User
    participant B as Browser guard
    participant A as API
    participant P as PostgreSQL
    participant R as Redis
    participant M as SMTP server
    U->>B: Start guard; grant camera access
    B->>B: Load local COCO-SSD; detect people in frames
    B->>A: POST JPEG /api/guard/photo (bearer)
    A->>P: Read recipients for token tenant
    A->>R: Reserve rate limit for tenant and reason
    A->>M: Send JPEG as email attachment
    M-->>A: SMTP result
    A-->>B: Sent status or error
```

**Observed:** The model and pixel comparison run in the browser. The client sends the first detected person image, then attempts follow-up images while the detected person is moving, at least three seconds apart. It re-arms the initial person alert after five seconds without a detection; capture continues until disarmed or stopped by another condition. The UI also submits periodic heartbeat metadata through the gateway, but person-photo alerts themselves bypass the event outbox and Kafka. Evidence: [`wwwroot/guard.js:108`](../wwwroot/guard.js#L108), [`wwwroot/guard.js:127`](../wwwroot/guard.js#L127), [`wwwroot/guard.js:196`](../wwwroot/guard.js#L196).

**Observed:** The authenticated photo endpoint accepts owner/member writes, validates a JPEG up to 350,000 bytes, loads one to five tenant recipients, and rate-limits via Redis before SMTP. The owner alone can change recipients; the SMTP sender is deployment-wide. The device-token endpoints resolve a credential to exactly one tenant and camera. An SMTP response confirms server acceptance, not inbox delivery. Errors are returned to the browser UI; the browser has no durable photo queue or retry. The Android client described below has its own bounded queue and receipt protocol. Evidence: [`GuardCamera.cs:19`](../GuardCamera.cs#L19), [`GuardCamera.cs:41`](../GuardCamera.cs#L41), [`GuardCamera.cs:62`](../GuardCamera.cs#L62), [`Program.cs:48`](../Program.cs#L48).

**Observed:** This guard needs the page visible and the device awake. Camera loss triggers a local siren and an attempt to email the last frame; failure to load or run detection stops guard. It does not identify a person or establish intent. Evidence: [`wwwroot/guard.js:118`](../wwwroot/guard.js#L118), [`wwwroot/guard.js:192`](../wwwroot/guard.js#L192), [`wwwroot/guard.js:284`](../wwwroot/guard.js#L284).

## 7. Standalone Mac guard: capture and direct email

```mermaid
flowchart LR
    A["User: preview or arm"] --> B["AVFoundation camera"]
    B --> C["Vision person detection and selected zone motion"]
    C --> D["Bounded JPEG in memory"]
    D --> E["Private temporary MIME file"]
    E --> F["Direct Gmail SMTP"]
    G["Local recipient configuration"] --> F
    H["macOS Keychain"] --> F
```

**Observed:** Preview lets the user draw an optional rectangular region saved locally. Armed capture uses Apple Vision for people and frame differences for movement in that region. A person triggers an image and moving people may trigger follow-ups; region motion has its own 30-second limit. Camera loss stops capture and triggers an alarm and an email attempt. Evidence: [`mac-guard/HomeSentinelGuard.swift:495`](../mac-guard/HomeSentinelGuard.swift#L495), [`mac-guard/HomeSentinelGuard.swift:614`](../mac-guard/HomeSentinelGuard.swift#L614), [`mac-guard/HomeSentinelGuard.swift:788`](../mac-guard/HomeSentinelGuard.swift#L788), [`mac-guard/HomeSentinelGuard.swift:894`](../mac-guard/HomeSentinelGuard.swift#L894).

**Observed:** Sender and recipients are local to the Mac app, the password is in Keychain, and curl sends directly to Gmail. Each mail uses a private temporary MIME file removed after sending; abrupt termination can leave a temporary file. Email failure is signaled locally; failed messages are not queued. Preview has an explicit photo-email test. This app does not use web recipient settings, the API, Kafka or Docker. Evidence: [`mac-guard/GuardMail.swift:40`](../mac-guard/GuardMail.swift#L40), [`mac-guard/GuardMail.swift:210`](../mac-guard/GuardMail.swift#L210), [`mac-guard/HomeSentinelGuard.swift:544`](../mac-guard/HomeSentinelGuard.swift#L544), [`mac-guard/HomeSentinelGuard.swift:911`](../mac-guard/HomeSentinelGuard.swift#L911).

**Unknown:** Detection accuracy, email latency and capture behavior with a locked screen on a particular Mac have not been established by the source or the synthetic tests. The app requires camera and Keychain access and a live network; it does not locate lost devices.

## 8. Android guard: native camera, pairing and bounded photo retry

```mermaid
flowchart LR
    owner["Owner portal"] -->|"Create 5-minute single-use pairing"| api["API / NativeGuard.cs"]
    owner -->|"QR: HTTPS server + camera + temporary code"| phone["Android native guard"]
    phone -->|"Exchange code; server stores token hash"| api
    phone --> local["CameraX + bundled LiteRT person detector"]
    local --> queue["Keystore-encrypted bounded SQLite photo queue"]
    queue -->|"JPEG + scoped token + stable event ID"| api
    api --> receipts["PostgreSQL receipt: sending / sent / unknown"]
    api -->|"Once per reserved photo ID"| smtp["SMTP sender"]
    phone -->|"Heartbeat and frame age"| api
    api -->|"Missing state/frames or error"| alerts["Tenant dashboard alert"]
```

**Implemented in source:** owner-managed one-time pairing with an atomic code exchange, camera-scoped device credentials, device liveness separate from simulated camera events, bounded encrypted client photo retries and a server photo-content receipt. SMTP and images bypass the event gateway/Kafka; receipts store hashes, not images. API instances coordinate the liveness/retention sweep with a PostgreSQL advisory lock. Intentional stop is distinct from missing heartbeats. The liveness fields are self-reported by the client, not verified proof of capture.

**Delivery limit:** a receipt prevents retrying SMTP after a successful or uncertain attempt. An uncertain SMTP result or process death can lose an email; there is no exactly-once/inbox-delivery guarantee. Existing native callers without an event ID keep their original direct-send behavior. Receipts retain at least seven days; the Android queue refuses photos older than 24 hours. Background cleanup can be delayed by Android.

**Device limit:** CameraX runs in a user-started foreground service; flash may be manual or follow a local-time lighting window while monitoring is armed. No background camera auto-start, remote streaming, continuous recording, infrared night vision, or offline email/push is implemented. Locked-screen operation, actual inference/thermal behavior and an overnight soak must be verified on the target phone. Evidence: [`android-guard/`](../android-guard/README.md), [`NativeGuard.cs`](../NativeGuard.cs), [`GuardCamera.cs`](../GuardCamera.cs), [`wwwroot/native-guard.js`](../wwwroot/native-guard.js).

## State and acknowledgement reference

| Stage | Durable state / signal | What it proves |
| --- | --- | --- |
| API `202 queued_locally` | PostgreSQL `gateway_outbox.state=pending` | The gateway accepted and stored the event. |
| Gateway `published` | Kafka acknowledged; PostgreSQL outbox updated | Kafka received a publish attempt. Worker processing is still separate. |
| Worker `processed` | Tenant event ledger and history committed | Event and matching rule effects were saved; offset commit follows. |
| Dead-letter publish | Original invalid message sent to `home-events-dead-letter` | Validation failed; no normal event history was written. |
| Enrichment `pending` / `failed` / `completed` | PostgreSQL `vehicle_enrichments` row | Synthetic result is queued, exhausted retries, or available. |

## Limits of this implementation

- PostgreSQL must be available for the gateway to accept new events. If Kafka is unavailable or forwarding is paused, accepted events stay pending in the outbox; old published payloads have preview-first manual cleanup, not automatic retention.
- The default stack has one broker, database, cache and gateway. The scale profile can run multiple API, worker and gateway processes, but broker/database/cache/edge remain singletons and local replicas do not establish high availability or a measured throughput target.
- There is no RTSP ingestion, video storage, real ALPR, external AI provider or production cloud deployment. The Kubernetes bundle is a local demonstration, not verified failover.
- API access is authenticated and tenant-scoped, except the single-use pairing exchange and separately token-protected device routes. Gateway routes require a shared internal service token; browser cameras have no separate device identity.
- The code does not implement remote device location, a device-tracking backend, production delivery guarantees, or persistent guard-photo history. The browser guard and Mac guard have different configuration and delivery paths.
