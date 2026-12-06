# HomeSentinel — camera event processing demo

A home security portfolio demo focused on camera events, a durable .NET gateway, Apache Kafka, a .NET worker and PostgreSQL. A browser can detect basic motion from a phone or laptop camera; the optional laptop guard can email an alert photo. Other person and vehicle detections are simulated. This is not a certified alarm system or a theft detector.

For repository-specific AI-assisted engineering guidance, architecture context, testing and benchmark practices, see [engineering workflow](docs/engineering-workflow.md) and [agent instructions](AGENTS.md).

## Start

Start Docker Desktop and use Docker Compose v2 from this repository directory. On a fresh checkout, create the ignored `.env` file with a private signing key before starting; this Bash command requires OpenSSL and refuses to overwrite an existing `.env`:

```bash
(umask 077; set -C; printf 'AUTH_SIGNING_KEY=%s\n' "$(openssl rand -hex 32)" > .env)
docker compose build api
docker compose up -d --no-build
docker compose ps
curl --retry 15 --retry-connrefused --retry-delay 2 -fsS http://127.0.0.1:8080/api/health
```

Open http://localhost:8080. The local demo owner defaults to `demo` / `local-demo-change-me`; set `HOMESENTINEL_USER` and a password of at least 12 characters in `.env` **before the first database initialization** to choose different credentials. If `.env` already exists, keep it and ensure it contains an `AUTH_SIGNING_KEY` of at least 32 bytes. Never commit or share this file. The API health check should return `"status":"ok"`; if startup fails, inspect `docker compose logs --tail=100 api worker gateway kafka`.

When not using the demo, run `docker compose stop` to free its running resources; resume with `docker compose up -d` without rebuilding. `docker compose down` also removes its containers but retains named data volumes. Do not add `-v` unless you intend to delete those volumes.

The API, worker and gateway use the same `homesentinel-app:local` image. Build it once through the API service before starting Compose; worker and gateway never pull an image with that local tag from a registry. The Dockerfile reuses a NuGet package cache across builds. The default stack does not start Nginx; it is enabled by the scale override or the optional observability profile. The monitoring stack is optional and adds several containers. To inspect actual resource use, run `docker stats` and `docker system df`.

`topic-init` is a one-time setup container: after `docker compose up`, Docker Desktop shows it as stopped even though topic creation completed. Containers from a previously used observability profile can also remain listed as stopped. Stopped containers use no CPU or RAM; removing them does not remove named volumes. `topic-init` will be created again the next time Compose starts the stack.

The app image uses the .NET 8 `jammy-chiseled-extra` runtime, which retains ICU and time zone data for application compatibility. API, worker and gateway share its image layers on disk. On an arm64 local build, the image measured 226 MB versus 322 MB with the previous Debian runtime; image sizes can change with base-image updates. This does not reduce Kafka, PostgreSQL, or Docker Desktop's own memory use. For a smaller local stack, avoid the `observability` and `scale` profiles unless you need them.

Repeated builds can leave dangling images and BuildKit cache on disk. Check `docker system df` first. `docker image prune -f` removes unused dangling images; `docker image prune -af` also removes unused tagged images across **all** Docker projects, so those projects may need to pull or rebuild them later. `docker builder prune -af` removes unused build cache across all projects, including the NuGet cache, so later builds may take longer. These commands do not delete running containers or named data volumes. Do not run `docker compose down -v` to free space unless you intend to delete the demo data.

Redis provides shared request quotas, a short-lived authorization-version cache and a bounded cache for completed synthetic vehicle results.

## Architecture

See the [current architecture and detailed flow diagrams](docs/architecture.md) for implemented components, trust boundaries, sign-in and quota, outbox publishing, worker processing, synthetic enrichment, phone-camera events and acknowledgement states. The [large-scale system design](docs/system-design-100m.md) describes a proposed architecture rather than deployed behavior.

To study and present the implementation one flow at a time, use the [Vietnamese architecture walkthrough](docs/architecture-walkthrough-vi.md). Each flow explains the steps, failure paths, design trade-offs, relevant code and a short interview explanation.

For hands-on practice, see the [nine system design exercises in Vietnamese](docs/thuc-hanh-9-nguyen-tac.md), including history filters, paced recovery, retention and rollout checks.

For interview practice, see the [system design questions](docs/system-design-interview-vi.md), the [read-only local MCP](interview-mcp/README.md), and the [Understand Anything graph](.ua/knowledge-graph.json). The graph metadata records the analyzed commit and is a snapshot, not live architecture.

Apache Kafka runs in single-node KRaft mode with its data in the `kafka-data` volume. This is a new broker: existing Redpanda topic records and consumer offsets are not migrated.

The local Kafka heap defaults to 128–256 MiB; set `KAFKA_HEAP_OPTS` to raise it for load experiments if needed. This is a heap setting, not a limit on the broker's total memory. The broker health check runs every 30 seconds and requires three failures to report an unhealthy broker, after the startup grace period.

