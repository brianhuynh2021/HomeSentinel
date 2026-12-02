# HomeSentinel — thiết kế đa khách hàng và quy mô lớn

Tài liệu này là kiến trúc mục tiêu, không phải mô tả năng lực đã đạt. Repo hiện là demo local có bearer identity, role và tenant-scoped domain tables, nhưng broker/database vẫn đơn, chưa có AI nhận diện, HA hay benchmark quy mô lớn.

## Giả định tải

100 triệu tài khoản đăng ký; 10 triệu người dùng hoạt động/ngày, 20 triệu nhà, 40 triệu camera đăng ký và 10 triệu camera online. Giả định 100 request/người dùng hoạt động/ngày tạo 1 tỷ API request/ngày (11.574/s trung bình). Nếu mỗi camera online tạo 2 event/giờ và một heartbeat mỗi 5 phút, workload bổ sung là 480 triệu event/ngày (5.556/s) và 2,88 tỷ heartbeat/ngày (33.333/s). Các con số là giả định, không bao gồm retry, video hoặc peak. Nếu không batch, tổng là 4,36 tỷ HTTP request/ngày. Đỉnh, skew và thất bại đồng thời cần benchmark riêng.

Video không qua Kafka. Ví dụ 100.000 camera ở 1 Mbps tương đương 100 Gbps đầu vào; đầu ra và lưu trữ phải tính riêng. Không giả định ghi hình liên tục.

## Kiến trúc mục tiêu

Camera/cảm biến → gateway với outbox lưu bền → ingestion API xác thực thiết bị → broker có replication và partition → worker .NET → PostgreSQL, xử lý cảnh báo và enrichment AI bất đồng bộ. Dashboard qua API được xác thực; Redis dùng cho quota phân tán và cache dữ liệu phù hợp. Media dùng service và object storage riêng. Metrics, logs và traces theo dõi từng thành phần.

Mô hình dữ liệu: tenant → home → camera, membership → home, event và alert theo tenant/home/camera. Kiểm tra quyền theo từng đối tượng ở backend; không tin tenant ID từ client. Thiết bị có danh tính riêng và quyền có thể thu hồi. Event có schema version, event ID, camera ID, thời gian, trace ID; broker ACK không có nghĩa worker đã xử lý. Giao hàng ít nhất một lần, xử lý idempotent; transaction DB và outbox cho side effect, retry với backoff và DLQ cho event không hợp lệ.

Mỗi nhà có region ghi chính. Chạy nhiều replica và availability zone; region dự phòng cần fencing writer, mục tiêu RPO/RTO và diễn tập phục hồi. Quy hoạch partition theo key giữ thứ tự, quản lý hot tenant, giới hạn theo nguồn gửi, backpressure và quota gateway. Redis TTL và invalidation cần xét stale data. Một container hoặc service có nhiều replica không tự chứng minh HA.

Mục tiêu đề xuất: ingestion availability 99,99% trên 30 ngày; ingestion p99 < 500 ms và xử lý event p95 < 5 s ở workload xác định khi kết nối bình thường. Đo thành công và độ trễ riêng cho API, worker, cảnh báo và delivery. Camera điện thoại trong trình duyệt không đảm bảo chạy nền liên tục; hệ thống không thay thế đầu báo cháy chuyên dụng.

## Kiểm chứng

Chạy benchmark end-to-end steady state, burst và soak với phân phối tải, payload, retry và cấu hình được ghi lại; đo p50/p95/p99, lỗi, backlog, consumer lag, resource saturation và recovery. Diễn tập mất broker/zone/region, restart, replay, database failover và restore. Không tuyên bố 1 tỷ request/ngày hoặc 99,99% trước khi có số liệu phù hợp.

### Local reference run (2026-12-02)

On one Docker Desktop host with the local scale profile (2 API containers, 3 workers, one Redpanda node, one PostgreSQL primary, one Redis node, one SQLite gateway), `EVENTS=100 CONCURRENCY=20 THROTTLE_RETRY_SECONDS=30 python3 scripts/load_test.py` accepted and processed 100/100 synthetic heartbeats in 9.80 seconds (10.2 events/s). Gateway acknowledgement p50/p95/p99 was 162/2,165/4,056 ms; end-to-end p50/p95/p99 was 1,530/4,725/6,509 ms. The run encountered 309 HTTP 429 responses, all from the local Nginx edge; it retried them with backoff. No API-level quota rejections or transient API failures occurred in this run. Local Nginx is intentionally capped at 30 requests/second per source IP; polling contributes substantial request load. This is a reproducible local smoke benchmark, not representative of a distributed production workload and not evidence for the 100-million-user, billion-request or availability targets.

## Tenant isolation and scale implementation status

Current local implementation has PostgreSQL-backed per-user identities, PBKDF2-SHA512 password hashes, 15-minute HMAC-SHA256 bearer sessions, owner/member/viewer roles, household creation, member provisioning, password changes, role changes and household-membership revocation. Write endpoints enforce owner/member roles. Home cameras, rules, events, alerts, processed-event status and gateway outbox/settings have tenant-scoped keys; API reads and writes derive scope from the verified token. The integration check exercises isolation for home data, rules, event status and gateway queue status. The initial local owner is seeded from environment credentials; legacy Basic auth is disabled by default and can be explicitly enabled with `ALLOW_DEMO_BASIC_AUTH=true`. Redis-backed login limits are shared across API replicas. PostgreSQL stores the canonical per-user authorization version, and a five-second Redis cache is updated when passwords, roles or memberships change. This invalidates existing bearer sessions across API replicas; a stale cache can survive a missed Redis update for at most five seconds, while protected requests fail closed when Redis or PostgreSQL verification is unavailable. Direct access to the gateway is trusted and should remain loopback-only. These are a local multi-tenant foundation and tests, not a security certification or production-ready control plane.

API request quotas use atomic Redis counters keyed by authenticated tenant, so API replicas in the same deployment share the `API_REQUESTS_PER_MINUTE` limit (default 600/minute). Login uses separate shared counters for normalized username and source IP (`AUTH_LOGIN_ATTEMPTS_PER_MINUTE`, default 10/minute). Redis failures fail closed with HTTP 503; the local Redis service is a single node. The scale profile trusts `X-Forwarded-For` only behind its internal Nginx edge and does not publish API containers directly. This provides shared quota enforcement across local API replicas, but it is not a multi-zone quota service or global WAF. Current Compose still has one broker node with replication factor 1, one PostgreSQL instance, one Redis instance and a single SQLite gateway. Adding replicas to this Compose stack does not establish HA or large-scale capacity. For production-scale design, use explicitly provisioned partitions, replicated multi-zone broker/database/cache, quota partitioning and hot-tenant controls, token revocation strategy and tested regional failover. Current implementation has not demonstrated 100 million accounts, billion-request throughput or 99.99% availability.

Do not claim those targets based on the local load script. Required evidence includes distributed load generation, sustained and burst traffic, realistic reads/writes/camera event mix, failure injection, queue age/lag, p95/p99, and recovery measurements across replicated infrastructure.
