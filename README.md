![HomeSentinel. Camera events through a durable .NET gateway, Kafka, and PostgreSQL. Local demo.](docs/overview.png)

- [Architecture](docs/architecture.md)
- [Vietnamese walkthrough](docs/architecture-walkthrough-vi.md)
- [System design questions](docs/system-design-interview-vi.md)
- [Concurrency](docs/concurrency-architecture.md) · [Đồng thời, tiếng Việt](docs/concurrency-architecture-vi.md)

# HomeSentinel — camera event processing demo

A home security portfolio demo focused on camera events, a durable .NET gateway, Apache Kafka, a .NET worker and PostgreSQL. The browser can detect motion, prolonged human presence and movement of a mounted phone. The optional browser guard emails alert photos. The simulator uses synthetic vehicles. [Android Guard 0.5](android-guard/README.md) adds experimental on-device vehicle detection, proximity rules and opt-in WebRTC viewing. This is not a certified alarm system or a theft detector.

For repository-specific AI-assisted engineering guidance, architecture context, testing and benchmark practices, see [engineering workflow](docs/engineering-workflow.md) and [agent instructions](AGENTS.md).

**Hướng dẫn tiếng Việt** · [Dùng điện thoại cũ làm cảm biến và kế hoạch bổ sung cảm biến rời](#sensor) · [Bật camera](#bật-camera-và-xem-lại-sự-kiện) · [Cảnh báo sớm và Web Push](#early-warning)

## Start

Start Docker Desktop and use Docker Compose v2 from this repository directory. On a fresh checkout, create the ignored `.env` file with private API-signing and gateway-service keys before starting; this Bash command requires OpenSSL and refuses to overwrite an existing `.env`:

```bash
(umask 077; set -C; printf 'AUTH_SIGNING_KEY=%s\nGATEWAY_INTERNAL_TOKEN=%s\n' "$(openssl rand -hex 32)" "$(openssl rand -hex 32)" > .env)
docker compose build api
docker compose up -d --no-build
docker compose ps
curl --retry 15 --retry-connrefused --retry-delay 2 -fsS http://127.0.0.1:8080/api/health
```

Open http://localhost:8080. The local demo owner defaults to `demo` / `local-demo-change-me`; set `HOMESENTINEL_USER` and a password of at least 12 characters in `.env` **before the first database initialization** to choose different credentials. If `.env` already exists, keep it and ensure it contains both `AUTH_SIGNING_KEY` and `GATEWAY_INTERNAL_TOKEN` values of at least 32 bytes. To add a missing gateway token without printing it, run `printf 'GATEWAY_INTERNAL_TOKEN=%s\n' "$(openssl rand -hex 32)" >> .env`. Never commit or share this file. The API health check should return `"status":"ok"`; if startup fails, inspect `docker compose logs --tail=100 api worker gateway kafka`.

When not using the demo, run `docker compose stop` to free its running resources; resume with `docker compose up -d` without rebuilding. `docker compose down` also removes its containers but retains named data volumes. Do not add `-v` unless you intend to delete those volumes.

The API, worker and gateway use the same `homesentinel-app:local` image. Build it once through the API service before starting Compose; worker and gateway never pull an image with that local tag from a registry. The Dockerfile reuses a NuGet package cache across builds. The default stack does not start Nginx; it is enabled by the scale override or the optional observability profile. The monitoring stack is optional and adds several containers. To inspect actual resource use, run `docker stats` and `docker system df`.

`topic-init` is a one-time setup container: after `docker compose up`, Docker Desktop shows it as stopped even though topic creation completed. Containers from a previously used observability profile can also remain listed as stopped. Stopped containers use no CPU or RAM; removing them does not remove named volumes. `topic-init` will be created again the next time Compose starts the stack.

The app image uses the .NET 10 LTS `jammy-chiseled-extra` runtime, which retains ICU and time zone data for application compatibility. API, worker and gateway share its image layers on disk. The repo targets a supported LTS runtime; keep the SDK/runtime patch current as Microsoft releases updates. On an arm64 local build, the image measured 226 MB versus 322 MB with the previous Debian runtime; image sizes can change with base-image updates. This does not reduce Kafka, PostgreSQL, or Docker Desktop's own memory use. For a smaller local stack, avoid the `observability` and `scale` profiles unless you need them.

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

Open the home dashboard. The three configured camera zones are the front yard, gate and back yard. Expand **Mô phỏng sự kiện và kiểm tra kết nối** at the bottom of the page and use **Tạo sự kiện thử** to simulate a person near a vehicle, an unknown vehicle, a vehicle leaving a zone, or a camera heartbeat. Select **01:00 giả lập** to test the default 23:00–05:00 person rule at any time of day. The timestamp is intentionally simulated, not evidence of an actual occurrence.

The rule form enables/disables each alert kind, sets the Vietnam-time person-alert window and duration threshold (equal start/end means all day). Other vehicle rules apply at all hours. Camera status uses a five-minute heartbeat timeout; the worker checks for offline cameras about every 30 seconds. Any simulated event counts as a heartbeat. Simulated cameras do not automatically send heartbeats; expect them to become offline unless events are sent. Mark an alert **Đã kiểm tra** or **Báo nhầm**. **Người nhận** (`#nhan`) is the inbox for those alerts. Repeated open offline alerts for one zone collapse to the newest card and sit after event messages. **Xem** opens the incident log for that camera, or the matching alert card when the message is only a lost signal. Leave that tab open and choose **Bật thông báo trên máy này** to raise a browser notification for a new open alert while another window is in front. A hidden tab can be delayed by the browser. A heartbeat updates camera presence and does not create an inbox message. The same kind of alert for one camera stays one message inside a five-minute event-time window. This inbox is the household server list. It does not send Zalo, email or lock-screen Web Push. Simulated events do not enter the separate [early warning and Web Push flow](#early-warning).

The simulator now first saves events through the local gateway outbox; the gateway publishes them to `home-events` on Kafka, then a separate consumer stores event IDs, event history and matching alerts together in a PostgreSQL transaction before committing the offset. The direct `/api/home/events` endpoint remains available for testing the consumer without the gateway. Alerts of the same kind for the same camera are grouped into fixed five-minute event-time windows; windows can split a continuous event at their boundary. Invalid broker messages go to `home-events-dead-letter`. Camera events and rule settings can be inspected through `GET /api/home`; `PUT /api/home/rule` changes the rule, `POST /api/home/events` submits an event, and `POST /api/home/alerts/{id}/review` records a review. Event delivery status is available through `GET /api/events/{eventId}`. The simulator follows its latest event through the gateway, broker, worker and the receiver inbox; the event ID is kept for the current browser session. Step 4 is done when a matching alert exists. A heartbeat stops at a note that no inbox message was created. `GET /api/gateway/events/{eventId}` reports its outbox state. Broker acknowledgement and worker processing are distinct; the view reports unknown if it cannot confirm the state.

```bash
python3 tests/home_integration.py
python3 tests/journey_integration.py
python3 tests/phone_camera_integration.py
```

The scheduled phone camera supports optional local person detection and sends metadata only. Quick camera has a separate opt-in incident archive. Fixed named zones and the simulator are demonstrations; the system cannot identify theft or guarantee safety. Only use synthetic data until encrypted transport, media retention and a real camera integration are designed and implemented.

## PostgreSQL-backed event gateway

The gateway is a separate .NET process. Its durable outbox is stored in PostgreSQL; it can start without Kafka, Redis or the main API but requires PostgreSQL. The dashboard calls it through the authenticated API proxy. Direct gateway routes at `http://localhost:8081` require the private `GATEWAY_INTERNAL_TOKEN` bearer credential; health and metrics remain available for local monitoring. Both API and gateway host ports are bound to localhost for this demo. The gateway does not capture or store camera video.

```text
Simulated camera → local gateway → PostgreSQL outbox → Kafka → .NET home worker → PostgreSQL
                         ↑               │
                         └── save first  └── retry when Kafka is reachable
```

To demonstrate: open **Mô phỏng sự kiện và kiểm tra kết nối**, click **Mô phỏng mất kết nối**, submit one or more simulated camera events, then observe **EVENT ĐANG CHỜ**. Click **Kết nối lại Kafka**; the pending count falls after Kafka acknowledges each publish and the worker eventually shows the event. The simulation pauses forwarding; it does not disconnect the physical network and a publish already in flight may still finish. Gateway and Kafka connection status are polled every five seconds while that page is open.

The gateway responds only after committing the event to PostgreSQL. Multiple publishers claim pending rows in short-lived order using row locks with `SKIP LOCKED`; they hold a row lock until Kafka acknowledges and the published state commits. Claims preserve sequence per tenant and camera, while different cameras can publish concurrently. Per-camera outbox counters update atomically with inserts and publishes, so dashboard status reads do not count the full outbox history. If a process stops between Kafka ACK and PostgreSQL commit, the row becomes pending again and may be published twice; the worker's PostgreSQL uniqueness constraint prevents duplicate effects. The gateway rejects reuse of an ID with different content. **Published means Kafka acknowledged the message, not that the consumer finished processing it.** `GET /api/events/{id}` checks the latter.

```bash
python3 tests/gateway_integration.py
```

This test stops and restarts the project’s Kafka container and gateway and checks durable queueing, broker recovery, duplicate IDs and end-to-end processing. It always tries to start Kafka again if interrupted by a test failure. Do not run it while depending on this local demo for another task. To stop the project without erasing saved data use `docker compose down`; `docker compose down -v` deletes the demo's PostgreSQL volume and other volumes declared in the current Compose file.

The gateway cannot accept events while PostgreSQL is unavailable; PostgreSQL storage failure or volume deletion can also lose data. The old SQLite gateway volume is not automatically migrated or deleted. Old heartbeat history and its processing receipt can be removed in operator-triggered batches with `scripts/retain_heartbeats.sql`; after that retention period `/api/events/{id}` returns 404 for that heartbeat. Published outbox payloads have a separate preview-first cleanup in `scripts/retain_gateway_outbox.sql`. Pending outbox rows and incident history are kept by these scripts. Neither policy runs automatically or archives data. Losing Internet alone does not interrupt this setup when all services remain reachable over the local Docker network. There is no remote monitoring, camera adapter, 4G failover, UPS integration or real video recording. The API-to-gateway route uses a shared bearer secret; direct gateway access is still a privileged service boundary and must stay on trusted local networks.

## Để laptop ở phòng khách qua đêm

**Dùng Mac** — Mở HomeSentinel Guard, cắm sạc, giữ nắp mở và để đủ ánh sáng ở lối đi. Chọn **Xem camera** để chỉnh góc và **Thử còi** để kiểm tra loa. Đặt macOS yêu cầu mật khẩu ngay khi màn hình tắt. Bấm **Bật canh phòng và khóa Mac** hoặc đặt lịch. Kiểm tra máy có thực sự khóa và webcam còn hoạt động trên chính máy đó trước khi dùng qua đêm.

- Có thể bỏ chọn **Gửi Gmail** để dùng webcam, Apple Vision và còi tại máy khi không có Internet. Nếu đã cấu hình Gmail từ trước, ứng dụng giữ tùy chọn gửi khi nâng cấp. Thư lỗi không tự gửi lại. **Gửi thử** là thao tác gửi thư riêng.
- **Lưu ảnh 24 giờ** mặc định tắt. Khi bật, ứng dụng giữ tối đa 20 ảnh sự kiện được mã hóa trên Mac, khóa nằm trong Keychain. Dừng canh rồi chọn **Xem ảnh** để xem hoặc xóa. Ảnh cũ được dọn khi mở ứng dụng, lưu, xem và mỗi 5 phút khi ứng dụng chạy. Ảnh không tự đồng bộ.

**Dùng trình duyệt trên laptop** — Vào trang chủ → **Tùy chọn → Canh đêm trên laptop → Bật camera**. Chế độ này giữ webcam mở liên tục, tốn pin hơn chế độ cân bằng. Cắm nguồn, giữ tab hiển thị và màn hình mở khóa. Bấm **Thử còi** khi bắt đầu canh. Báo tại chỗ tối đa 15 giây khi nhận diện người, hình tối đen kéo dài hoặc thay đổi góc nhìn. Bấm **Tắt còi** để tiếp tục canh im lặng đến lần cảnh báo tiếp theo. Nếu trình duyệt dừng camera hoặc máy ngủ thì không canh được.

- Lần đầu mở bằng HTTPS hoặc localhost khi còn kết nối với máy chủ. Chờ AI tải xong, sau đó thử mở lại khi ngắt mạng. Trình duyệt lưu bộ giao diện và các tệp mô hình khi tải thành công. Nếu bộ nhớ đệm thiếu hoặc bị xóa, AI có thể không hoạt động. Khi chỉ có phát hiện chuyển động, kiểm tra nhật ký tại máy. Webcam thường cần đèn ngủ hoặc đèn cảm ứng trong tối.
- Khi đang canh, chọn **Ảnh trên laptop**, nhập mật khẩu riêng từ 10 ký tự và chọn **Bật lưu ảnh**. Ảnh JPEG vùng canh được mã hóa trong hồ sơ trình duyệt hiện tại. Mỗi lần bật lại cần nhập lại mật khẩu. Xem sau khi dừng hoặc chọn **Tùy chọn → Canh đêm trên laptop → Xem ảnh trên laptop** mà không cần bật webcam. Kho chung của trình duyệt tại địa chỉ này giữ tổng cộng 12 ảnh, dọn ảnh quá 24 giờ khi mở kho, lưu và mỗi 5 phút trong trang canh đêm. Xóa dữ liệu trang, quên mật khẩu hoặc chuyển hồ sơ có thể làm mất quyền xem.
- Canh tại máy không cần tài khoản, kể cả khi phiên chủ nhà hết hạn. Máy không lưu video hay tự tải ảnh lên máy chủ trong chế độ này. Người đi ngang, ánh sáng và vật nuôi có thể gây báo nhầm. Cảnh báo chỉ gợi ý cần kiểm tra, không xác định có trộm.

**Ghép điện thoại qua Wi-Fi nếu cần** — Chạy máy chủ HomeSentinel, cấu hình HTTPS tin cậy trong mạng nhà theo phần điện thoại bên dưới. Đăng nhập chủ nhà và ghép điện thoại cũ làm camera hoặc cảm biến cùng nhóm. Mở **Cảnh báo** trên máy chính để xem tín hiệu khi còn kết nối với máy chủ. Thông báo nền qua Web Push cần cấu hình riêng và Internet.

- Với ứng dụng Mac, chạy máy chủ tại `127.0.0.1:8080` trên chính Mac. Trên web, chọn **Thiết bị → Nhóm camera và cảm biến → Ghép ứng dụng Mac → Tạo mã Mac**, dán vào **Ghép Wi-Fi** trước khi bật canh. Mã dùng một lần trong 5 phút. Khi nhận tín hiệu điện thoại, Mac cập nhật trạng thái và nếu đã bật lưu thì chụp một ảnh tại máy, tối đa một lần mỗi 30 giây.
- Với bản web, chọn **Liên kết với nhà trong 12 giờ** trước khi bật camera. Tín hiệu cùng nhóm yêu cầu kiểm tra người khi đủ sáng và AI sẵn sàng. Tín hiệu điện thoại đơn lẻ không kích còi. Khi laptop phát hiện người, camera điện thoại đã bật nhận tín hiệu cùng nhóm có thể mở một lượt kiểm tra.
- Mỗi nhóm có một phiên laptop riêng tối đa 12 giờ tính từ lúc ghép. Chọn **Ngắt laptop** để thu hồi. Chỉ tín hiệu được trao đổi. Máy chủ hoặc Wi-Fi gián đoạn sẽ làm mất các tín hiệu trong khoảng đó. Còi và phân tích tại máy hoạt động độc lập. Không có hàng đợi gửi bù.

## Bật camera và xem lại sự kiện

1. Mở trang chủ, bấm **Bật camera**. Nếu chưa đăng nhập, máy canh tại chỗ, không gửi tín hiệu hay hình ảnh về máy chủ. Trình duyệt có thể hỏi quyền dùng camera. Máy có một webcam sẽ dùng webcam đó. Điện thoại ưu tiên camera sau. Khi trình duyệt cho thấy có nhiều camera, bấm nút đổi góc trên khung hình trong lúc đếm ngược hoặc canh nhanh. Máy tắt camera cũ trước khi mở camera khác và đếm ngược lại. Chế độ chỉnh vùng cho phép đổi trong lúc xem thử rồi khoanh lại vùng canh.
   - Muốn xem lại trên máy khác, đăng nhập chủ nhà rồi chọn **Tùy chọn → Lưu ảnh và clip khi có sự kiện** trước khi bấm **Bật camera**.
   - Khi ghép cảm biến, chọn **Thiết bị → Nhóm camera và cảm biến** để đổi nhóm của máy này trong tab. Nhóm mặc định là Sân trước. Đây là thông tin ghép tín hiệu, độc lập với camera trước hoặc sau của điện thoại.
2. Cấp quyền camera và đặt máy xuống. Sau 5 giây, máy kiểm tra toàn khung trong 15 giây đầu. Đi ngang để thử và xem **Hoạt động gần đây**. Khi có chuyển động, máy thử nhận diện người ngay trên thiết bị nếu mô hình đã tải được. Hình ảnh thay đổi trong vùng tài sản chỉ cho biết có chuyển động. Hai lần thấy người cách nhau ít nhất 30 giây trong hai phút có thể nâng mức ưu tiên, kể cả khi đó là hai người khác nhau.
3. Khi yên tĩnh, camera tắt, nghỉ khoảng một phút rồi kiểm tra 10 giây. Máy đang nghỉ có thể bỏ sót chuyển động. Chọn **Xem trực tiếp** trên máy canh để mở một lượt 15 giây. Để khoanh vùng tài sản, bật micro, thử đèn hoặc chọn canh liên tục, chọn **Tùy chọn → Chỉnh góc và vùng canh trước** rồi bật camera. Giữ tab canh hiển thị và màn hình mở khóa. Chuyển trang sẽ dừng canh.
4. Trên máy khác có kết nối tới cùng máy chủ, đăng nhập chủ nhà rồi mở **Cảnh báo → Ảnh và clip sự kiện**. Chọn **Làm mới**, **Xem ảnh**, **Xem clip** hoặc **Xóa**. Máy chủ giữ tối đa 12 sự kiện mỗi nhà, cho xem trong 24 giờ từ khi lưu và dọn bản hết hạn khi khởi động API và mỗi 10 phút. Bản lưu nằm trong PostgreSQL. Hãy bảo vệ máy chủ, bản sao lưu và dùng HTTPS khi kết nối qua mạng. Tài khoản demo chỉ dành cho dữ liệu thử.
5. Khi đã đăng nhập chủ nhà, nút trên trang chủ dùng thời gian còn lại của phiên 15 phút. Để canh lâu hơn, dùng **Thêm điện thoại → Camera nhanh** trên trang HTTPS. Mã QR cấp quyền tối đa 12 giờ. Để lưu ảnh, chủ nhà phải chọn cho phép gửi ảnh trước khi tạo mã và người cầm điện thoại phải đồng ý gửi trên màn hình camera. Cảm biến, mã QR cũ và phiên không cấp quyền không gửi ảnh. Mở riêng `/camera.html` chỉ canh tại chỗ.

Máy chỉ chụp vùng canh khi có chuyển động, thấy người hoặc phát hiện góc nhìn bất thường. Clip không âm thanh bắt đầu sau tín hiệu và kéo dài khoảng 5 giây. Trình duyệt không hỗ trợ ghi clip sẽ chỉ gửi ảnh. Khi đang lưu, máy không mở lượt ghi thứ hai. Các sự kiện cùng loại có thời gian chờ 30 giây. Mất mạng, đóng trang hoặc dừng sớm có thể khiến bản lưu không tới máy chủ. Không có phát trực tiếp từ xa. Dùng hình thử và chỉ lưu hình khi được phép.

## Phone camera (local motion detection)

**Canh qua email** runs person detection for photo emails on the current device. The separate **Thiết bị → Dùng camera điện thoại** mode compares small frames locally and sends event metadata only. Select **Nhận diện người ở lâu từ 60 giây** before starting to add on-device detection without SMTP. Starting one mode replaces the other on that device. The dashboard loads the person detection libraries only for camera modes with person detection and polls gateway diagnostics only while the simulator is expanded.

### Turn a spare phone into a motion camera

**Try it locally.** Open `/camera.html` over trusted HTTPS or tap **Bật camera** on the signed-out home page. Prop up the phone facing the doorway or parking space. To adjust the area, check **Chỉnh góc và vùng canh trước**, tap **Bật camera**, allow camera access and drag a rectangle over the area to watch. Check the light reading and walk through the rectangle. Look for **Đã thấy**. Tap **Bắt đầu canh** and leave the phone still during the five-second countdown. An optional chime plays on this phone. The standalone mode makes no event API calls, requests no microphone by default and saves no recordings. Three marks show where motion was seen in the selected image during the walk test. They do not prove coverage outside the frame.

**Choose when to open the camera.** On the quick camera page, select **Khi nào mở camera?** during preview. The default is **Cân bằng**. Both power-saving modes stop the video tracks after the countdown. The phone cannot see motion while the camera is closed.

| Mode | When video runs |
| --- | --- |
| Chỉ khi có tín hiệu | A local sound onset with microphone permission, a paired sensor signal or **Xem trực tiếp** opens a 15-second check. Enable a trigger before arming. |
| Cân bằng | Same triggers plus a 10-second check after 60 seconds of rest. Rest doubles if the browser reports under 15% while discharging. |
| Liên tục | The video track stays open throughout monitoring. |

Motion can extend a short check up to 60 seconds. A linked camera reports its waiting status to the household. Pairing permission alone cannot establish that a sensor is working. Test the complete path by tapping the sensor fixture and watching the camera phone wake and return to standby. Keep both tabs visible. Automatic camera reacquisition may fail on a specific browser. The display, network and optional microphone still use power. No measured battery savings are claimed.

**Connect phones to one home.** On the same trusted Wi-Fi network, open the [shared HTTPS site](#optional-phone-access-on-the-same-lan) on the owner's device. In **Thiết bị → Thêm điện thoại**, choose **Camera nhanh**, pick a zone and select **Tạo mã dùng một lần**. Scan with the spare Android phone or iPhone and select **Chỉnh góc và vùng canh trước** and tap **Liên kết và bật camera**. No household password is needed on that phone. Check the angle and start monitoring as above. The chime defaults to off when linked. Preview alone sends no motion events.

- Keep the QR private. It expires after five minutes and can be used once. Creating another invitation invalidates the old invitation. Redeeming it replaces the prior quick session in that zone. Each of the three zones can have one quick camera and one quick vibration sensor with separate invitations and revocation. **Thu hồi quyền gửi** cancels both the invitation and the session. It cannot remotely switch off a camera.
- A quick session lasts for up to 12 hours in one zone and lives only in the tab. Reloading requires a new code. Pairing status means the grant is valid, not that a camera is online. The server stores event metadata. By default the camera sends only event metadata. Media requires the separate evidence option described above. The camera does not send audio or photo emails. Person detection runs locally.
- Keep the page visible and the device powered. Hiding the tab stops capture. A [screen wake lock](https://developer.mozilla.org/en-US/docs/Web/API/Screen_Wake_Lock_API) is requested when arming but may be unavailable or released. Check the angle again after rotating the phone. Camera shake, low contrast and lighting can produce missed or false alerts. Failed transmissions are not queued on the phone. This web mode needs testing on physical phones before prolonged use.

Run `node tests/placement_test.js` and `node tests/quick_camera_test.js` for synthetic motion and lifecycle checks. The .NET dependency tests cover concurrent invitation claims and revocation.

<a id="early-warning"></a>

### Cảnh báo sớm và thông báo khi khóa màn hình

**Trên máy canh**, mở Camera nhanh bằng mã QR của khu vực. Chọn **Vùng canh** và kéo trên ảnh để giới hạn phần cần quan sát. Chọn **Vùng tài sản** và khoanh thêm một khung vàng quanh xe hoặc đồ cần giữ. Hai lần thay đổi hình ảnh đủ lớn trong khung vàng cách nhau tối đa 1,5 giây có thể tạo sự kiện riêng. Máy không xác định được ai lấy đồ. Vùng đã vẽ chỉ tồn tại trong phiên Camera nhanh. Khi thử, chọn **Liên tục** để thấy kết quả ngay. Khi camera nghỉ, máy cần tín hiệu đánh thức hoặc lượt kiểm tra định kỳ mới nhìn thấy hình ảnh.

**Trên máy chủ nhà**, mở Camera để xem thứ tự tín hiệu trong hai phút gần nhất của từng khu vực. Máy chủ xử lý tín hiệu từ các thiết bị đã liên kết và các chế độ canh có đăng nhập. Nút tạo sự kiện mô phỏng không kích hoạt Web Push.

| Mức | Ví dụ | Thông báo đẩy |
| --- | --- | --- |
| Theo dõi | Chuyển động thông thường | Không |
| Cần kiểm tra | Cửa rung, xe dịch chuyển, chuyển động trong vùng tài sản hoặc camera Android xác nhận người | Có |
| Ưu tiên | Cảm biến và camera cùng báo, nhiều đợt rung riêng biệt hoặc góc nhìn bất thường | Có |
| Khẩn | Có tác động lên cửa hoặc xe và dấu hiệu camera bị che hay lệch | Có |

Mỗi khu vực hạn chế báo lặp trong 60 giây. Khi mức tăng, hệ thống cho phép báo tiếp ngay. Tắt đèn hoặc đổi vị trí đặt máy cũng có thể gây báo nhầm. Trong **Quy tắc cảnh báo**, chuyển động điều khiển vùng tài sản và báo người từ Android, tác động điều khiển cửa và xe, mất kết nối điều khiển cảnh báo camera bất thường. Thiết bị Android mất liên lạc có cảnh báo riêng. Các mức trên là quy tắc thử nghiệm, không phải xác suất mất cắp.

#### Cấu hình Web Push cho máy nhận

1. Cập nhật API, gateway và worker cùng phiên bản. Chuẩn bị [HTTPS được điện thoại tin cậy](#optional-phone-access-on-the-same-lan). Máy chủ cần truy cập Internet tới dịch vụ push của trình duyệt. Đặt `PHONE_HOST` và `PHONE_BIND` theo hướng dẫn mạng nội bộ.
2. Từ thư mục dự án, thay địa chỉ ví dụ bằng email liên hệ của người vận hành. Chạy lệnh tạo khóa **một lần** bằng Node.js. Tệp `.env.webpush` chứa khóa riêng và đã được loại khỏi Git. Sao lưu an toàn, dùng cùng bộ khóa trên các bản sao API. Không gửi tệp này cho điện thoại.

   ```bash
   node scripts/create-push-keys.cjs mailto:admin@example.org
   docker compose --env-file .env --env-file .env.webpush -f compose.yaml -f compose.phone.yaml build api
   docker compose --env-file .env --env-file .env.webpush -f compose.yaml -f compose.phone.yaml up -d --no-build
   ```

   Khi chạy lại Compose, tiếp tục truyền cả hai tệp. Nếu chạy API trực tiếp, cấp ba biến `PUSH_SUBJECT`, `PUSH_PUBLIC_KEY`, `PUSH_PRIVATE_KEY` cho tiến trình API. Bỏ trống cả ba để tắt Web Push.
3. Trên điện thoại nhận, đăng nhập qua HTTPS. Trên [iPhone hoặc iPad từ phiên bản 16.4](https://webkit.org/blog/13878/web-push-for-web-apps-on-ios-and-ipados/), thêm trang vào Màn hình chính và mở bằng biểu tượng đó. Vào **Cảnh báo và nhật ký → Bật thông báo đẩy** và cấp quyền. Chọn **Gửi thử**, kiểm tra cả khi khóa màn hình. Màn hình khóa chỉ hiện mức cảnh báo. Mở trang để xem khu vực và diễn biến, cần truy cập được máy chủ.
4. Thử hai lần gõ vào giá đỡ máy cảm biến rồi đi qua vùng canh cùng khu vực. Kiểm tra cảnh báo tăng mức. Dùng **Tắt thông báo đẩy** để ngừng nhận trên trình duyệt đó. Đăng xuất cũng yêu cầu hủy đăng ký. Đóng tab hoặc hết hạn phiên đăng nhập không tự hủy đăng ký.

**Giới hạn.** Web Push dùng dịch vụ của trình duyệt, có thể trễ hoặc thất bại. Đã xếp hàng gửi chưa xác nhận máy nhận đã hiển thị thông báo. Trình duyệt nhận có thể đóng trang, các trang web làm camera và cảm biến vẫn phải hiển thị. Bản này giới hạn máy chủ gửi tới các địa chỉ FCM, Apple Web Push và Mozilla được liệt kê trong [GuardPush.cs](GuardPush.cs). Không gửi ảnh qua Web Push. Xem [luồng xử lý và giới hạn](docs/architecture.md#early-warning-delivery).

<a id="sensor"></a>

### Thêm cảm biến để camera chỉ mở khi có tín hiệu

**Nếu có hai điện thoại cũ, hãy thử trước khi mua phụ kiện.** Gắn máy A vào cánh cửa để đo rung. Đặt máy B trên giá cố định nhìn về phía cửa. Khi A báo rung, B có thể mở camera khoảng 15 giây để kiểm tra rồi nghỉ. Nếu cả hai máy cùng gắn trên cửa, rung lắc có thể làm hình ảnh thay đổi và gây báo nhầm.

Nếu chỉ có **một máy**, [ứng dụng Android](android-guard/README.md#chọn-cách-dùng-pin) có thể dùng cảm biến gia tốc và ánh sáng của chính máy khi phần cứng hỗ trợ. Máy đặt trên kệ xa cửa có thể không nhận được rung. Trên web Android hoặc iPhone, có thể bật **Dùng micro phát hiện tiếng động đột ngột**. Khi camera nghỉ, trang web không nhìn thấy người đi qua hoặc ánh sáng thay đổi.

#### Ghép hai máy bằng QR

1. Mở [HomeSentinel qua HTTPS trong mạng nội bộ](#optional-phone-access-on-the-same-lan). Đăng nhập bằng tài khoản chủ nhà trên máy quản lý. Chọn **cùng một khu vực** cho cả hai máy, ví dụ **Cổng và trước nhà**.
2. **Máy B làm Camera nhanh**. Vào **Thiết bị → Thêm điện thoại → Camera nhanh · quét mã QR**. Tích **Cho máy này nhận tín hiệu mở camera và bật đèn từ cảm biến cửa hoặc xe cùng khu vực** trước khi tạo mã. Dùng B quét mã, mở camera, chọn **Chỉ khi có tín hiệu**. Trong **Cảm biến và đèn**, bật **Nhận kích hoạt từ cảm biến cùng khu vực**. Bấm **Bắt đầu canh** và chờ thấy **Camera đã tắt**.
3. **Máy A làm cảm biến**. Trong **Thêm điện thoại**, chọn **Cảm biến cửa hoặc xe · quét mã QR** rồi **Tạo mã dùng một lần**. Dùng A quét mã mới, chọn vị trí gắn, bấm **Liên kết và bật cảm biến** và cấp quyền chuyển động. Giữ máy yên ít nhất 3 giây đến khi thấy **Đang theo dõi**.
4. **Thử từ đầu đến cuối** theo bảng dưới. Kiểm tra A báo **Đã gửi**, B mở camera rồi trở lại trạng thái chờ khi hết hoạt động. Đợi ít nhất 30 giây giữa hai lần thử. Muốn nhận thêm cảnh báo trên trang chủ, bật **Quy tắc cảnh báo → Tác động lên cửa hoặc xe**.

| Chế độ trên máy A | Cách thử trên giá đỡ | Sự kiện dự kiến |
| --- | --- | --- |
| Cửa · rung nhiều lần | Gõ hai lần riêng biệt cách nhau 0,25–3 giây, để máy hết rung giữa hai lần | `door_vibration` |
| Xe · bị nghiêng hoặc dịch chuyển | Nghiêng giá đỡ khoảng một giây rồi trả về vị trí ban đầu | `vehicle_movement` |

Nếu B dùng **ứng dụng Android** thay cho Camera nhanh, thay bước 2 bằng [ghép nối Android và cấu hình email](android-guard/README.md). Chọn **Chỉ khi có tín hiệu**, bật **Nhận tín hiệu từ máy cùng khu vực qua mạng** rồi bấm **Canh qua email**. Thử lại khi khóa màn hình vì Android có thể trì hoãn tín hiệu lúc ngủ sâu.

**Nếu camera không mở**, kiểm tra quyền chuyển động trên A, quyền nhận tín hiệu trên B và khu vực đã ghép. Giữ các trang web hiển thị và màn hình mở khóa. Mã nhanh dùng một lần trong 5 phút, phiên kéo dài tối đa 12 giờ. Tải lại trang cần mã mới. Mỗi khu vực có một cảm biến nhanh và một camera nhanh. Ghép máy mới cùng vai trò sẽ thay máy cũ. Tín hiệu kích hoạt chỉ tồn tại 8 giây nên mất mạng có thể khiến B bỏ lỡ dù A đã báo gửi thành công.

#### Cảm biến rời cần bổ sung gì?

**Đây là kế hoạch phát triển.** HomeSentinel chưa ghép trực tiếp cảm biến rời. Nên chọn loại cảm biến theo tình huống còn bị bỏ sót sau khi thử hai điện thoại.

| Tình huống | Phần cứng đề xuất | Việc cần làm trong ứng dụng |
| --- | --- | --- |
| Cửa mở nhẹ, không đủ rung | Công tắc từ gắn vào cửa và khung cửa | Thêm sự kiện mở cửa, lọc tín hiệu lặp và hiển thị trạng thái đóng/mở |
| Người đi qua trong tối, chưa chạm cửa | Cảm biến chuyển động hồng ngoại thụ động (PIR) | Dùng tín hiệu để mở camera kiểm tra. Chỉ bật đèn khi tối và người dùng đã cho phép |

Ưu tiên thử **một công tắc từ ở một cửa** trước khi mở rộng.

- [ ] Chọn một thiết bị mẫu và bộ chuyển tiếp có thể gửi tín hiệu về máy chủ trong mạng nội bộ. Xác minh giao thức trước khi mua thêm.
- [ ] Cấp quyền riêng cho từng thiết bị, gắn với đúng hộ và khu vực, hỗ trợ thu hồi. Không lưu tài khoản chủ nhà trên bộ chuyển tiếp.
- [ ] Bổ sung loại sự kiện vào [luồng xử lý](HomeSecurity.cs), [quy tắc cảnh báo](HomeRules.cs) và giao diện. Chỉ [phát tín hiệu mở camera](NightGuard.cs) sau khi gateway chấp nhận sự kiện.
- [ ] Thử mở nhẹ, đóng mở liên tiếp, mất mạng, hết pin và gửi sai khu vực. Đo độ trễ đến khung hình đầu tiên, số lần bỏ sót, báo nhầm và mức hao pin so với hai điện thoại.

### Night checks with spare phones

1. On the trusted HTTPS dashboard, pick **Thiết bị → Thêm điện thoại → Camera nhanh**. Enable **Cho máy này nhận tín hiệu mở camera và bật đèn** before creating the QR if you want a separate phone to trigger a check. A normal QR cannot receive those signals.
2. On the camera phone, scan the QR and open the rear camera. Expand **Cảm biến và đèn**. Press **Thử đèn 5 giây** and check the result. Enable **Bật đèn máy** and **Nhận kích hoạt từ cảm biến**. Optionally enable local person detection, wait until the model loads, then start monitoring. Keep the tab visible.
3. In **Thêm điện thoại**, select **Cảm biến cửa hoặc xe · quét mã QR** for the same zone. Scan the new code with a second phone. Set the mode to door or vehicle, secure the phone to a test fixture and enable motion access. Leave it still for three seconds. Keep the sensor page visible. Test with two distinct taps on the fixture. A signed-in dashboard sensor can also send an activation while its login remains valid.
4. The receiving camera must already be armed. In low light a recent signal can activate a supported torch for five seconds. Two starts are separated by at least 30 seconds in a running session. Check actual behavior on each device. An unsupported camera needs a separate motion light. Enable **Kiểm tra khi ánh sáng tăng lúc camera mở** to analyze the newly lit scene. A rise in brightness alone should not trigger an incident.
5. **Dùng micro** requests separate permission for local loudness detection. It measures abrupt changes in volume and cannot classify footsteps, speech or glass. No audio is recorded or sent. Disable the option or stop capture to release the microphone. Keep this off if bystanders have not consented.
6. Review **Kiểm tra trước khi canh đêm** on the dashboard. Reports of low light, weak battery when available and sustained black frames are hints. A black image can also mean the lights went out. A missing heartbeat may mean a stopped tab. The dashboard can notify on these changes while open if notifications are enabled. Each camera or sensor reports roughly once a minute. Recent health expires after 85 seconds.

The browser uses visible light. A stationary phone cannot detect an approaching person in total darkness without another cue. A white LED can reveal camera placement, disturb others and reflect off windows. Test with a fixture and avoid aiming at people or traffic. No browser or phone model is assumed to support torch, battery reporting, wake lock or background monitoring. The optional [Android guard](android-guard/README.md) has a separate native night mode for confirmed person-photo emails.

**Personalization.** Use **Bình thường**, **Đáng ngờ** or **Báo nhầm** on alerts. The dashboard shows the order of recent signal types and household-specific advice. Rules and notifications are not silently disabled. This is bounded statistical feedback, not a trained theft predictor. No shared training dataset is collected. See the [decision rules and boundaries](docs/architecture.md#night-signals-and-household-feedback).

Run `node tests/night_test.js` for synthetic light, sound and trigger checks. Also run the quick camera and sensor tests, the .NET tests with isolated PostgreSQL/Redis and the Android unit tests.

### Multiple phones and early warning

For the **signed-in** camera, presence and vibration modes, use the preset QR options below. Quick cameras use the separate invitation flow above and contribute to the same motion rules.

1. Configure [trusted LAN HTTPS](#optional-phone-access-on-the-same-lan). In **Thiết bị → Thêm điện thoại**, check the HTTPS address and choose a mode and zone for each phone. Use the same zone for a sensor and camera monitoring the same area. There are three fixed zones. A zone is not a verified device identity.
2. Scan the QR with an Android phone or iPhone. It opens the selected zone in the browser. This preset link contains only the HTTPS origin and a mode/zone fragment, with no credentials or pairing token. Check the address before signing in to the same household as an owner or member. Choose **Bật camera điện thoại** or **Bật cảm biến** and grant permission. Keep the tab visible and the screen awake. The browser session expires after 15 minutes. Sign in and restart monitoring when prompted.
3. In camera mode the phone sends at most one motion event per 30 seconds and a heartbeat roughly every 60 seconds without motion. No photos or video are uploaded in this mode. Zone status indicates recent events, including simulated ones. It does not establish a live video connection.
4. With **Chuyển động từ camera điện thoại** enabled, the visible dashboard checks the latest 100 non-heartbeat incidents from each household snapshot every five seconds. It shows a temporary warning for motion in at least two distinct zones over the last two minutes, and attempts a browser notification on entry if notifications are enabled. The window uses event timestamps and the dashboard clock. Delays, clock skew, a busy timeline or an unavailable server can hide signals. History filters do not affect the warning. It is not a stored alert, background push, theft prediction or evidence of the same person moving across zones. Lighting changes and camera shake can trigger it. Native Android and Mac photo alerts do not feed this rule.
5. Use **Cảnh báo và nhật ký** for alert review, history filters and rules. Use **Mô phỏng sự kiện và kiểm tra kết nối** for the separate gateway demo. Closing the phone camera panel stops its camera and schedule.

### Door, vehicle and prolonged presence alerts

In **Thiết bị → Cảm biến cửa và xe**, pick the mounting location and zone. Mount the phone firmly on a test fixture, start the sensor and keep it still for three seconds. The meter shows acceleration relative to the calibrated threshold. Raw readings stay in the tab. These experimental thresholds need verification on each phone and mounting surface.

- **Cửa hoặc cổng** reports `door_vibration` after two separate impacts 0.25–3 seconds apart.
- **Xe đang đỗ** reports `vehicle_movement` after sustained acceleration or tilt for about one second. It needs a return to rest before another report. It cannot measure distance or reliably detect a vehicle moving smoothly.
- Both modes limit reports to one every 30 seconds. They stop on panel close, a hidden page, a reauthentication prompt or loss of samples. A standalone sensor does not update camera liveness. The browser must provide [motion readings](https://developer.mozilla.org/en-US/docs/Web/API/DeviceMotionEvent/accelerationIncludingGravity) and may request [motion permission](https://developer.mozilla.org/en-US/docs/Web/API/DeviceMotionEvent/requestPermission_static) when the user presses the button.
- With the optional person detector or browser email guard, `person_lingering` is sent once after 60 seconds of person detections. A gap of at least five seconds resets the timer. It counts presence in the frame, potentially across different people. This event adds no photo uploads.
- The owner can disable physical or prolonged-presence alerts in **Quy tắc cảnh báo**. The history still records events. When an enabled physical signal and a camera motion or prolonged-presence signal share a zone within the last two minutes, the open dashboard prioritizes that zone. The combined banner is computed locally. Individual alerts follow the usual five-minute grouping. A moving camera can itself cause image changes, so use separate devices for independent observations.

Update the worker and gateway before enabling these events in the web UI. An older worker will reject unfamiliar event types. Run `node tests/sensor_test.js`, `node tests/ui_motion_test.js` and `node tests/guard_camera_test.js` to check synthetic detection, warning correlation, QR links and guard behavior.

### Phone camera scheduling

To schedule the camera, set **Tự bật từ** and **đến** (default 23:00–05:00 in the device’s local time), then select **Bật lịch camera** and grant camera permission. The camera may briefly open for permission before waiting outside the scheduled window. The schedule is active only while this page remains open; it is not saved across reloads. Keep the home screen visible and the device awake. Hiding the tab stops motion capture without sending an email. A scheduled camera can restart on return within its time window. If the page is hidden while waiting outside the scheduled window, monitoring can start when it is visible again during that window. **Tắt lịch** or **Dừng camera** disables the schedule and stops capture. Browser restrictions, sleep and timer throttling can delay or prevent scheduled starts and stops; this is not unattended background monitoring.

The default motion detector compares frames and is sensitive to lighting and camera shake. The optional AI model may miss people or misclassify objects. It stops when the page is hidden or the user leaves the home screen, and there is no background recording or push. The gateway must be reachable for events to be saved; a browser offline queue is not implemented. Camera access requires HTTPS or localhost. The main Compose setup binds to localhost over HTTP; use the optional LAN HTTPS proxy and sign in with a HomeSentinel account to test the phone camera.

## Android phone guard (experimental native app)

The [Android guard](android-guard/README.md) adds a native camera client for Android 8.0+ with a bundled on-device person detector, owner-issued one-time QR pairing, a camera foreground service, manual/scheduled torch lighting, encrypted bounded photo retries and device liveness. It uses the existing tenant/camera-scoped photo API and server SMTP sender; no cloud AI key is required. The portal's **Camera AI trên Android** section creates/revokes pairing and shows reported state. Use LAN HTTPS with a trusted certificate; the normal localhost-only stack is not directly reachable from a phone.

Android Guard 0.4 defaults to **Cân bằng**, with separate event-only and continuous modes. The phone can respond to repeated impacts on its mount or a rise in ambient light when the relevant sensors are present. Opt into linked signals to use another phone in the same zone. Update the server before installing this client so the dashboard understands the new waiting state. A waiting device can be online with no active camera.

Build/install instructions, API contracts, delivery trade-offs and a physical-device checklist are in the app README. The source and automated checks do not establish reliable locked-screen or overnight operation on a particular phone. Camera start is user initiated; the light schedule does not start the camera from the background. Missing device heartbeats or frames create a dashboard alert and can trigger Web Push when enabled. Native person photos bypass Kafka and are not saved in event history. The existing browser and Mac clients retain their separate behavior.

## Laptop webcam guard (local demo)

**Canh qua email trên laptop** cấp quyền gửi ảnh riêng cho đúng khu vực trong tối đa 12 giờ từ lúc bật webcam thành công. Kiểm tra dòng “Phiên gửi ảnh đến” dưới camera. Trang báo khi còn khoảng 15 phút và không tự gia hạn. Nếu SMTP hoặc mạng lỗi tạm thời, trang thử lại cùng một sự kiện tối đa 4 lần; nếu người vẫn còn thì nghỉ 60 giây rồi thử thêm tối đa 3 đợt. Đợt mới dùng sự kiện mới, trừ khi máy chủ vẫn đang gửi đúng sự kiện đó. Thư không xác nhận được, lỗi vĩnh viễn, tắt camera hoặc đăng xuất thì không gửi lại. Phiên tài khoản vẫn hết hạn sau 15 phút. Khi đó dashboard và sự kiện Gateway cần đăng nhập lại, nhưng cảnh báo ảnh tiếp tục bằng quyền riêng. Quyền gửi ảnh không cấp quyền xem dữ liệu, đổi email hoặc đặt lịch mới.

Giữ tab hiển thị, máy không ngủ, Docker và Internet hoạt động. Dừng canh hoặc đăng xuất sẽ yêu cầu xóa phiên trong Redis. Ẩn tab hoặc mất webcam dừng canh và thử gửi cảnh báo cuối. Tải lại trang làm mất quyền trong bộ nhớ tab. Nếu mất mạng lúc dừng, bản ghi máy chủ tự hết hạn. Muốn canh tiếp cần đăng nhập và bật lại. Lịch chưa bắt đầu cần phiên tài khoản còn hiệu lực lúc khởi động camera.

Use **Camera → Tùy chọn → Canh qua email** after email setup. The active stop control stays available while scrolling. Under **Thiết bị**, email recipients expand under **Email nhận ảnh cảnh báo**; schedule and Mac app guidance expand under **Hẹn giờ và ứng dụng Mac**. The receiving email setting accepts one to five addresses, sent as Bcc so recipients are hidden from each other. The owner can also enable a local-time start/end schedule; it lasts for the current open tab, turns the camera off quietly outside the chosen hours, and stops if camera permission or capture fails. It cannot run while the tab is hidden or the device sleeps. The browser asks for camera permission when the schedule is enabled, even if the start time is later, and may briefly open the camera for that check.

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

Use an SMTP credential issued for the sending account; do not put it in the UI or commit it. For a Gmail sender, see [Google's app-password guidance](https://support.google.com/mail/answer/185833?hl=en); app passwords require 2-Step Verification and may be unavailable for some account types. Open `http://localhost:8080`, sign in as the household owner, save one to five receiving addresses, and select **Canh qua email**. Grant webcam permission, leave the Home view visible and keep the laptop awake. Web recipient addresses are stored per household in PostgreSQL. The standalone Mac guard uses its own local recipient configuration. Only owner/member sessions can send a guard image; the API validates and bounds JPEG uploads to 350 KB. Images are held transiently for email and are not written to the application database or object storage. The sender account is shared by the local deployment, while recipients remain tenant scoped.

For native camera clients, an owner can issue or rotate a credential scoped to one camera with `POST /api/guard/devices/front/token` (replace `front` with `gate` or `back`). The response contains the random bearer token once; store it securely on that camera. Device status uses `GET /api/guard/device/status?camera=front`, and photo uploads use `POST /api/guard/device/photo?camera=front&reason=motion` with the JPEG body and `Authorization: Bearer <device-token>`. A credential for one camera cannot report or upload for another. Revoke it with `DELETE /api/guard/devices/front/token`; provisioning and revocation require the household owner session. PostgreSQL stores only a SHA-256 digest, and rotating the credential invalidates the prior value. These routes provide a device-authentication foundation; they do not turn the browser phone flow into a background camera service.

On an isolated local stack, `python3 tests/guard_device_auth_integration.py` checks household/camera scoping, owner-only provisioning, rotation and revocation. It creates two synthetic households and removes its camera credentials afterward.

This browser-based demo cannot keep monitoring after a tab closes, the browser exits, the laptop sleeps, power fails, or the network is lost. A disabled or covered camera may leave only an older frame or no frame. Audio may be blocked or paused by the browser. A temporary SMTP or network failure is retried only while this tab stays open: four attempts on the same event, then at most three more rounds a minute apart while the person remains. A later round uses a new event unless the server is still sending the original one. Nothing is stored for a later retry after the tab closes. SMTP acceptance does not guarantee delivery to the inbox; verify with a controlled test. Test with synthetic scenes; do not rely on this as a safety alarm.

### Standalone HomeSentinel Guard for Mac

Run `scripts/package_mac_guard_dmg.sh` on a Mac to create `dist/HomeSentinel-Guard-macOS-<architecture>.dmg`. Open the disk image and drag **HomeSentinel Guard.app** into Applications. The native app does not need the web portal, Docker, the local API, or a device token. This local build is unsigned and not notarized for public distribution; a downloaded copy may require macOS security approval. Apple recommends Developer ID signing and notarization before wider distribution.

For optional email alerts, enable **Gửi Gmail**. In the app, click **Cài Gmail** or use the menu-bar icon's **Cấu hình Gmail** item. Enter the sending Gmail account, one to five receiving addresses, and its Google App Password. The password is stored in the current user's macOS Keychain; only the addresses are stored in `~/Library/Application Support/HomeSentinel Guard/mail-config.json`. **Gửi thử** sends a message without a camera photo so you can check delivery. The app sends directly to Gmail over TLS and does not place receiving addresses in the email headers. The web portal keeps its separate household settings; editing one does not edit the other. See [Google's App Password guidance](https://support.google.com/accounts/answer/185833?hl=en).

Select **Xem camera** to open a live webcam preview and adjust the camera angle. Drag a rectangle over the window in the preview to enable motion alerts for that area; **Xóa vùng theo dõi** disables it. The selected region is saved on this Mac and is independent of person detection. Use **Chụp và gửi ảnh thử** in the preview to send a real JPEG to the configured recipients without arming or locking the Mac; check the inbox for delivery. Opening the preview alone does not arm monitoring, lock the Mac or send alerts. Close the preview when finished; starting guard or enabling a schedule also closes it. In macOS **System Settings → Lock Screen**, set **Require password after screen saver begins or display is turned off** to **Immediately**. Click **Bật canh phòng và khóa Mac**. The app requests camera permission, waits for its first valid frame, then turns off the display with `pmset displaysleepnow`; the immediate-password setting protects the session. On returning, wake and unlock the Mac, then click **Dừng canh phòng**. That deliberate stop sends no alert. The HomeSentinel menu-bar icon also offers start, stop, silence, email configuration and window controls.

With Gmail enabled, motion in the selected window region sends a photo at most once every 30 seconds, including when no person is detected; lighting changes, reflections, trees and vehicles can cause alerts. Movement detection compares low-resolution frames and may miss motion. If a person and window motion trigger together, the person alert takes priority. Test the selection and actual alerts using the target camera. The Mac app uses Apple Vision to detect people locally. With email enabled it sends a JPEG when a person appears, then attempts another photo every three seconds while the detected person is moving; it stops repeats when they are still or leave the frame. It re-arms the person alert after five seconds without a detection. Detection and movement analysis can miss or misclassify people, particularly in poor light or partial views; test the locked-screen behavior on the target Mac. When a person is first detected, the Mac also plays a local alarm for up to 15 seconds; it stops earlier after about three seconds without a person detection. The alarm will not restart for the same continuous appearance, and re-arms after five seconds without a person. The sound uses the Mac output volume and may be inaudible when muted or routed elsewhere; test it on the device. Window-motion emails do not sound the alarm. If webcam frames stop for more than five seconds, the app sounds a separate alarm until silenced and sends the last available frame, or a text-only warning if it has no frame. No image can be taken after a camera has fully stopped. The app creates a private temporary MIME file for each email and removes it after sending; no video or alert photo is stored in the application database. If an alert email fails, the Mac beeps once and shows a persistent error in the app until a later alert email is sent successfully. This is a local warning; it cannot notify you remotely while offline. Failed emails are not retried automatically. The app uses `caffeinate` while armed to prevent idle system sleep; closing the lid or losing power still stops monitoring.

**Hẹn giờ canh phòng** accepts different local start/end times, including schedules crossing midnight. **Bật lịch** checks the enabled alert options and camera permission, keeps the Mac awake while waiting, then opens the webcam and locks the display at the start time. It stops capture quietly at the end time and waits for the next day. **Tắt lịch** or **Dừng canh phòng** cancels the schedule without an alert. Camera loss cancels the schedule and sounds the alarm. The schedule lasts only while the app runs and is not restored after quitting or rebooting. Enabling it can lock the Mac immediately if the current time is already inside the chosen window.

For quick access on this development Mac, `scripts/install_mac_guard_quick_launch.sh` builds and copies the app to `~/Applications` and installs a per-user login agent that opens the app at login. It imports the existing local `.env` Gmail configuration once into the native app, placing the App Password in Keychain, without putting secrets in the app bundle or DMG. It does not start Docker, arm the camera, or restore a schedule. The app can also be opened from Applications or the Dock. To remove automatic startup, run `launchctl bootout gui/$(id -u)/local.homesentinel.guard.startup` and delete `~/Library/LaunchAgents/local.homesentinel.guard.startup.plist`. A powered-off Mac cannot monitor or send alerts, and login startup needs the user's macOS session.

The Mac and web icons share the vector artwork in `wwwroot/icons/icon.svg`. `scripts/build_mac_guard.sh` renders the Mac `.icns` resource from that file; the web manifest includes 192 px and 512 px PNG versions. For native synthetic checks, run `xcrun swiftc mac-guard/GuardArchive.swift tests/mac_guard_archive_test.swift -framework Security -o .guard-build/archive-test && .guard-build/archive-test`, `xcrun swiftc mac-guard/GuardMail.swift tests/mac_guard_mail_test.swift -framework Security -o .guard-build/mac-guard-mail-test && .guard-build/mac-guard-mail-test` , `xcrun swiftc mac-guard/GuardZone.swift tests/mac_guard_zone_test.swift -o .guard-build/mac-guard-zone-test && .guard-build/mac-guard-zone-test`, and `xcrun swiftc mac-guard/GuardSchedule.swift tests/mac_guard_schedule_test.swift -o .guard-build/mac-guard-schedule-test && .guard-build/mac-guard-schedule-test`.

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
3. On the phone, open `https://<computer-LAN-IP>:8443/camera.html` for a [local camera trial](#turn-a-spare-phone-into-a-motion-camera). For photo emails, open `https://<computer-LAN-IP>:8443`, sign in using the HomeSentinel owner account, then open **Camera → Tùy chọn → Canh qua email**. For motion events only, use **Thiết bị → Dùng camera điện thoại → Bật camera điện thoại**. Grant camera access when prompted. The browser may require the CA to be trusted before showing the app.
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
GATEWAY_PUBLISH_INTERVAL_MS=100 API_REQUESTS_PER_MINUTE=8 docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3 --scale gateway=2
PROMETHEUS_URL=http://localhost:9090 EXPECTED_RATE_LIMIT=8 python3 tests/quota_integration.py
GATEWAY_PUBLISH_INTERVAL_MS=100 API_REQUESTS_PER_MINUTE=10000 docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3 --scale gateway=2
```

The integration check creates one household, clears only the local login-quota keys, and stops/restarts the local Redis container; do not run it while another local task depends on Redis.

With at least two gateway replicas and Prometheus running, `python3 tests/gateway_replica_integration.py` verifies both replicas publish concurrently, pauses the tenant queue, enqueues duplicate-safe synthetic events, stops one gateway, and confirms its peer drains the backlog without duplicating event effects. It restarts the stopped container during cleanup. `GATEWAY_PUBLISH_INTERVAL_MS=100` makes concurrent publisher activity observable during this short test.

For a local end-to-end load probe, run `EVENTS=100 CONCURRENCY=20 python3 scripts/load_test.py`. It sends synthetic heartbeats through the gateway, retries edge HTTP 429 responses with backoff, and reports acknowledgement/completion percentiles and throttle counts. Polling and client concurrency affect the measurements, and the script creates persisted events. The [system design doc](docs/system-design-100m.md) records one 100-event reference run. Results are exploratory and do not establish production capacity, p99 SLOs, or 99.99% availability.

For HTTP traffic across reads, camera events and heartbeats, use the k6 workload `scripts/http_scale.js`. It defaults to 10 API reads/s, 5 events/s and 10 heartbeats/s for 30 seconds. This is below the local edge's 30 requests/s per source limit, but exceeds the default 600 requests/minute per-tenant quota; use a token pool, increase the quota for a controlled test, or lower the rates (for example, `API_RPS=6 EVENT_RPS=1 HEARTBEAT_RPS=1`). Run with Docker from the repo root: `docker run --rm -v "$PWD:/work" -w /work -e HOMESENTINEL_URL=http://host.docker.internal:8080 grafana/k6:latest run scripts/http_scale.js`. Set `HOMESENTINEL_USER`, `HOMESENTINEL_PASSWORD`, `HOMESENTINEL_TENANT_ID`, `API_RPS`, `EVENT_RPS`, `HEARTBEAT_RPS` and `DURATION` as needed. For distributed tenant traffic, `TOKEN_POOL_FILE` can point to a mounted JSON file containing bearer tokens for provisioned test households; k6 distributes VUs across those tokens. Keep that file private and use synthetic data. The default single owner token measures one hot household, not the production tenant distribution. The script reports p95/p99 and fails if any iterations are dropped, HTTP failures reach 1%, or checks fall to 99%; raise the load only after provisioning generator capacity and adjusting per-tenant quota for the tested distribution. Camera event and heartbeat requests create persisted synthetic records.

To create a private token pool for a realistic multi-household run, use `python3 scripts/provision_load_tenants.py --count 20`. It creates one synthetic member in each new household and writes JWTs to `.local/scale-token-pool.json` with mode `0600`; it retries HTTP 429 responses using `Retry-After` and refuses to overwrite an existing file. It accepts at most 100 households so tokens fit the 15-minute session lifetime under the default login throttle; start k6 soon after provisioning completes. Pass `TOKEN_POOL_FILE=/work/.local/scale-token-pool.json` to k6. This leaves the synthetic households and member records in PostgreSQL even after the token file is removed; use an isolated demo database and do not run it against production data. The offline contract check is `python3 tests/provision_load_tenants_test.py`.

## Local demo sign-in

The browser opens a sign-in form when a protected request needs authentication. Enter the configured username and password, and optionally a Household ID. On localhost, the form pre-fills the public demo username and password; replace them if the local account was configured differently. On other hosts, enter credentials manually. The password is masked and cleared from the form after sign-in; the bearer session stays in the current tab. **Để sau** dismisses the form without repeated prompts, and **Đăng nhập** reopens it. **Đăng xuất** clears the tab session and reloads the page. The simulator also offers **Phát hiện xe giả lập** and shows the synthetic enrichment result in the latest event journey.

The API now supports per-user bearer sessions backed by PostgreSQL identities. The initial owner is seeded from `HOMESENTINEL_USER` and `HOMESENTINEL_PASSWORD` on first database initialization (local defaults: `demo` / `local-demo-change-me`); passwords are stored as PBKDF2-SHA512 hashes. Unknown-user login attempts also perform a dummy PBKDF2 verification to reduce username timing leaks. Sessions are HMAC-SHA256 signed and expire after 15 minutes. A private `AUTH_SIGNING_KEY` of at least 32 bytes is mandatory; every API replica must share it. Generate one with `openssl rand -hex 32` and store it in the ignored `.env` file. API-to-gateway calls use a second private `GATEWAY_INTERNAL_TOKEN` of at least 32 bytes; the API derives tenant and role from the user token before forwarding, while the direct gateway service credential can access all tenants. Atomic Redis counters enforce a shared `API_REQUESTS_PER_MINUTE` quota per tenant (default 600) and `AUTH_LOGIN_ATTEMPTS_PER_MINUTE` quotas per username and source IP (default 10 each) across API replicas. PostgreSQL stores each user's canonical authorization version; a 5-second Redis cache is updated when passwords, roles, or memberships change, invalidating their existing tokens across API replicas. If an update cannot reach Redis, stale cached authorization may persist for at most the cache TTL; protected requests fail closed during Redis/PostgreSQL verification outages. The API fails closed with HTTP 503 when Redis is unavailable; the local Compose Redis is a single node and is not highly available. The scale profile trusts forwarded client IP only behind its internal Nginx edge, and removes direct API host publishing. Replace the public local owner defaults before phone/LAN testing.

An owner can create another household with `POST /api/auth/tenants`, then sign in with the returned `tenantId`; each household gets its own camera set and default rules. The browser login asks for an optional Household ID (blank selects the demo household). An owner can create a `member` or read-only `viewer` in the active household with `POST /api/auth/users`, change their password with `PUT /api/auth/password`, change a member/viewer role with `PUT /api/auth/users/{username}/role`, and revoke that household membership with `DELETE /api/auth/users/{username}`. Home cameras, rules, events, alerts, processing status and gateway outbox/settings are tenant-scoped in PostgreSQL, and API routes derive tenant scope from the bearer token. Only owner/member can make changes; viewers can read. The browser and integration scripts use bearer login and keep browser tokens only in tab session storage. Legacy Basic auth is disabled by default both in Compose and when running the API directly; set `ALLOW_DEMO_BASIC_AUTH=true` only for compatibility. This is a local multi-tenant foundation, not a production security certification: direct gateway access is trusted and loopback-bound, and the HTTP-only local stack must not be exposed publicly.

## Local monitoring

Start the optional monitoring and trace stack with `OTEL_EXPORTER_OTLP_ENDPOINT=http://jaeger:4317 docker compose --profile observability up -d`. For scaled API replicas, use the combined command in the scale section with that environment variable. Grafana and Prometheus are at `http://localhost:3000` and `http://localhost:9090`; Jaeger's search UI is at `http://localhost:16686`. These ports bind to loopback. The provisioned Jaeger datasource in Grafana lets you follow a request through ASP.NET, gateway HTTP forwarding, Kafka publish headers, and the worker's event processing span. OTLP export is disabled unless the endpoint is set. Sampling defaults to 100% for this one-user local demo; set `OTEL_TRACES_SAMPLER_ARG` between `0` and `1` to lower it. Span processing removes URL query/full target and database statement tags; trace attributes do not contain tenant, camera, or event IDs. Keep traces on a trusted local observability network and set a lower sampling rate before load experiments.

With the observability profile running and OTLP endpoint configured, run `python3 tests/tracing_integration.py` to verify both direct Kafka publishing and the durable gateway outbox reach the worker under the same trace, and that query strings are absent from exported spans.

The HomeSentinel dashboard shows request rate and latency by bounded route, edge throughput/connections, event consumer lag, dependency reachability, PostgreSQL connection pressure, Redis memory, processed-event counters, worker errors, gateway publish errors and the durable gateway outbox backlog (pending count and oldest-event age). Gateway backlog gauges are refreshed from PostgreSQL every 15 seconds; a stale-sample alert identifies loss of that observation path. The pending count uses 256 sequence-sharded counters, avoiding a full per-camera aggregate scan and a single globally locked counter row; the oldest-event lookup uses a partial index. Offline-camera detection uses an indexed last-seen scan and a PostgreSQL advisory lock so only one worker replica performs each periodic sweep. Enrichment workers use a due-time partial index with `SKIP LOCKED` so delayed retries do not require scanning the pending queue. Prometheus discovers every local API/worker replica, a Kafka exporter, and dedicated PostgreSQL, Redis and Nginx exporters; PostgreSQL metrics use a `pg_monitor` role. Prometheus retains seven days locally. Application metrics are process-local counters/histograms and reset on restart; dependency metrics add resource and broker state visibility, but this setup is for local inspection rather than an availability/SLO guarantee. Alert rules are visible in Prometheus but there are no outbound notifications. Exporter ports and Nginx `stub_status` are internal to the Compose network and are not exposed on host ports. Set `POSTGRES_EXPORTER_PASSWORD`, `GRAFANA_USER` and `GRAFANA_PASSWORD` before using the stack on a shared machine.

API, worker and gateway write JSON console logs. HTTP 5xx, exceptions and requests taking at least one second include request ID, W3C trace ID when available, method, route template, status and duration; query strings and tenant/event IDs are omitted. Responses include `X-Request-ID` and, when available, `X-Trace-ID`. Inspect local logs with `docker compose -f compose.yaml -f compose.scale.yaml logs -f api worker gateway`. Compose rotates each container's local logs at 10 MB with three files; production deployments should ship logs to a separate searchable backend.


## Local scale profile

The base Compose profile provisions `home-events` with 12 partitions (replication factor 1 for single-node local testing), allowing up to 12 active consumers in one consumer group. Try multiple stateless API and gateway replicas behind the local Nginx edge and multiple workers:

```bash
docker compose build api
GATEWAY_PUBLISH_INTERVAL_MS=100 docker compose -f compose.yaml -f compose.scale.yaml up -d --no-build --scale api=2 --scale worker=3 --scale gateway=2
```

To run the same scale experiment with Prometheus and Grafana, add `--profile observability` before `up`:

```bash
GATEWAY_PUBLISH_INTERVAL_MS=100 docker compose -f compose.yaml -f compose.scale.yaml --profile observability up -d --no-build --scale api=2 --scale worker=3 --scale gateway=2
```

The scale override removes the direct API and gateway host ports, exposes the Nginx edge at `http://localhost:8080`, and lets the API reach all gateway replicas through Docker DNS. Nginx and Kestrel each cap request bodies at 1 MiB. The edge applies a per-source-IP limit of 30 API requests/second with a burst of 60 and caps each source at 40 concurrent connections. The API sets browser security headers. Redis backs the per-tenant request and login quotas shared across API replicas; the edge limit remains local to this one Nginx instance. Gateway replicas claim pending outbox rows with PostgreSQL row locks; only the oldest pending event per tenant/camera can be claimed, allowing concurrent cameras while keeping each camera's sequence. The lock is held through Kafka ACK and the PostgreSQL state update; a crash after ACK may still cause redelivery, which the worker's event ledger makes idempotent. API, worker and gateway use the `DB_POOL_MAX` connection cap, default 10 per process. At two API, three worker and two gateway replicas this allows up to 70 pooled app connections against the local PostgreSQL default of 100, leaving room for monitoring and administration; increasing replicas requires a connection budget or pooler. `REDIS_URL` is configurable for a managed Redis endpoint; production should use authenticated TLS and a highly available deployment. These are local safeguards; they are not a highly available quota service or substitute for an external WAF. Kafka, PostgreSQL, Redis, the edge, and host remain single instances. This is a concurrency and process-recovery experiment, not capacity evidence. The 100-million-user and billion-request figures in the design doc remain workload assumptions and goals, not capacity demonstrated by this repository.

## Synthetic vehicle enrichment (local demo)

Submit a synthetic detection through `POST /api/gateway/events` with the usual `HomeEvent` fields and `type` set to `vehicle_detected_synthetic`. Use a unique `eventId`, one of the configured camera IDs, a current `occurredAt`, `durationSeconds: 0` and `plate: null`. The gateway stores it in the outbox and the Kafka worker atomically stores the event and pending enrichment. A separate worker loop claims pending rows with `FOR UPDATE SKIP LOCKED`, invokes the asynchronous synthetic provider and persists the result. Provider calls have a five-second timeout; failed attempts are rescheduled with a short delay and become `failed` after three attempts, so one bad job does not indefinitely block later jobs. An owner or member can retry a failed job using `POST /api/vehicles/events/{eventId}/retry`; the latest synthetic event journey also offers a retry button. The operation is tenant-scoped and only changes failed jobs; viewers cannot retry. Worker metrics expose completed jobs, failed attempts and jobs that reached the retry limit. Duplicate events do not create duplicate jobs. Query `GET /api/vehicles/events/{eventId}` with a bearer token: 404 means the event is not yet visible to that tenant, `pending` means enrichment is queued or awaiting a retry, `failed` means the retry limit was reached, and `completed` includes `provider: synthetic-v1` and a `simulated-*` class. These attributes are deterministic placeholders, **not AI inference, ALPR or vehicle recognition**.

Completed results are immutable and cached in Redis for at most 60 seconds using tenant-scoped hashed keys. A Redis Lua admission script limits this cache to 256 unexpired entries across tenants; when full, reads continue through PostgreSQL. Pending, failed and missing results are not cached. Completion defensively deletes the corresponding key; its admission slot may remain reserved until its original TTL expires. Cache read/write failures fall back to PostgreSQL; the API's separate authentication and quota checks still fail closed when Redis is unavailable. The entry cap assumes the cache index is not independently evicted or modified; it does not limit total Redis memory or other Redis uses. The provider currently runs inside the worker and is not a remote AI service; integrating one would require a contract, cancellation-aware client, suitable retry/dead-letter policy, credentials and data handling. A provider that ignores cancellation can continue running after the timeout; the current fake is synchronous and side-effect free.

`python3 tests/vehicle_integration.py` exercises the synthetic flow and creates a household and events; use an isolated demo stack. Set `REDIS_CONTAINER` to the name of its Redis container, or `TEST_REDIS_PORT` for an isolated local Redis, to inspect cache TTL. Run the focused .NET tests and produce a coverage report with `dotnet test tests/HomeSentinel.Tests/HomeSentinel.Tests.csproj --configuration Release --collect:"XPlat Code Coverage"`; database/cache tests require `TEST_DATABASE_URL` and `TEST_REDIS_URL` for isolated PostgreSQL and Redis services and are otherwise reported as skipped. The identity integration test also requires a test-only `AUTH_SIGNING_KEY` of at least 32 bytes. CI provides these dependencies and a test key. `EVENTS=20 CONCURRENCY=4 python3 scripts/vehicle_benchmark.py` measures gateway acknowledgement and enrichment latency and briefly pauses forwarding for the authenticated tenant to measure recovery. This writes synthetic events and changes gateway state: run only against an isolated stack, and do not use it during other work. After a run on a fresh test database, `scripts/vehicle_stage_metrics.sql` provides approximate database-timestamp stage percentiles for `bench-*` events; it aggregates all matching runs in that database. A forwarding pause is not a Kafka or network failure. For an isolated Redis-only cache admission probe, set `TEST_REDIS_PORT` and run `python3 scripts/cache_benchmark.py`; it uses DB 15, creates temporary keys and requires a dedicated local instance. See the [local vehicle benchmark](docs/benchmark-vehicle-local.md) for a measured exploratory run and its limits.

A separate, ephemeral [local Kubernetes demo](deploy/kubernetes/README.md) provides API/worker replicas and single-instance dependencies; it is not a production or HA deployment.
