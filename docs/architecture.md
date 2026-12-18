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
    F --> P{"Optional AI reaches 60 seconds of presence?"}
    P -->|"Yes"| Q["Create person_lingering with duration"]
    Q --> J
    P -->|"No"| G{"More than 15% changed pixels and 30 seconds since motion?"}
    G -->|"Yes"| H["Create motion_detected event with new UUID"]
    G -->|"No"| R{"60 seconds since last heartbeat?"}
    R -->|"Yes"| I["Create heartbeat event with new UUID"]
    R -->|"No"| E
    H --> J["POST event metadata to authenticated gateway proxy"]
    I --> J
    J -->|"Accepted"| K["UI polls household data and alerts"]
    J -->|"Request fails"| L["Show send error; no media saved"]
    K --> E
    L --> E
    E -->|"Tab hidden, leaves Home, track ends or schedule closes"| M["Stop media tracks and sampling timer"]
    M -->|"Scheduled window returns while Home view visible"| B
```

Frame comparison detects image changes. The optional COCO-SSD pass adds one presence event per episode, with a reset after five seconds without a detection. The browser submits camera ID, event type, timestamp and event ID; it does not submit frames or video. A motion event takes priority over a heartbeat when both are due. When the simulator is open the UI tracks the latest event in the current tab and polls gateway state separately from worker processing state. The optional schedule lives in page memory, checks every 10 seconds, and stops the camera when the page is hidden or outside the selected window. Foreground notifications use visible-page polling. Optional [Web Push](#early-warning-delivery) uses a separate server-side path.

### Quick camera

[`camera.html`](../wwwroot/camera.html) and [`camera.js`](../wwwroot/camera.js) support a local trial without signing in. The tab samples frames up to four times per second at 80 × 60. [`placement.js`](../wwwroot/placement.js) checks brightness in the selected rectangle. A pixel counts if it changes by more than 30 luminance levels both before and after subtracting mean frame drift. The count must exceed the smaller of 15% of the selected rectangle and 5% of the full frame. These are heuristics. No frames leave an unlinked local trial. A stalled feed stops monitoring after five seconds. Where frame presentation callbacks are unavailable the media clock fallback may miss a stall.

[`QuickCamera.cs`](../QuickCamera.cs) maps owner-only status, invite and revoke routes under `/api/guard/quick-camera/zones/{camera}`. The dashboard generates a QR for its own non-loopback HTTPS origin. A five-minute secret travels in the URL fragment and is removed from the address bar. The receiving browser sends it only on explicit confirmation. A single conditional PostgreSQL update consumes it and installs a 12-hour session scoped to a household and zone. The database stores hashes. The browser holds the session in memory. Owner membership, disabled status and auth version are checked at claim and on each signal. The grant survives normal dashboard token expiry.

`POST /api/guard/quick-camera/claim` and `POST /api/guard/quick-camera/signal` exchange and use a separate Camera credential. Both have IP quotas. Valid signals also consume household quota. Camera grants accept `heartbeat`, `motion_detected`, `asset_motion`, `person_seen` and two camera health signals. Person sightings and health signals go directly to the live warning window. The API fixes the tenant, zone, event ID and time before forwarding to the existing gateway. During monitoring the client sends an initial heartbeat, then signals roughly every 60 seconds when idle and at most one motion event per 30 seconds. Gateway acceptance confirms queueing only. The tab has no durable retries. Revocation prevents further authorized signals and is detected by the tab on its next request.

### One-tap protection and optional incident evidence

The camera screen has one start action. Signed-out visitors can start local monitoring without an authentication request. The owner can start a linked quick camera in the signed-in tab. Zone selection lives in device settings and is independent of the physical lens. After permission, the browser checks available video inputs and offers a switch when more than one is available. Switching releases the old stream before requesting the next one. Fast monitoring restarts its countdown. Manual preview resets the area for the new view. A one-use, short-lived navigation nonce selects a zone and carries the UI choice via sessionStorage. Requests to `/api/guard/quick-camera/zones/{camera}/watch/{action}` still require owner authorization and a camera in the authenticated household. This does not replace an existing QR grant. Initial one-tap monitoring runs a 15-second check after the countdown and then uses balanced checks. Manual setup retains its power-mode selector. A scoped sensor pulse can wake video. Two person reports separated by 30 seconds inside the two-minute window can raise priority without identifying anyone.

[Evidence.cs](../Evidence.cs) accepts an optional JPEG and silent WebM or MP4 clip in a single bounded request, up to 1,000,000 bytes including at most 200,000 JPEG bytes. Container signatures are checked, without full decoding or transcoding. The browser crops to the watch rectangle and records a canvas stream for about five seconds after a signal. Unsupported recording falls back to JPEG. The camera client requires opt-in. A QR session additionally needs the server-side invitation flag `evidence=1` to write to `/api/guard/quick-camera/evidence`. Authorization is scoped to the resolved camera and checked at upload. Camera credentials never grant read access. Like event reports, uploads are device assertions and may be fabricated by a compromised sender.

Owner-only list, read and delete routes live under `/api/guard/evidence`. Media never enters the broker, service worker cache, public static files or push payload. The UI fetches blobs on demand and revokes object URLs when closed. PostgreSQL serializes writes per household with a transaction advisory lock and keeps the latest 12 entries. Queries exclude items after 24 hours. API cleanup runs on startup and every 10 minutes. This bounds primary rows, not backups or WAL. Files are not encrypted separately by the application. The API initializes guard schemas after identity tables, and the worker initializes only its processing tables.

### Night signals and household feedback

The owner can opt into a receive capability at invitation time with `?night=1`. This flag is copied to the active camera grant only when a new code is claimed. A separate `?sensor=1` role uses the same owner and credential checks in a distinct table (`quick_sensors`). Sensor tokens can only submit `sensor_ready`, `door_vibration` or `vehicle_movement` to the sensor variant. They cannot poll for activity, read dashboard data, submit camera motion or send photos. Sensor liveness goes to Redis only. A signed-in owner or member can also submit a door or vehicle report to `POST /api/guard/night/sensor`. Tenant, timestamp and event ID come from the server.

[`NightGuard.cs`](../NightGuard.cs) writes a random pulse for eight seconds only after the gateway accepts an event with 202. Redis keys separate tenants, zones and source classes. The dashboard simulator does not publish pulses. Camera grants with explicit receive scope can poll `POST /api/guard/quick-camera/night` for sensor pulses. Paired native devices can poll `GET /api/guard/device/night` for sensor or quick camera pulses. Both use per-IP and household quotas. Responses carry only an opaque ID or null. Redis outages can drop a pulse. It is never replayed from Kafka. The on-device monitoring session must be armed and opt in to lighting. The server has no command to start the camera remotely.

[`night.js`](../wwwroot/night.js) polls about every 2.5 seconds when linked and either waiting or viewing a dark scene, rejects stale responses and debounces pulse IDs. A five-second check can use the torch, skip exposure changes, and run up to four optional local person inferences on the selected crop after settling. Motion monitoring continues separately. Positive inference contributes to a motion event, without photo upload. Optional Web Audio processing samples RMS level locally. Only the camera page requests microphone permission and only through a separate opt-in checkbox. Sensor and camera pages stop on visibility loss. A reported battery under 15% while discharging prevents browser illumination. Thermal controls inside Android's native guard do not apply to browsers.

Quick health flags are advisory and retained in Redis for 85 seconds per zone/role. They are not proof of device identity, independence, complete coverage or continuous operation. Signed-in sensors and the native client have separate liveness behavior. The snapshot uses the latest 100 incidents and 100 alerts of the current tenant. It groups the first occurrence of each enabled physical or visual type by zone within two minutes. A combination raises review priority. The result does not prove a common cause or independent hardware.

At least three prior explicit labels of the same type in the same zone and day/night band are required for feedback advice. Night is 18:00–06:00 Vietnam time. If at least two thirds were false alarms, suggest checking placement. Repeated suspicious labels and entirely normal histories provide context. With five distinct prior dates and no earlier occurrence in the current band the system can flag a different time of day. Only the bounded snapshot is used. This selection is biased, can include synthetic submissions and does not establish incidence rates. No automatic suppression, learned identity, behavioral prediction or cross-household training occurs.

### Mounted phone sensors

[`sensor.js`](../wwwroot/sensor.js) subscribes only after a user action. [`detection.js`](../wwwroot/detection.js) estimates the resting acceleration vector and noise from three seconds of readings. It compares subsequent vectors to that baseline at most 50 times per second. The threshold is the larger of six times the estimated noise and a floor of 1.2 m/s² for doors or 1.6 m/s² for vehicles. These are initial heuristics, not measured accuracy guarantees.

Door and vehicle reports follow the same authenticated, tenant-scoped gateway and worker path as camera motion. They skip the camera heartbeat update. The worker stores events and applies the household's `sensorEnabled` and `lingeringEnabled` rules to individual alerts. The API and the visible dashboard correlate recent enabled signals within each zone using only the current household snapshot. There is no server-side prediction model or cross-device identity matching.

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

**Observed:** The model and pixel comparison run in the browser. The client sends the first detected person image, then attempts follow-up images while the detected person is moving, at least three seconds apart. It re-arms the initial person alert after five seconds without a detection; capture continues until disarmed or stopped by another condition. The UI also submits periodic heartbeat metadata and prolonged-presence events through the gateway, but person-photo alerts themselves bypass the event outbox and Kafka. Evidence: [`wwwroot/guard.js:108`](../wwwroot/guard.js#L108), [`wwwroot/guard.js:127`](../wwwroot/guard.js#L127), [`wwwroot/guard.js:196`](../wwwroot/guard.js#L196).

**Observed:** The authenticated photo endpoint accepts owner/member writes, validates a JPEG up to 350,000 bytes, loads one to five tenant recipients, and rate-limits via Redis before SMTP. The owner alone can change recipients; the SMTP sender is deployment-wide. The device-token endpoints resolve a credential to exactly one tenant and camera. An SMTP response confirms server acceptance, not inbox delivery. Errors are returned to the browser UI; the browser has no durable photo queue or retry. The Android client described below has its own bounded queue and receipt protocol. Evidence: [`GuardCamera.cs:19`](../GuardCamera.cs#L19), [`GuardCamera.cs:41`](../GuardCamera.cs#L41), [`GuardCamera.cs:62`](../GuardCamera.cs#L62), [`Program.cs:48`](../Program.cs#L48).

**Observed:** This guard needs the page visible and the device awake. Camera loss triggers a local siren and an attempt to email the last frame; failure to load or run detection stops guard. It does not identify a person or establish intent. Evidence: [`wwwroot/guard.js:118`](../wwwroot/guard.js#L118), [`wwwroot/guard.js:192`](../wwwroot/guard.js#L192), [`wwwroot/guard.js:284`](../wwwroot/guard.js#L284).

## 7. Laptop monitoring and optional household link

```mermaid
flowchart LR
    A["User: preview or arm"] --> B["AVFoundation camera"]
    B --> C["Vision person detection and selected zone motion"]
    C --> D["Bounded JPEG in memory"]
    D -->|Optional| E["Private temporary MIME file"]
    D -->|Optional| I["Encrypted local archive"]
    H --> I
    C <-->|Optional signals| J["Loopback API and zone pulses"]
    E --> F["Direct Gmail SMTP"]
    G["Local recipient configuration"] --> F
    H["macOS Keychain"] --> F
