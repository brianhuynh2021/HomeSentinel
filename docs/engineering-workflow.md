# Engineering workflow for HomeSentinel

This document turns Understand → Design → Execute → Verify into a practical workflow for this repository. Not every change needs a large design, TDD, or a benchmark; choose verification appropriate to the scope and risk.

The [current architecture diagrams](architecture.md) show the deployed component roles and event acknowledgement sequence. The [large-scale design](system-design-100m.md) remains a proposal.

## 1. Understand: find evidence

- Read the [README](../README.md) and relevant code and tests. Identify current behavior, inputs, outputs, failures, and limitations. Reference paths and functions when explaining findings.
- Distinguish simulated events, browser-based motion detection, and real video ingestion. There is currently no RTSP connection service or video storage; a heartbeat does not prove a camera is streaming video.
- The optional laptop guard in `wwwroot/guard.js` sends a bounded JPEG directly to the authenticated API for SMTP delivery. Its recipient is stored per tenant; SMTP credentials stay in server environment variables. Browser visibility, power, network and SMTP availability limit its reliability.
- The standalone macOS companion in `mac-guard/` uses AVFoundation and turns off the display after its first camera frame; macOS must require a password immediately. It sends Gmail alerts directly over TLS with the App Password in Keychain, so it does not depend on the portal, API, or Docker. Its optional local-time schedule keeps the Mac awake while waiting, then starts and stops capture at the selected times while the app runs. Verify camera capture and email on the target locked Mac before treating the mode as available. Intentional stop sends no alert. The installer DMG contains no credentials.
- Identify tenant boundaries, security, data, and external dependencies before proposing changes.

### Current system map

| Component | Responsibility and location |
| --- | --- |
| Browser | UI and local detection in `wwwroot/`; event demo sends metadata, while browser guard uploads bounded alert JPEGs for email. |
| API | `Program.cs`, `Identity.cs`, `Quota.cs`, `HomeSecurity.cs`, `GuardCamera.cs`: authentication, quotas, tenant-scoped state and guard email. |
| Android guard | `android-guard/`: CameraX foreground service, bundled LiteRT detector, QR pairing, Keystore-encrypted token/photo queue; `NativeGuard.cs` handles pairing, liveness and photo receipts. Native photos use API/SMTP directly, outside the event outbox. |
| Mac guard | `mac-guard/`: separate native camera, detection, local recipient settings, Keychain and direct Gmail delivery. |
| Gateway | `Gateway.cs`: writes events to a PostgreSQL outbox, then a publisher sends them to Kafka. The API proxy derives the tenant from the signed-in session and authenticates to gateway with a shared internal bearer token. |
| Worker | `HomeWorker` in `HomeSecurity.cs`: consumes Kafka, validates events, writes results and alerts to PostgreSQL, then commits offsets; invalid events go to a dead-letter topic. |
| Infrastructure | `compose.yaml`: PostgreSQL, Kafka, and Redis; `Observability.cs` and the observability profile provide metrics and traces. |

Typical flow: browser/simulator → API proxy → gateway outbox → Kafka `home-events` → worker → PostgreSQL → API/dashboard. The `/api/home/events` endpoint sends directly to Kafka for testing and bypasses the outbox. The gateway acknowledges after saving to the outbox; Kafka acknowledgement does not mean the worker has processed the event. Redelivery can occur, and processing uses event IDs to avoid duplicate effects.

Consider these constraints when changing the system: gateway replicas coordinate outbox claims with PostgreSQL row locks held until Kafka ACK and database commit; an operator can run the preview-first bounded cleanup in `scripts/retain_gateway_outbox.sql` for old published payloads, but no automatic outbox retention exists; PostgreSQL is required to accept events; Kafka or worker outages create a backlog; Redis failures cause protected API requests to fail closed; and local stateful services still run as single instances, so the stack does not establish high availability. The phone camera depends on page visibility, device behavior, and browser permissions. See the README for specific limits and configuration.

## 2. Design: define the problem before the solution

Write down the goal, scope, assumptions, acceptance criteria, and failure cases. For architectural changes, compare options, trade-offs, and operational needs; do not add Kafka, Redis, or services just because a template suggests them. Record lasting decisions in `docs/` when useful.