Phone browser or simulator → .NET gateway (PostgreSQL outbox) → Apache Kafka → .NET worker → PostgreSQL → home dashboard. Broker acknowledgement and worker processing are separate. This demo uses at-least-once delivery with idempotent database processing, not exactly-once delivery.

## Home monitoring (simulated)

Open the home dashboard. The three configured camera zones are the front yard, gate and back yard. Use **Tạo sự kiện thử** to simulate a person near a vehicle, an unknown vehicle, a vehicle leaving a zone, or a camera heartbeat. Select **01:00 giả lập** to test the default 23:00–05:00 person rule at any time of day. The timestamp is intentionally simulated, not evidence of an actual occurrence.

The rule form enables/disables each alert kind, sets the Vietnam-time person-alert window and duration threshold (equal start/end means all day). Other vehicle rules apply at all hours. Camera status uses a five-minute heartbeat timeout; the worker checks for offline cameras about every 30 seconds. Any simulated event counts as a heartbeat. Simulated cameras do not automatically send heartbeats; expect them to become offline unless events are sent. Mark an alert **Đã kiểm tra** or **Báo nhầm**. Notifications can be enabled via the button and work only while the home view is visible and the browser polls; polling pauses when the tab is hidden and refreshes on return; this is not background web push.

The simulator now first saves events through the local gateway outbox; the gateway publishes them to `home-events` on Kafka, then a separate consumer stores event IDs, event history and matching alerts together in a PostgreSQL transaction before committing the offset. The direct `/api/home/events` endpoint remains available for testing the consumer without the gateway. Alerts of the same kind for the same camera are grouped into fixed five-minute event-time windows; windows can split a continuous event at their boundary. Invalid broker messages go to `home-events-dead-letter`. Camera events and rule settings can be inspected through `GET /api/home`; `PUT /api/home/rule` changes the rule, `POST /api/home/events` submits an event, and `POST /api/home/alerts/{id}/review` records a review. Event delivery status is available through `GET /api/events/{eventId}`. The simulator follows its latest event through the gateway, broker and worker; the event ID is kept for the current browser session. `GET /api/gateway/events/{eventId}` reports its outbox state. Broker acknowledgement and worker processing are distinct; the view reports unknown if it cannot confirm the state.

```bash
python3 tests/home_integration.py
python3 tests/journey_integration.py
python3 tests/phone_camera_integration.py
```

The phone camera can detect basic motion, but this feature has **no person detector, ALPR, video or image storage, polygon zone editor, background push, or device-level camera identity**. Fixed named zones and the simulator are demonstrations; the system cannot identify theft or guarantee safety. Only use synthetic data until device access control, encrypted transport, media retention and a real camera integration are designed and implemented.

## PostgreSQL-backed event gateway

The gateway is a separate .NET process. Its durable outbox is stored in PostgreSQL; it can start without Kafka, Redis or the main API but requires PostgreSQL. The main dashboard at port 8080 proxies gateway requests; the gateway itself also accepts events at `http://localhost:8081/events` even if the main API is unavailable. Both are bound to localhost for this demo. It does not capture or store camera video.

```text
Simulated camera → local gateway → PostgreSQL outbox → Kafka → .NET home worker → PostgreSQL
                         ↑               │
                         └── save first  └── retry when Kafka is reachable
```

To demonstrate: open **An ninh tại nhà**, click **Mô phỏng mất kết nối**, submit one or more simulated camera events, then observe **EVENT ĐANG CHỜ**. Click **Kết nối lại Kafka**; the pending count falls after Kafka acknowledges each publish and the worker eventually shows the event. The simulation pauses forwarding; it does not disconnect the physical network and a publish already in flight may still finish. Gateway and Kafka connection status are polled every five seconds while that page is open.

The gateway responds only after committing the event to PostgreSQL. A single sender publishes pending records in insertion order and marks them published after the Kafka acknowledgement. If it crashes between publish and marking, the same event ID can be sent again; the worker's PostgreSQL uniqueness constraint prevents duplicate effects. The gateway rejects reuse of an ID with different content. **Published means Kafka acknowledged the message, not that the consumer finished processing it.** `GET /api/events/{id}` checks the latter. Broker status is a periodically refreshed connectivity observation and can briefly lag behind reality.

```bash
python3 tests/gateway_integration.py
```

This test stops and restarts the project’s Kafka container and gateway and checks durable queueing, broker recovery, duplicate IDs and end-to-end processing. It always tries to start Kafka again if interrupted by a test failure. Do not run it while depending on this local demo for another task. To stop the project without erasing saved data use `docker compose down`; `docker compose down -v` deletes the demo's PostgreSQL volume and other volumes declared in the current Compose file.

The gateway cannot accept events while PostgreSQL is unavailable; PostgreSQL storage failure or volume deletion can also lose data. The old SQLite gateway volume is not automatically migrated or deleted. The queue currently grows without an automatic retention policy. Losing Internet alone does not interrupt this setup when all services remain reachable over the local Docker network. There is no remote monitoring, camera adapter, 4G failover, UPS integration or real video recording. The gateway itself is a trusted internal service and only loopback-bound in Compose; keep it off untrusted networks.