```

**Observed:** Preview lets the user draw an optional rectangular region saved locally. Armed capture uses Apple Vision for people and frame differences for movement in that region. A person triggers an image and moving people may trigger follow-ups; region motion has its own 30-second limit. Camera loss stops capture and triggers an alarm and, if enabled, an email attempt. Evidence: [`mac-guard/HomeSentinelGuard.swift:592`](../mac-guard/HomeSentinelGuard.swift#L592), [`mac-guard/HomeSentinelGuard.swift:771`](../mac-guard/HomeSentinelGuard.swift#L771), [`mac-guard/HomeSentinelGuard.swift:913`](../mac-guard/HomeSentinelGuard.swift#L913), [`mac-guard/HomeSentinelGuard.swift:1027`](../mac-guard/HomeSentinelGuard.swift#L1027).

**Observed:** Sender and recipients are local to the Mac app, the password is in Keychain, and curl sends directly to Gmail. Each mail uses a private temporary MIME file removed after sending; abrupt termination can leave a temporary file. Email failure is signaled locally; failed messages are not queued. Preview has an explicit photo-email test. Mail delivery is independent of the local API and web recipient settings. Evidence: [`mac-guard/GuardMail.swift:40`](../mac-guard/GuardMail.swift#L40), [`mac-guard/GuardMail.swift:210`](../mac-guard/GuardMail.swift#L210), [`mac-guard/HomeSentinelGuard.swift:822`](../mac-guard/HomeSentinelGuard.swift#L822), [`mac-guard/HomeSentinelGuard.swift:1056`](../mac-guard/HomeSentinelGuard.swift#L1056).

**Unknown:** Detection accuracy, email latency and capture behavior with a locked screen on a particular Mac have not been established by the source or the synthetic tests. Local detection needs camera access. Keychain is used for mail and the optional local archive. Only remote features need networking.

[GuardArchive.swift](../mac-guard/GuardArchive.swift) stores up to 20 AES-GCM encrypted entries. The timestamp and event label are inside the encrypted payload. The filename contains a timestamp and a random identifier and is authenticated. Pruning runs at startup, on save and view, and every five minutes while running. The dedicated browser mode in [camera.js](../wwwroot/camera.js) keeps the camera active while visible. [laptop.js](../wwwroot/laptop.js) uses a separate IndexedDB archive with a 12-image cap per origin and profile. PBKDF2-SHA256 derives a nonextractable AES-GCM key using a random salt per recording session. Only encrypted JPEGs and their time, salt and IV persist. Both archives expire at 24 hours. Closed applications cannot run cleanup. These are independent of the household media API.

[QuickCamera.cs](../QuickCamera.cs) keeps laptop credentials in a separate table with the same owner, version, household and zone checks as other quick grants. Only laptop claim and signal requests accept them. Polling uses a dedicated 12-hour credential after a single-use five-minute invitation. The Mac client only contacts the loopback API and refuses redirects. The browser uses the current origin. [NightGuard.cs](../NightGuard.cs) gives sensor pulses priority, then allows a laptop to read a camera pulse and a web camera to read a laptop pulse. Pulses expire after eight seconds and never imply a verified intrusion. The link is best effort and independent of local monitoring.

### Early warning delivery

[EarlyWarnings.cs](../EarlyWarnings.cs) maintains one locked PostgreSQL row per tenant and camera. Up to 32 recent signals are evaluated over two minutes using API receipt time. Repeated impacts at least 25 seconds apart, combinations of physical and visual activity, and suspected tampering increase priority. This does not prove the sources are independent. Worker deduplication still groups regular alerts by five-minute buckets. Live escalation bypasses this grouping. The dashboard reads the active window every five seconds while visible. It shows the last five steps. Last state remains stored until the next signal or deletion of the zone.

The alert path accepts signed-in sensor reports, signed-in camera submissions marked `?live=1`, quick camera and sensor grants, and native device signals. Authentication limits reporting authority by household or device. It does not attest to the origin of a reading. For gateway events the API records warnings on HTTP 202 before worker consumption. Direct native and camera health metadata bypass Kafka. A failure between gateway acceptance and window update can lose a live warning. Kafka replay never triggers late pushes. Motion alone stays in the live view. Higher priority bypasses the one-minute push cooldown. Native offline alerts enqueue via a PostgreSQL trigger. The queue and subscriptions are initialized by the API only.

[GuardPush.cs](../GuardPush.cs) registers one browser endpoint for one authenticated user and household at a time. Subscriptions are capped at ten per user per home. The endpoint and encryption material are sensitive and should be protected in the database and backups. Each claim checks current membership, disabled flag and token version. Claims use short leases with `SKIP LOCKED`. Workers send encrypted severity and queue ID using VAPID with redirects disabled and a fixed provider allowlist. The HTTP request is excluded from tracing. The queue allows up to three attempts for transient failures, discards jobs older than 90 seconds and retires subscriptions on 404 or 410. A provider can retain the message for up to 60 more seconds. Delivery can be duplicated or lost. Acceptance does not confirm receipt or human review. The service worker displays a generic notification and only navigates to the local dashboard.

[Placement checks](../wwwroot/placement.js) run on 80 × 60 samples. Camera nhanh has one watch rectangle and an optional nested asset rectangle with a separate cooldown. A coarse 8 × 6 contrast reference from the armed view helps detect sustained large changes. The obstruction check requires previous illumination followed by persistent darkness. Timers reset across gaps and torch transitions. An ordinary light switch or a large foreground object can trigger a warning. These tests do not classify theft or track a person.

### Battery-aware camera lifecycle

The quick web client and Android guard default to balanced checks. Event-only mode has no periodic opening. Continuous mode preserves the long-running video path. The user first arms a session locally. In either intermittent mode a cue starts a 15-second check, while balanced mode also opens for 10 seconds after a 60-second rest. Additional evidence can extend a check to 60 seconds. A sleeping camera cannot detect visual motion. A pulse has no authority to arm a stopped device.

On the web, waiting stops video tracks, clears the video element and retains only explicitly selected audio or linked triggers. A quick heartbeat can carry `waiting` as health. Heartbeats describe session liveness and do not certify video. The screen still needs to stay awake. Hiding the page stops the whole session, including the microphone. The page pins the previous camera ID for reacquisition when available and discards tracks returned after cancellation.

On Android, [PowerPolicy](../android-guard/app/src/main/java/com/homesentinel/guard/PowerPolicy.java) uses monotonic time. The service detaches the CameraX analyzer and observers, unbinds the use case and releases its wake lock between checks. During standby it registers accelerometer and ambient-light listeners where available. Optional same-zone polling costs network power and can be delayed by sleep. A fresh `waiting` heartbeat carries no frame or torch. The native sweep checks for missing heartbeats after 90 seconds and uses frame staleness only in `watching`. An optional `reserveMinutes` is an estimate to 20% from observed session discharge. Only the latest value is kept. The dashboard hides forecasts on stale devices.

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

**Device limit:** CameraX runs in a user-started foreground service; flash may be manual or follow a local-time lighting window while monitoring is armed. No background camera auto-start, remote streaming, continuous recording, infrared night vision, or offline email is implemented. Locked-screen operation, actual inference/thermal behavior and an overnight soak must be verified on the target phone. Evidence: [`android-guard/`](../android-guard/README.md), [`NativeGuard.cs`](../NativeGuard.cs), [`GuardCamera.cs`](../GuardCamera.cs), [`wwwroot/native-guard.js`](../wwwroot/native-guard.js).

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
- API access is authenticated and tenant-scoped, except the single-use pairing exchange and separately token-protected device routes. Gateway routes require a shared internal service token. Quick cameras have temporary event grants. Other browser cameras use the household session.
- The code does not implement remote device location, a device-tracking backend, production delivery guarantees, or indefinite guard-photo retention. The browser guard and Mac guard have different configuration and delivery paths.