Supporting 1,000 cameras is an **unproven design goal**, not the same as 1,000 events per second. Before designing ingestion, establish camera types and protocols, resolution, FPS, bitrate, video analysis and retention, event frequency, SLOs, tolerated outages, and hardware. Estimated incoming bandwidth is the sum of camera bitrates; for example, 1,000 streams × 2 Mb/s ≈ 2 Gb/s before overhead. This calculation does not establish capacity.

Evaluate processing video at the edge and sending only events (less central bandwidth, but edge operations are required) versus sending streams to a central ingestion cluster (centralized, but bandwidth and resource intensive). If multiple workers are required, consider camera assignment with leases and fencing, recovery after node failure, bounded queues, a frame-dropping or backpressure policy suited to requirements, lag monitoring, and avoiding synchronized retries. Kafka currently carries events and is not automatically a video store. The existing PostgreSQL/Redis setup and 12 local partitions do not prove readiness for a new workload. See also the [large-scale design proposal](system-design-100m.md).

## 3. Execute: implement and test

For new behavior or risky bugs, write a behavioral test first when practical, run it to confirm it fails for the expected reason, then implement and rerun it. For small changes, choose proportional verification. Keep changes focused and handle cancellation, timeouts, and cleanup for long-lived connections.

When a real camera connection service is specified, define at least these test criteria: successful connection; invalid URL; timeout; disconnection; bounded reconnect with backoff; cancellation and resource cleanup. Use a fake server/clock or synthetic stream; define thresholds and behavior before writing tests. This is a plan, not an existing feature or test suite.

## 4. Verify: check and report

- Review correctness, failures, races, resources, security, and maintainability as appropriate. For a code review, give file/line, severity, root cause, reproduction, and a proposed fix; distinguish suspicion from confirmed defects.
- Android checks: `cd android-guard && ./gradlew testDebugUnitTest lintDebug assembleDebug`; locked-screen camera, model inference, torch, TLS, Keystore and battery/thermal behavior still require a target Android device. `node tests/native_guard_ui_test.js` covers the portal pairing flow; native backend tests use isolated PostgreSQL/Redis and a fake SMTP mailer.
- Quick UI check: `node tests/pwa_shell_test.js`. Build: `dotnet build` or `docker compose build` when the respective tool is available.
- CI in [.github/workflows/ci.yml](../.github/workflows/ci.yml) runs the PWA test and a set of integration tests after starting Compose. Other tests and their prerequisites are in the README. Integration tests write data; `gateway_integration.py` and `quota_integration.py` also stop and restart services. Do not run them while another task depends on the stack. CI uses `docker compose down -v` in its isolated environment; do not copy the volume-deletion command into an environment containing data that must be kept.
- Report commands run, results, checks not performed and why. Update documentation when behavior or operations change.

### Reproducible benchmarks

Benchmark when needed to answer a performance question. Define the workload, hardware, configuration, versions, data, warm-up and measurement duration, run count, and safe stopping limits; use synthetic data. For the current system, `scripts/load_test.py` measures events through the gateway and `scripts/http_scale.js` generates HTTP load; both write events to the database. See the README for instructions and limitations; the [existing benchmark](benchmark-local.md) does not establish an improvement or capacity.

For future video ingestion, try 1, 10, 50, and 100 simulated cameras subject to hardware limits, increasing further only when stable. Measure CPU, memory, input/output FPS, throughput, p50/p95/p99 latency with clearly defined start and end points, dropped frames, reconnection time, network usage, and queue lag. Record sample counts, errors, and stopping thresholds; mark missing instrumentation as “not measured” rather than guessing. Repeat under equivalent data and conditions before identifying a bottleneck or claiming improvement. Analyze the complexity of critical operations when useful.

## Suggested learning rhythm

If it fits your schedule: 20 minutes of active recall, 30 minutes of core concepts, 20 minutes of independent coding without AI, 60 minutes of AI-assisted engineering, and 20 minutes of review, testing, and explaining the result. This is a 150-minute suggestion, not an automated schedule or a repository requirement.