## Phone camera (local motion detection)

In **An ninh tại nhà**, the main **Bật canh phòng** control uses the camera of whichever laptop or phone has this page open and sends alert photos by email. The event history, gateway diagnostics, simulator and demo rules are in the **Trình diễn luồng sự kiện** section, which shows the simulator, processing status and results together. The older event-only phone workflow is inside that section under **Chế độ ghi sự kiện demo**. Open it, choose a zone and select **Bật camera demo**. That browser workflow requests camera permission, shows a live preview and compares low-resolution frames locally. A motion event is saved to the gateway (at most one every 30 seconds); a heartbeat is sent roughly every 60 seconds while watching. The **Chuyển động từ camera điện thoại** rule controls whether motion creates an alert. Filter **Nhật ký camera** by camera or event type, and use **Xem thêm** to page through saved events. The demo workflow does not upload or store video or images. Closing either its panel or the outer demo section stops its camera and schedule. Guard photo emails are not part of this event history.

To schedule the camera, set **Tự bật từ** and **đến** (default 23:00–05:00 in the device’s local time), then select **Bật lịch camera** and grant camera permission. The camera may briefly open for permission before waiting outside the scheduled window. The schedule is active only while this page remains open; it is not saved across reloads. Keep the home screen visible and the device awake. If the page is hidden while monitoring, the browser treats this as camera loss, sends an alert and cancels the schedule. If the page is hidden while waiting outside the scheduled window, monitoring can start when it is visible again during that window. **Tắt lịch** or **Dừng camera** disables the schedule and stops capture. Browser restrictions, sleep and timer throttling can delay or prevent scheduled starts and stops; this is not unattended background monitoring.

The detector is a basic image-difference heuristic, sensitive to lighting and camera shake; it cannot recognize a person, vehicle, theft or license plate. It stops when the page is hidden or the user leaves the home screen, and there is no background recording or push. The gateway must be reachable for events to be saved; a browser offline queue is not implemented. Camera access requires HTTPS or localhost. The main Compose setup binds to localhost over HTTP; use the optional LAN HTTPS proxy and sign in with a HomeSentinel account to test the phone camera.

## Laptop webcam guard (local demo)

The main guard card appears first on the Home screen, with a compact preview, status, zone selector and start/stop controls. Its sticky-header shortcut appears only when the main controls have scrolled out of view. Email recipients expand under **Email nhận ảnh cảnh báo**; schedule and Mac app guidance expand under **Hẹn giờ hoặc dùng app Mac**. The receiving email setting accepts one to five addresses, sent as Bcc so recipients are hidden from each other. The owner can also enable a local-time start/end schedule; it lasts for the current open tab, turns the camera off quietly outside the chosen hours, and stops if camera permission or capture fails. It cannot run while the tab is hidden or the device sleeps. The browser asks for camera permission when the schedule is enabled, even if the start time is later, and may briefly open the camera for that check.

This opt-in browser guard uses the locally served TensorFlow.js COCO-SSD model to detect people and compares pixels within detected person boxes for movement. It sends an initial JPEG when a person is detected, including someone already in view. While a person remains visible and moving, it attempts to send another photo at least three seconds after the previous person photo. It stops repeat photos when movement stops or no person is detected; after five seconds without detecting a person, a later appearance starts a new alert. Movement without a detected person does not send a photo. The server limits person emails to one every two seconds per tenant; camera-loss emails have a separate 30-second limit. Detection and motion analysis are approximate: poor lighting, camera movement, partial views, model latency, and multiple people can cause missed or extra alerts. The model runs in the browser, and no frames are sent for inference. If it cannot load or analyze frames, the guard stops and shows an error. If the camera track ends, frames stall for more than five seconds, the home view is hidden, or the tab becomes hidden, the guard sounds and emails the most recent frame. If no frame was captured yet, it emails a camera-loss warning without an attachment. **Dừng canh phòng** deliberately disarms without an alert; **Tắt còi** silences the local alarm. Only the household owner can save recipient addresses. **Thử còi một lần** checks browser audio without sending mail.

To try the guard on the laptop, configure a sender account's SMTP credentials in the ignored `.env` file:

```dotenv
GUARD_SMTP_HOST=smtp.gmail.com
GUARD_SMTP_PORT=587
GUARD_SMTP_USER=your-sender@gmail.com
GUARD_SMTP_PASSWORD=your-private-smtp-password
GUARD_SMTP_FROM=your-sender@gmail.com
```

Then run `docker compose build api` and `docker compose up -d --no-build` to recreate the local stack with the new settings.

Use an SMTP credential issued for the sending account; do not put it in the UI or commit it. For a Gmail sender, see [Google's app-password guidance](https://support.google.com/mail/answer/185833?hl=en); app passwords require 2-Step Verification and may be unavailable for some account types. Open `http://localhost:8080`, sign in as the household owner, save one to five receiving addresses, and select **Bật canh phòng**. Grant webcam permission, leave the Home view visible and keep the laptop awake. Web recipient addresses are stored per household in PostgreSQL. The standalone Mac guard uses its own local recipient configuration. Only owner/member sessions can send a guard image; the API validates and bounds JPEG uploads to 350 KB. Images are held transiently for email and are not written to the application database or object storage. The sender account is shared by the local deployment, while recipients remain tenant scoped.

This browser-based demo cannot keep monitoring after a tab closes, the browser exits, the laptop sleeps, power fails, or the network is lost. A disabled or covered camera may leave only an older frame or no frame. Audio may be blocked or paused by the browser. SMTP failures are shown in the guard status but are not queued for retry. SMTP acceptance does not guarantee delivery to the inbox; verify with a controlled test. Test with synthetic scenes; do not rely on this as a safety alarm.

### Standalone HomeSentinel Guard for Mac

Run `scripts/package_mac_guard_dmg.sh` on a Mac to create `dist/HomeSentinel-Guard-macOS-<architecture>.dmg`. Open the disk image and drag **HomeSentinel Guard.app** into Applications. The native app does not need the web portal, Docker, the local API, or a device token. This local build is unsigned and not notarized for public distribution; a downloaded copy may require macOS security approval. Apple recommends Developer ID signing and notarization before wider distribution.

In the app, click **Cài Gmail** or use the menu-bar icon's **Cấu hình Gmail** item. Enter the sending Gmail account, one to five receiving addresses, and its Google App Password. The password is stored in the current user's macOS Keychain; only the addresses are stored in `~/Library/Application Support/HomeSentinel Guard/mail-config.json`. **Gửi thử** sends a message without a camera photo so you can check delivery. The app sends directly to Gmail over TLS and does not place receiving addresses in the email headers. The web portal keeps its separate household settings; editing one does not edit the other. See [Google's App Password guidance](https://support.google.com/accounts/answer/185833?hl=en).

Select **Xem camera** to open a live webcam preview and adjust the camera angle. Drag a rectangle over the window in the preview to enable motion alerts for that area; **Xóa vùng theo dõi** disables it. The selected region is saved on this Mac and is independent of person detection. Use **Chụp và gửi ảnh thử** in the preview to send a real JPEG to the configured recipients without arming or locking the Mac; check the inbox for delivery. Opening the preview alone does not arm monitoring, lock the Mac or send alerts. Close the preview when finished; starting guard or enabling a schedule also closes it. In macOS **System Settings → Lock Screen**, set **Require password after screen saver begins or display is turned off** to **Immediately**. Click **Bật canh phòng và khóa Mac**. The app requests camera permission, waits for its first valid frame, then turns off the display with `pmset displaysleepnow`; the immediate-password setting protects the session. On returning, wake and unlock the Mac, then click **Dừng canh phòng**. That deliberate stop sends no alert. The HomeSentinel menu-bar icon also offers start, stop, silence, email configuration and window controls.

Motion in the selected window region sends a photo at most once every 30 seconds, including when no person is detected; lighting changes, reflections, trees and vehicles can cause alerts. Movement detection compares low-resolution frames and may miss motion. If a person and window motion trigger together, the person alert takes priority. Test the selection and actual alerts using the target camera. The Mac app uses Apple Vision to detect people locally. It sends a JPEG when a person appears, then attempts another photo every three seconds while the detected person is moving; it stops repeats when they are still or leave the frame. It re-arms the person alert after five seconds without a detection. Detection and movement analysis can miss or misclassify people, particularly in poor light or partial views; test the locked-screen behavior on the target Mac. When a person is first detected, the Mac also plays a local alarm for up to 15 seconds; it stops earlier after about three seconds without a person detection. The alarm will not restart for the same continuous appearance, and re-arms after five seconds without a person. The sound uses the Mac output volume and may be inaudible when muted or routed elsewhere; test it on the device. Window-motion emails do not sound the alarm. If webcam frames stop for more than five seconds, the app sounds a separate alarm until silenced and sends the last available frame, or a text-only warning if it has no frame. No image can be taken after a camera has fully stopped. The app creates a private temporary MIME file for each email and removes it after sending; no video or alert photo is stored in the application database. If an alert email fails, the Mac beeps once and shows a persistent error in the app until a later alert email is sent successfully. This is a local warning; it cannot notify you remotely while offline. Failed emails are not retried automatically. The app uses `caffeinate` while armed to prevent idle system sleep; closing the lid or losing power still stops monitoring.

**Hẹn giờ canh phòng** accepts different local start/end times, including schedules crossing midnight. **Bật lịch** checks Gmail configuration and camera permission, keeps the Mac awake while waiting, then opens the webcam and locks the display at the start time. It stops capture quietly at the end time and waits for the next day. **Tắt lịch** or **Dừng canh phòng** cancels the schedule without an alert. Camera loss cancels the schedule and sounds the alarm. The schedule lasts only while the app runs and is not restored after quitting or rebooting. Enabling it can lock the Mac immediately if the current time is already inside the chosen window.

For quick access on this development Mac, `scripts/install_mac_guard_quick_launch.sh` builds and copies the app to `~/Applications` and installs a per-user login agent that opens the app at login. It imports the existing local `.env` Gmail configuration once into the native app, placing the App Password in Keychain, without putting secrets in the app bundle or DMG. It does not start Docker, arm the camera, or restore a schedule. The app can also be opened from Applications or the Dock. To remove automatic startup, run `launchctl bootout gui/$(id -u)/local.homesentinel.guard.startup` and delete `~/Library/LaunchAgents/local.homesentinel.guard.startup.plist`. A powered-off Mac cannot monitor or send alerts, and login startup needs the user's macOS session.

The Mac and web icons share the vector artwork in `wwwroot/icons/icon.svg`. `scripts/build_mac_guard.sh` renders the Mac `.icns` resource from that file; the web manifest includes 192 px and 512 px PNG versions. For native synthetic checks, run `xcrun swiftc mac-guard/GuardMail.swift tests/mac_guard_mail_test.swift -framework Security -o .guard-build/mac-guard-mail-test && .guard-build/mac-guard-mail-test` , `xcrun swiftc mac-guard/GuardZone.swift tests/mac_guard_zone_test.swift -o .guard-build/mac-guard-zone-test && .guard-build/mac-guard-zone-test`, and `xcrun swiftc mac-guard/GuardSchedule.swift tests/mac_guard_schedule_test.swift -o .guard-build/mac-guard-schedule-test && .guard-build/mac-guard-schedule-test`.

Test the locked-screen path on the target Mac before relying on it: arm the menu app, verify the Mac locks, produce controlled movement in front of the webcam, then unlock and confirm the menu status, email, and **Dừng canh phòng** behavior. Camera capture while locked can vary with macOS permissions and device behavior; the build and synthetic tests alone do not prove it works on this Mac. Keep [Find My Mac](https://support.apple.com/guide/findmy-mac/set-up-fmm53101237/4.0/mac/26) enabled separately for Activation Lock; locking the screen does not enable Find My. See [Apple's Mac Activation Lock requirements](https://support.apple.com/en-ie/102541).

### Optional: phone access on the same LAN

The optional Caddy proxy adds HTTPS to the existing HomeSentinel bearer login; the Python proxy does the same for LAN testing. These local proxies are not production edge security. Use a trusted private network and synthetic data only. The phone and computer must be on the same LAN. Caddy creates its own local CA; each phone must explicitly trust that CA for the camera to work. Do not bypass a browser certificate warning.

1. Find the computer's reachable LAN IP, and configure a strong HomeSentinel owner password plus signing key in `.env` before first starting the identity database. Start the HTTPS proxy:

   ```bash
   export PHONE_HOST='192.168.1.100' # replace with the computer's LAN IP
   export PHONE_BIND="$PHONE_HOST" # bind only to the trusted LAN interface
   docker compose build api
   docker compose -f compose.yaml -f compose.phone.yaml up -d --no-build
   ```

2. Export Caddy's root certificate to a file and transfer it securely to the phone:

   ```bash
   docker compose -f compose.yaml -f compose.phone.yaml cp phone-https:/data/caddy/pki/authorities/local/root.crt ./phone-demo-root.crt
   ```

   Install and explicitly trust this local CA on the phone using the phone OS's certificate settings. Remove the trust and certificate after testing. Never share the private key. The certificate file itself is public, but installing a CA grants it broad trust on that device.
3. On the phone, open `https://<computer-LAN-IP>:8443`, sign in using the HomeSentinel owner account, then open **An ninh tại nhà** and choose **Bật canh phòng** for photo emails. For the older gateway event demo, expand **Chế độ ghi sự kiện demo** and choose **Bật camera demo**. Grant camera access when prompted. The browser may require the CA to be trusted before showing the app.
4. Stop LAN access with `docker compose -f compose.yaml -f compose.phone.yaml stop phone-https`. Remove the copied root certificate and phone trust after use. `PHONE_HOST` must match the address in the URL; changing IP requires restarting the proxy with the new value. Device trust and LAN setup vary by OS and have not been verified on a physical phone in this demo.

### Phone access without the Caddy container

If Docker cannot pull the optional proxy image, the Python standard-library proxy can forward HTTPS to the existing API on localhost. It requires Python 3 and OpenSSL on the computer. Use it only on a trusted LAN with demo data; it is not a production security boundary. Start the main Compose stack first. On macOS, find the Wi-Fi IPv4 with `ipconfig getifaddr en0` (the interface can differ), then run:

```bash
python3 scripts/phone_https.py --host 192.168.1.100  # replace with your computer's LAN IPv4
```

The script prints the HTTPS address and the public `root.crt` path. Transfer **only that certificate**, never `root.key` or `server.key`, to the phone via a trusted channel; install and explicitly trust it in the phone's OS settings. Adding a CA grants broad trust on that phone, so remove it after testing. Open the printed address on the same Wi-Fi, sign in with the HomeSentinel owner account, and allow camera access only when ready. The device must trust the certificate; do not bypass certificate warnings. Stop the proxy with Ctrl+C. Certificates are local, generated for the chosen IP and expire. For an expired certificate, rename the corresponding `.phone-dev/<IP>` directory, restart the proxy to generate a new CA, and reinstall trust; a new IP uses a separate directory. This local proxy has no independent rate limiter and must not be exposed to the public Internet.

## Operational metrics (local demo)

Each process exposes Prometheus text metrics at `/metrics` and a process liveness endpoint at `/livez`. Base local Compose binds API, gateway and worker to `127.0.0.1` ports 8080, 8081 and 8082 respectively. For example, run `curl http://localhost:8082/metrics`. Counters cover HTTP requests/errors/duration, HTTP traffic by bounded route template, method and status code, 429 quota rejections, Redis quota-store failures, worker event commits/duplicates/invalid events/failures and gateway publish successes/failures. The optional Prometheus and Grafana profile provides a dashboard and alert rules for scrape failures, elevated application errors and Redis quota-store failures; it does not configure Alertmanager notifications. Metrics are per process and reset on restart; they do not provide end-to-end latency or establish availability SLOs. Optional OTLP tracing is documented below. `/livez` only means the process can respond; `/api/health` checks PostgreSQL and Redis readiness. Do not expose these endpoints to untrusted networks.

Run `python3 tests/metrics_integration.py` and `python3 tests/authz_integration.py` against the running Compose stack. The authorization integration check creates a second household and verifies home, rule, event-status and gateway-outbox isolation. It also creates test identities and leaves the household record in the local database.

To verify the shared quota and fail-closed Redis behavior, set a low temporary tenant limit on the scale profile, run the test, then restore the default configuration:

```bash
docker compose build api
API_REQUESTS_PER_MINUTE=8 docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3
PROMETHEUS_URL=http://localhost:9090 EXPECTED_RATE_LIMIT=8 python3 tests/quota_integration.py
API_REQUESTS_PER_MINUTE=10000 docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3
```

The integration check creates one household, clears only the local login-quota keys, and stops/restarts the local Redis container; do not run it while another local task depends on Redis.

For a local end-to-end load probe, run `EVENTS=100 CONCURRENCY=20 python3 scripts/load_test.py`. It sends synthetic heartbeats through the gateway, retries edge HTTP 429 responses with backoff, and reports acknowledgement/completion percentiles and throttle counts. Polling and client concurrency affect the measurements, and the script creates persisted events. The [system design doc](docs/system-design-100m.md) records one 100-event reference run. Results are exploratory and do not establish production capacity, p99 SLOs, or 99.99% availability.

For HTTP traffic across reads, camera events and heartbeats, use the k6 workload `scripts/http_scale.js`. It defaults to 10 API reads/s, 5 events/s and 10 heartbeats/s for 30 seconds. This is below the local edge's 30 requests/s per source limit, but exceeds the default 600 requests/minute per-tenant quota; use a token pool, increase the quota for a controlled test, or lower the rates (for example, `API_RPS=6 EVENT_RPS=1 HEARTBEAT_RPS=1`). Run with Docker from the repo root: `docker run --rm -v "$PWD:/work" -w /work -e HOMESENTINEL_URL=http://host.docker.internal:8080 grafana/k6:latest run scripts/http_scale.js`. Set `HOMESENTINEL_USER`, `HOMESENTINEL_PASSWORD`, `HOMESENTINEL_TENANT_ID`, `API_RPS`, `EVENT_RPS`, `HEARTBEAT_RPS` and `DURATION` as needed. For distributed tenant traffic, `TOKEN_POOL_FILE` can point to a mounted JSON file containing bearer tokens for provisioned test households; k6 distributes VUs across those tokens. Keep that file private and use synthetic data. The default single owner token measures one hot household, not the production tenant distribution. The script reports p95/p99 and fails if any iterations are dropped, HTTP failures reach 1%, or checks fall to 99%; raise the load only after provisioning generator capacity and adjusting per-tenant quota for the tested distribution. Camera event and heartbeat requests create persisted synthetic records.

## Local demo sign-in

The browser opens a sign-in form when a protected request needs authentication. Enter the configured username and password, and optionally a Household ID. On localhost, the form pre-fills the public demo username and password; replace them if the local account was configured differently. On other hosts, enter credentials manually. The password is masked and cleared from the form after sign-in; the bearer session stays in the current tab. **Để sau** dismisses the form without repeated prompts, and **Đăng nhập** reopens it. **Đăng xuất** clears the tab session and reloads the page. The simulator also offers **Phát hiện xe giả lập** and shows the synthetic enrichment result in the latest event journey.

The API now supports per-user bearer sessions backed by PostgreSQL identities. The initial owner is seeded from `HOMESENTINEL_USER` and `HOMESENTINEL_PASSWORD` on first database initialization (local defaults: `demo` / `local-demo-change-me`); passwords are stored as PBKDF2-SHA512 hashes. Sessions are HMAC-SHA256 signed and expire after 15 minutes. A private `AUTH_SIGNING_KEY` of at least 32 bytes is mandatory; every API replica must share it. Generate one with `openssl rand -hex 32` and store it in the ignored `.env` file. Atomic Redis counters enforce a shared `API_REQUESTS_PER_MINUTE` quota per tenant (default 600) and `AUTH_LOGIN_ATTEMPTS_PER_MINUTE` quotas per username and source IP (default 10 each) across API replicas. PostgreSQL stores each user's canonical authorization version; a 5-second Redis cache is updated when passwords, roles, or memberships change, invalidating their existing tokens across API replicas. If an update cannot reach Redis, stale cached authorization may persist for at most the cache TTL; protected requests fail closed during Redis/PostgreSQL verification outages. The API fails closed with HTTP 503 when Redis is unavailable; the local Compose Redis is a single node and is not highly available. The scale profile trusts forwarded client IP only behind its internal Nginx edge, and removes direct API host publishing. Replace the public local owner defaults before phone/LAN testing.

An owner can create another household with `POST /api/auth/tenants`, then sign in with the returned `tenantId`; each household gets its own camera set and default rules. The browser login asks for an optional Household ID (blank selects the demo household). An owner can create a `member` or read-only `viewer` in the active household with `POST /api/auth/users`, change their password with `PUT /api/auth/password`, change a member/viewer role with `PUT /api/auth/users/{username}/role`, and revoke that household membership with `DELETE /api/auth/users/{username}`. Home cameras, rules, events, alerts, processing status and gateway outbox/settings are tenant-scoped in PostgreSQL, and API routes derive tenant scope from the bearer token. Only owner/member can make changes; viewers can read. The browser and integration scripts use bearer login and keep browser tokens only in tab session storage. Legacy Basic auth is disabled by default both in Compose and when running the API directly; set `ALLOW_DEMO_BASIC_AUTH=true` only for compatibility. This is a local multi-tenant foundation, not a production security certification: direct gateway access is trusted and loopback-bound, and the HTTP-only local stack must not be exposed publicly.

## Local monitoring

Start the optional monitoring and trace stack with `OTEL_EXPORTER_OTLP_ENDPOINT=http://jaeger:4317 docker compose --profile observability up -d`. For scaled API replicas, use the combined command in the scale section with that environment variable. Grafana and Prometheus are at `http://localhost:3000` and `http://localhost:9090`; Jaeger's search UI is at `http://localhost:16686`. These ports bind to loopback. The provisioned Jaeger datasource in Grafana lets you follow a request through ASP.NET, gateway HTTP forwarding, Kafka publish headers, and the worker's event processing span. OTLP export is disabled unless the endpoint is set. Sampling defaults to 100% for this one-user local demo; set `OTEL_TRACES_SAMPLER_ARG` between `0` and `1` to lower it. Span processing removes URL query/full target and database statement tags; trace attributes do not contain tenant, camera, or event IDs. Keep traces on a trusted local observability network and set a lower sampling rate before load experiments.

With the observability profile running and OTLP endpoint configured, run `python3 tests/tracing_integration.py` to verify both direct Kafka publishing and the durable gateway outbox reach the worker under the same trace, and that query strings are absent from exported spans.

The HomeSentinel dashboard shows request rate and latency by bounded route, edge throughput/connections, event consumer lag, dependency reachability, PostgreSQL connection pressure, Redis memory, processed-event counters, worker errors and gateway publish errors. Prometheus discovers every local API/worker replica, a Kafka exporter, and dedicated PostgreSQL, Redis and Nginx exporters; PostgreSQL metrics use a `pg_monitor` role. Prometheus retains seven days locally. Application metrics are process-local counters/histograms and reset on restart; dependency metrics add resource and broker state visibility, but this setup is for local inspection rather than an availability/SLO guarantee. Alert rules are visible in Prometheus but there are no outbound notifications. Exporter ports and Nginx `stub_status` are internal to the Compose network and are not exposed on host ports. Set `POSTGRES_EXPORTER_PASSWORD`, `GRAFANA_USER` and `GRAFANA_PASSWORD` before using the stack on a shared machine.

API, worker and gateway write JSON console logs. HTTP 5xx, exceptions and requests taking at least one second include request ID, W3C trace ID when available, method, route template, status and duration; query strings and tenant/event IDs are omitted. Responses include `X-Request-ID` and, when available, `X-Trace-ID`. Inspect local logs with `docker compose -f compose.yaml -f compose.scale.yaml logs -f api worker gateway`. Compose rotates each container's local logs at 10 MB with three files; production deployments should ship logs to a separate searchable backend.


## Local scale profile

The base Compose profile provisions `home-events` with 12 partitions (replication factor 1 for single-node local testing), allowing up to 12 active consumers in one consumer group. Try multiple stateless API replicas behind the local Nginx edge and multiple workers:

```bash
docker compose build api
docker compose -f compose.yaml -f compose.scale.yaml up -d --no-build --scale api=2 --scale worker=3
```

To run the same scale experiment with Prometheus and Grafana, add `--profile observability` before `up`:

```bash
docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3
```

The scale override removes the direct API host port and exposes the Nginx edge at `http://localhost:8080`. The edge applies a per-source-IP limit of 30 API requests/second with a burst of 60, caps each source at 40 concurrent connections, and adds basic browser security headers. Redis backs the per-tenant request and login quotas shared across API replicas; the edge limit remains local to this one Nginx instance. `REDIS_URL` is configurable for a managed Redis endpoint; production should use authenticated TLS and a highly available deployment. Each API process caps its PostgreSQL pool at 10 by default (`DB_POOL_MAX`). These are local safeguards; they are not a highly available quota service, connection pooler or substitute for an external WAF. The gateway and stateful services remain single instances. This is a concurrency experiment only. One broker with replication factor 1, one PostgreSQL primary, one Redis node, one gateway, one host and no load balancer HA cannot establish production scalability or availability. Do not scale gateway replicas: its publisher currently does not coordinate claims across replicas, so additional replicas can publish duplicates. The 100-million-user and billion-request figures in the design doc remain workload assumptions and goals, not capacity demonstrated by this repository.

## Synthetic vehicle enrichment (local demo)

Submit a synthetic detection through `POST /api/gateway/events` with the usual `HomeEvent` fields and `type` set to `vehicle_detected_synthetic`. Use a unique `eventId`, one of the configured camera IDs, a current `occurredAt`, `durationSeconds: 0` and `plate: null`. The gateway stores it in the outbox and the Kafka worker atomically stores the event and pending enrichment. A separate worker loop claims pending rows with `FOR UPDATE SKIP LOCKED`, invokes the asynchronous synthetic provider and persists the result. Provider calls have a five-second timeout; failed attempts are rescheduled with a short delay and become `failed` after three attempts, so one bad job does not indefinitely block later jobs. An owner or member can retry a failed job using `POST /api/vehicles/events/{eventId}/retry`; the latest synthetic event journey also offers a retry button. The operation is tenant-scoped and only changes failed jobs; viewers cannot retry. Worker metrics expose completed jobs, failed attempts and jobs that reached the retry limit. Duplicate events do not create duplicate jobs. Query `GET /api/vehicles/events/{eventId}` with a bearer token: 404 means the event is not yet visible to that tenant, `pending` means enrichment is queued or awaiting a retry, `failed` means the retry limit was reached, and `completed` includes `provider: synthetic-v1` and a `simulated-*` class. These attributes are deterministic placeholders, **not AI inference, ALPR or vehicle recognition**.

Completed results are immutable and cached in Redis for at most 60 seconds using tenant-scoped hashed keys. A Redis Lua admission script limits this cache to 256 unexpired entries across tenants; when full, reads continue through PostgreSQL. Pending, failed and missing results are not cached. Completion defensively deletes the corresponding key; its admission slot may remain reserved until its original TTL expires. Cache read/write failures fall back to PostgreSQL; the API's separate authentication and quota checks still fail closed when Redis is unavailable. The entry cap assumes the cache index is not independently evicted or modified; it does not limit total Redis memory or other Redis uses. The provider currently runs inside the worker and is not a remote AI service; integrating one would require a contract, cancellation-aware client, suitable retry/dead-letter policy, credentials and data handling. A provider that ignores cancellation can continue running after the timeout; the current fake is synchronous and side-effect free.

`python3 tests/vehicle_integration.py` exercises the synthetic flow and creates a household and events; use an isolated demo stack. Set `REDIS_CONTAINER` to the name of its Redis container, or `TEST_REDIS_PORT` for an isolated local Redis, to inspect cache TTL. Run the focused .NET tests and produce a coverage report with `dotnet test tests/HomeSentinel.Tests/HomeSentinel.Tests.csproj --configuration Release --collect:"XPlat Code Coverage"`; database/cache tests require `TEST_DATABASE_URL` and `TEST_REDIS_URL` for isolated PostgreSQL and Redis services and are otherwise reported as skipped. The identity integration test also requires a test-only `AUTH_SIGNING_KEY` of at least 32 bytes. CI provides these dependencies and a test key. `EVENTS=20 CONCURRENCY=4 python3 scripts/vehicle_benchmark.py` measures gateway acknowledgement and enrichment latency and briefly pauses forwarding for the authenticated tenant to measure recovery. This writes synthetic events and changes gateway state: run only against an isolated stack, and do not use it during other work. After a run on a fresh test database, `scripts/vehicle_stage_metrics.sql` provides approximate database-timestamp stage percentiles for `bench-*` events; it aggregates all matching runs in that database. A forwarding pause is not a Kafka or network failure. For an isolated Redis-only cache admission probe, set `TEST_REDIS_PORT` and run `python3 scripts/cache_benchmark.py`; it uses DB 15, creates temporary keys and requires a dedicated local instance. See the [local vehicle benchmark](docs/benchmark-vehicle-local.md) for a measured exploratory run and its limits.

A separate, ephemeral [local Kubernetes demo](deploy/kubernetes/README.md) provides API/worker replicas and single-instance dependencies; it is not a production or HA deployment.
