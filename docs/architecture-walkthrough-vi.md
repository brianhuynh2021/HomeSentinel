# Học và trình bày kiến trúc HomeSentinel theo từng luồng

Tài liệu này giải thích **hệ thống đang chạy trong repo**, theo thứ tự có thể kể trong buổi phỏng vấn. Đọc một luồng mỗi lần, mở [sơ đồ Mermaid](architecture.md) tương ứng, rồi tự nói lại không nhìn tài liệu. Đây là portfolio demo về xử lý **event metadata**; có nhận diện người cục bộ trong chế độ canh phòng web và Mac, nhưng không có video ingestion, ALPR hoặc bằng chứng vận hành production. Luồng gửi ảnh và ứng dụng Mac được mô tả riêng trong [kiến trúc hiện tại](architecture.md#6-browser-guard-person-detection-and-photo-email). [Đối chiếu với vị trí R62212](r62212-alignment.md) ghi riêng những điểm phù hợp và khoảng trống.

## Bản đồ trước khi đi vào chi tiết

`Browser/simulator → API → Gateway → PostgreSQL outbox → Kafka → HomeWorker → PostgreSQL → API/dashboard`

Luồng `vehicle_detected_synthetic` có thêm một nhánh **sau khi HomeWorker ghi event**: `vehicle_enrichments → VehicleEnrichmentWorker → PostgreSQL → Redis cache → API/dashboard`. `API`, `Gateway` và `Worker` là các process .NET riêng, dùng chung một image Docker. PostgreSQL giữ dữ liệu bền; Redis dùng cho quota, cache phiên ngắn và cache kết quả xe đã hoàn tất; Kafka vận chuyển event giữa gateway và worker.

| Thuật ngữ | Hiểu ngắn gọn |
| --- | --- |
| Tenant / household | Một hộ gia đình. Dữ liệu của họ phải được truy vấn theo `tenant_id`. |
| Event ID | Định danh một sự kiện; cặp `(tenant_id, event_id)` là khóa chống xử lý trùng. |
| Outbox | Bảng PostgreSQL lưu event trước khi gateway thử gửi Kafka. |
| Offset | Vị trí đọc của consumer trong Kafka; commit offset sau xử lý thành công. |
| At-least-once | Event có thể được giao lại; ứng dụng phải chịu được trùng lặp. |
| Dead-letter topic | Topic giữ payload không hợp lệ để kiểm tra, không biến nó thành event hợp lệ. |

Ví dụ xuyên suốt: người dùng chọn camera `gate`, tạo event giả lập `person_near_vehicle` với `eventId` mới và `durationSeconds=35`. Browser **không** tự quyết định tenant; API gắn tenant từ token. Quy tắc mặc định chỉ tạo cảnh báo loại này trong khung 23:00–05:00 giờ Việt Nam và khi thời lượng đạt ngưỡng 30 giây. Nếu bạn chọn thời gian giả lập 01:00 trong UI, điều kiện thời gian mới đúng; ví dụ này không có nghĩa là hệ thống đã nhận diện người từ video.

## Luồng 1 — Đăng nhập, xác thực và quota

**Câu hỏi luồng này trả lời:** Ai được gọi API, thuộc household nào, và vì sao một request có thể bị từ chối trước khi vào endpoint? [Sơ đồ chi tiết](architecture.md#1-sign-in-and-protected-api-request).

1. Browser gửi `POST /api/auth/login` với username, password và `tenantId` tùy chọn. Endpoint login được miễn bearer middleware vì người dùng chưa có token.
2. `DistributedQuota.ConsumeLoginAsync` tăng **hai** bộ đếm Redis độc lập: theo IP nguồn và theo username, trong cửa sổ phút hiện tại. Mặc định mỗi giới hạn là 10 lần/phút. Vượt một trong hai sẽ nhận `429` cùng `Retry-After`; Redis lỗi thì `503`.
3. Nếu được phép thử, `IdentityStore.Login` đọc user đang hoạt động và membership trong PostgreSQL, rồi đối chiếu password với PBKDF2-SHA512 hash. Sai mật khẩu hoặc không có membership hợp lệ thì `401`.
4. Khi đúng, API ký bearer token HMAC-SHA256 có user ID, tenant ID, role, `auth_version` và hạn 15 phút. API prime cache phiên trong Redis rồi mới trả token; Redis không khả dụng tại bước này thì trả `503`.
5. Ở mỗi protected request, middleware trong `Program.cs` kiểm tra chữ ký, issuer, audience và thời hạn token. Sai thì `401` trước khi chạy route.
6. Middleware so `auth_version` trong token với version hiện tại: đọc Redis, cache miss thì đọc PostgreSQL và cache 5 giây. Version sai hoặc user không còn hợp lệ thì `401`; Redis/PostgreSQL không kiểm tra được thì `503`.
7. Sau đó middleware tăng quota theo **tenant** trong Redis, mặc định 600 request/phút. Vượt hạn mức trả `429`; Redis lỗi trả `503`. Endpoint mới xét role: `owner`/`member` có thể gửi event, `viewer` chỉ đọc; route không cho phép trả `403`.
8. Khi password, role hoặc membership thay đổi, version trong PostgreSQL tăng. Token cũ bị vô hiệu hóa qua version check; cache Redis ngắn giúp các API replica cùng thấy thay đổi. Có thể còn độ trễ tối đa theo TTL nếu Redis không nhận được cập nhật.

**Vì sao thiết kế vậy:** Tenant và quyền đến từ token được ký, thay vì tin `tenantId` do browser gửi. Redis dùng cho bộ đếm chung giữa nhiều API replica; PostgreSQL giữ version chuẩn của user. Với protected API, lỗi Redis được xử lý theo hướng từ chối request, nên trải nghiệm giảm nhưng không bỏ qua quota/kiểm tra phiên.

**Nói với nhà tuyển dụng (khoảng 45 giây):** “Khi login, em kiểm tra quota theo IP và username, xác thực mật khẩu từ PostgreSQL, rồi cấp bearer token 15 phút có tenant và role. Mỗi request được kiểm chữ ký, auth version và quota tenant trước khi vào endpoint. Role quyết định quyền ghi; tenant lấy từ token để hạn chế truy cập chéo household. Redis giúp chia sẻ quota giữa replica, còn PostgreSQL giữ bản ghi danh tính chuẩn.”

**Đọc code:** [`Identity.cs`](../Identity.cs) (`Login`, `ValidateToken`, `MapIdentity`), [`Quota.cs`](../Quota.cs) (`ConsumeLoginAsync`, `IsAuthVersionCurrentAsync`, `ConsumeTenantAsync`), [`Program.cs`](../Program.cs) (API middleware).

## Luồng 2 — Browser tạo event giả lập hoặc từ camera điện thoại ở chế độ demo

**Câu hỏi:** Event đầu vào đến từ đâu và dữ liệu nào rời thiết bị? [Sơ đồ camera demo](architecture.md#5-event-only-phone-camera-and-event-journey).

1. Simulator trên dashboard cho chọn camera `front`/`gate`/`back`, loại event, thời lượng và biển số giả lập; browser tạo UUID mới và timestamp rồi gọi `/api/gateway/events`. Tùy chọn “01:00 giả lập” chỉ thay timestamp để thử quy tắc đêm.
2. Với camera điện thoại, browser cần HTTPS hoặc localhost và quyền `getUserMedia`. Nó xin **video, không xin audio**. Nếu tab bị ẩn hoặc rời màn hình Home, các media track và timer bị dừng.
3. Khi camera chạy, cứ 1 giây browser lấy mẫu frame 64×48, chuyển pixel sang mức xám, so với frame trước. Một pixel được xem là thay đổi nếu chênh lệch lớn hơn 30; tỷ lệ pixel thay đổi trên 15% thì coi là motion đơn giản.
4. Browser gửi tối đa một `motion_detected` mỗi 30 giây. Nếu không có motion đủ điều kiện và đã qua khoảng 60 giây từ lần gửi trước, nó gửi `heartbeat`. Khi cả hai cùng đến hạn, motion được ưu tiên.
5. Payload gửi lên chỉ gồm event ID, camera ID, type, timestamp, duration và `plate:null`. Frame/video không được đưa vào payload hay lưu trong backend. Đây không phải bộ phát hiện người, xe hay trộm.
6. Lịch camera tùy chọn được giữ trong bộ nhớ trang, kiểm tra mỗi 10 giây và chỉ chạy khi trang Home hiện ra trong khung giờ chọn. Đóng trang hoặc tải lại sẽ không giữ một lịch nền độc lập.
7. Nếu POST thất bại, UI báo lỗi. Timer vẫn có thể tiếp tục thử các event sau; event thất bại không được browser lưu thành hàng đợi bền. Khi POST thành công, UI bắt đầu theo dõi event ID hiện tại.

**Vì sao thiết kế vậy:** Xử lý frame ngay trong browser giúp demo gửi event metadata mà không cần pipeline video. Đổi lại, kết quả motion rất thô và phụ thuộc quyền camera, tab đang mở, ánh sáng và trình duyệt. Không thể gọi đó là AI vision hay giám sát đáng tin cậy.

**Nói với nhà tuyển dụng:** “Nguồn dữ liệu của demo là simulator hoặc camera điện thoại trong browser. Camera chỉ so sánh frame cục bộ để phát event motion/heartbeat; backend không nhận video. Em tách việc tạo event khỏi xử lý event, nên cùng một pipeline Kafka/worker có thể nhận event từ các nguồn phù hợp với contract, nhưng nguồn camera hiện tại chỉ là demo.”

**Đọc code:** [`wwwroot/app.js`](../wwwroot/app.js) (`home-sim-form`, `startPhoneCamera`, `checkPhoneSchedule`, `trackJourney`), [`HomeSecurity.cs`](../HomeSecurity.cs) (`HomeEvent`).

## Luồng 3 — API và Gateway nhận event, lưu outbox

**Câu hỏi:** `202 queued_locally` thực sự đảm bảo điều gì? [Sơ đồ nhận event](architecture.md#2-event-acceptance-and-outbox-publication).

1. Browser gửi `POST /api/gateway/events` cùng bearer token. Middleware luồng 1 chạy trước; endpoint chỉ cho role `owner`/`member`, `viewer` nhận `403`.
2. API proxy tạo bản sao event với `TenantId` **ghi đè từ token** rồi forward sang Gateway `/events`. Tenant trong body do client đưa lên không quyết định nơi event được lưu.
3. Gateway kiểm tra các trường event, loại sự kiện, camera thuộc tập `front`/`gate`/`back`, và timestamp không lệch quá một ngày. Không hợp lệ thì `400`.
4. Gateway insert một row vào `gateway_outbox` PostgreSQL, trạng thái `pending`, unique theo `(tenant_id, event_id)`. PostgreSQL commit xong gateway mới trả `202 queued_locally`.
5. Nếu cùng tenant/event ID đã có payload giống hệt bản serialize, gateway trả `200 already_queued`. Nếu cùng ID nhưng payload khác, trả `409 conflict`. Cơ chế này chống gửi lại cùng event ID ở cửa nhận.
6. Nếu PostgreSQL không ghi được, gateway không thể xác nhận đã nhận event. Nếu API không gọi được gateway hoặc timeout, API trả `503`; client phải kiểm tra trạng thái bằng event ID trước khi quyết định gửi lại.
7. `GET /api/gateway/events/{eventId}` đọc trạng thái outbox theo tenant. `pending` nghĩa là còn chờ gửi; `published` nghĩa là Kafka đã ACK và gateway đã cập nhật row. Không trạng thái nào ở đây chứng minh worker xử lý xong.
8. Trạng thái tổng hợp dùng `gateway_outbox_stats` theo tenant/camera. Enqueue và publish cập nhật bộ đếm trong cùng transaction với outbox, nên dashboard không phải đếm toàn bộ lịch sử event mỗi lần poll.

**Vì sao thiết kế vậy:** Nếu gửi Kafka trước rồi mới lưu DB, gateway có thể mất dấu event khi broker không sẵn sàng. Outbox cho phép nhận và lưu event trong PostgreSQL trước, rồi worker nền thử gửi sau. Đổi lại, PostgreSQL phải hoạt động để nhận event. Operator có thể preview và xóa theo batch các payload đã publish bằng `scripts/retain_gateway_outbox.sql`; hiện không có retention tự động.

**Ranh giới bảo mật cần nói thật:** Gateway trực tiếp yêu cầu bearer token service-to-service riêng, không chấp nhận phiên người dùng hay tenant do browser tự khai. API proxy xác thực user, kiểm tra role/quota, rồi gắn tenant từ session trước khi gọi gateway. Token nội bộ có quyền trên toàn gateway; giữ nó trong secret store và chỉ cho API/gateway truy cập.

**Nói với nhà tuyển dụng:** “API xác thực rồi gắn tenant từ token. Gateway validate event và commit vào PostgreSQL outbox trước khi trả 202. Vì vậy 202 chỉ là xác nhận lưu cục bộ, không phải Kafka hay worker đã xong. Khóa tenant cộng event ID giúp xử lý retry ở cửa nhận.”

**Đọc code:** [`Gateway.cs`](../Gateway.cs) (`MapGatewayProxy`, `GatewayStore.Enqueue`, `EventStatus`), [`HomeSecurity.cs`](../HomeSecurity.cs) (`Valid`).

## Luồng 4 — Outbox publisher gửi Kafka và xử lý mất kết nối

**Câu hỏi:** Nếu Kafka tắt sau khi gateway đã trả 202 thì event ra sao? [Sơ đồ publication](architecture.md#2-event-acceptance-and-outbox-publication).

1. Một `GatewayPublisher` nền lặp qua outbox. Nó chọn row `pending` cũ nhất của tenant **không bị pause**; không có row thì đợi 1 giây.
2. Publisher deserialize payload đã lưu, gắn lại tenant từ row, rồi gửi lên topic `home-events`. Kafka message key là `tenantId:cameraId`; các event cùng key đi cùng partition theo cách Kafka partitioner quyết định. Producer bật `Acks.All` và idempotence.
3. Nếu Kafka chưa kết nối hoặc publish lỗi, publisher ghi lỗi, đợi 2 giây rồi thử lại. Row vẫn `pending`; gateway không mất dữ liệu chỉ vì broker tạm ngừng.
4. Khi Kafka trả ACK, gateway cập nhật outbox row thành `published` và thời điểm publish. UI có thể nhìn thấy `pending` giảm và `published` tăng.
5. Có một **khoảng hở** giữa Kafka ACK và PostgreSQL update. Nếu process chết ở đây, Kafka có thể đã nhận event nhưng row vẫn `pending`; lần chạy sau sẽ gửi lại. Vì vậy đây là at-least-once, không phải exactly-once xuyên PostgreSQL/Kafka.
6. UI “Mô phỏng mất kết nối” thực chất đặt cờ `paused` theo tenant trong bảng `gateway_settings`, để publisher bỏ qua row của tenant đó. Nó không ngắt mạng hay tắt Kafka. Bật lại thì row pending tiếp tục được chọn.
7. Nhiều gateway publisher claim row bằng `FOR UPDATE SKIP LOCKED` trong transaction PostgreSQL. Mỗi tenant/camera chỉ claim event pending cũ nhất, nên publisher khác có thể xử lý camera khác song song mà không đảo thứ tự trong cùng camera. Transaction giữ row lock đến sau Kafka ACK và cập nhật `published`; crash sau ACK vẫn có thể redeliver.

**Vì sao thiết kế vậy:** Tách nhận event khỏi publish làm lỗi Kafka không kéo theo việc từ chối mọi event đã lưu. Nhưng người dùng cần nhìn được backlog, và consumer phải idempotent vì redelivery là một phần của thiết kế.

**Nói với nhà tuyển dụng:** “Các gateway replica claim event bằng PostgreSQL row lock với `SKIP LOCKED`, song song giữa camera nhưng giữ thứ tự event theo tenant/camera. Mỗi publisher gửi Kafka rồi mới cập nhật outbox. Nếu Kafka ACK rồi process chết trước DB commit, event có thể được gửi lại; worker dùng event ID để chống tác dụng phụ lặp. Đây là at-least-once, chưa phải exactly-once hoặc HA đa vùng.”

**Đọc code:** [`Gateway.cs`](../Gateway.cs) (`GatewayPublisher.ExecuteAsync`, `GatewayStore.PublishNextAsync`, `Enqueue`, `SetPaused`).

## Luồng 5 — Kafka worker kiểm tra, áp quy tắc và commit offset

**Câu hỏi:** Khi nào event thật sự được xem là “đã xử lý”? [Sơ đồ worker](architecture.md#3-consume-validate-apply-rules-and-commit).

1. `HomeWorker` đọc topic `home-events` bằng consumer group `homesentinel-home-workers`; auto commit offset được tắt.
2. Worker deserialize JSON, kiểm tra trường bằng `HomeSecurity.Valid`, rồi kiểm tra camera có tồn tại trong tenant hay không. JSON/event/camera không hợp lệ được gửi nguyên payload sang `home-events-dead-letter`; **chỉ sau khi gửi DLQ thành công** mới commit offset.
3. Với event hợp lệ, worker mở transaction PostgreSQL và insert `(tenant_id, event_id)` vào `tenant_processed_events` với trạng thái tạm `processing`. Nếu khóa đã tồn tại, nó commit no-op; không ghi thêm incident hay alert, rồi commit Kafka offset.
4. Với event mới, cùng transaction ghi `tenant_home_events`, cập nhật `last_seen` của camera, và nếu type là `vehicle_detected_synthetic` thì tạo row enrichment `pending`.
5. Worker đọc rule của đúng tenant. `person_near_vehicle` cần rule bật, thời gian trong khung giờ Việt Nam và `durationSeconds` đạt ngưỡng. `unknown_vehicle`, `vehicle_departed`, `motion_detected` có cờ bật riêng; heartbeat và synthetic detection tự thân không tạo alert theo `HomeRules.ShouldAlert`.
6. Nếu rule khớp, worker insert alert. Unique `(tenant_id, camera_id, kind, bucket)` gom alert cùng loại/camera trong bucket thời gian event dài 5 phút. Hai event đi qua ranh giới bucket có thể tạo hai alert.
7. Worker đổi trạng thái ledger sang `processed` rồi **commit transaction**. Sau đó mới commit Kafka offset. Lúc này `GET /api/events/{id}` có thể trả `processed` cho tenant đó.
8. Nếu DB/process lỗi trước commit, transaction không hoàn tất; worker log, đợi 2 giây, resubscribe và không commit offset để Kafka có thể giao lại. Nếu DB đã commit nhưng offset chưa commit, event được giao lại; ledger ở bước 3 chặn ghi trùng. Tương tự, DLQ publish thành công nhưng offset commit thất bại có thể làm payload xuất hiện lại trên DLQ.
9. Ngoài event chính, worker khoảng 30 giây kiểm tra camera `last_seen` quá 5 phút và tạo offline alert nếu rule tenant bật. Heartbeat chỉ chứng tỏ app có event gần đây; nó không chứng minh video stream đang chạy.

**Vì sao thiết kế vậy:** Transaction gom ledger, event, alert và job enrichment vào một điểm commit. Offset commit đứng sau DB commit để tránh Kafka đánh dấu “đọc xong” khi dữ liệu chưa được lưu. Đây là **idempotent database effects trong cơ chế at-least-once**, không phải exactly-once toàn hệ thống.

**Nói với nhà tuyển dụng:** “Consumer tắt auto commit. Event hợp lệ được ghi ledger, history, alert và job enrichment trong một PostgreSQL transaction; commit DB xong mới commit Kafka offset. Nếu message lặp lại, unique tenant/event ID khiến lần sau no-op. Message không hợp lệ đi DLQ và chỉ commit offset sau khi DLQ publish thành công.”

**Đọc code:** [`HomeSecurity.cs`](../HomeSecurity.cs) (`HomeWorker.ExecuteAsync`, `HomeSecurity.Process`, `CheckOffline`), [`HomeRules.cs`](../HomeRules.cs) (`ShouldAlert`).

## Luồng 6 — Enrichment xe giả lập, retry và cache

**Câu hỏi:** Tại sao việc xử lý xe chạy sau event chính, và cache có vai trò gì? [Sơ đồ enrichment](architecture.md#4-synthetic-vehicle-enrichment-retries-and-reads).

1. Chỉ event type `vehicle_detected_synthetic` mới sinh row `vehicle_enrichments` `pending` trong transaction của luồng 5. API/event chính đã `processed` trước khi kết quả enrichment sẵn sàng.
2. `VehicleEnrichmentWorker` quét row `pending` đã đến `next_attempt_at`. Query `FOR UPDATE SKIP LOCKED LIMIT 1` claim một row trong transaction, tránh các worker enrichment cùng claim một job đang khóa.
3. Provider hiện tại là `SyntheticVehicleEnricher`: băm event ID để tạo nhãn cố định `simulated-car` hoặc `simulated-truck`, provider `synthetic-v1`. Nó không đọc ảnh, biển số hoặc gọi AI bên ngoài.
4. Worker chờ provider tối đa 5 giây và kiểm tra kết quả có đủ trường/độ dài hợp lệ. Thành công thì ghi class, provider, `completed_at`, trạng thái `completed`, commit DB, rồi xóa key cache Redis nếu có.
5. Timeout, exception hoặc kết quả sai làm `attempts` tăng. Lần lỗi 1/2 giữ `pending` và hẹn lại sau 1/2 giây; lần 3 đổi `failed`. Owner/member có thể `POST /api/vehicles/events/{id}/retry` để reset failed job về pending; viewer không thể.
6. `GET /api/vehicles/events/{id}` lấy tenant từ token. API thử Redis trước; chỉ một kết quả `completed` hợp lệ mới được trả từ cache. Miss hoặc Redis lỗi thì đọc PostgreSQL theo `(tenant_id, event_id)`.
7. Kết quả `completed` đọc từ DB có thể được đưa vào Redis trong 60 giây, tối đa 256 entry chưa hết hạn. `pending`, `failed` và không có row **không được cache**; không có row trả `404`.
8. Redis cache lỗi vẫn có thể đọc kết quả từ PostgreSQL **nếu request đã vượt qua auth/quota middleware**. Nếu Redis lỗi ngay ở kiểm tra phiên hoặc quota, protected API sẽ trả `503` trước khi tới result route.

**Vì sao thiết kế vậy:** Enrichment là công việc phụ có thể chậm/lỗi mà không làm transaction nhận event chờ provider. PostgreSQL giữ job và kết quả bền; Redis chỉ giảm đọc lặp cho kết quả hoàn tất, không làm nguồn sự thật. `SKIP LOCKED` giúp nhiều worker xử lý các job khác nhau, nhưng provider giả lập hiện chưa chứng minh hiệu năng của dịch vụ AI thật.

**Nói với nhà tuyển dụng:** “Sau khi event chính commit, một worker khác claim job enrichment bằng `SKIP LOCKED`. Provider giả lập có timeout và tối đa ba lần thử; thành công lưu kết quả, thất bại có trạng thái để người có quyền retry. Read API cache kết quả completed 60 giây trong Redis, còn pending/failed luôn hỏi PostgreSQL. Đây là khung xử lý bất đồng bộ, chưa phải AI inference thật.”

**Đọc code:** [`VehicleEnrichment.cs`](../VehicleEnrichment.cs) (`ProcessNext`, `Get`, `RetryFailed`, `SyntheticVehicleEnricher`), [`HomeSecurity.cs`](../HomeSecurity.cs) (`Process`).

## Luồng 7 — Dashboard đọc trạng thái và giải thích ba mốc xác nhận

**Câu hỏi:** Người dùng biết event đang ở đâu trong pipeline bằng cách nào? [Sơ đồ hành trình tổng thể](architecture.md#end-to-end-event-journey-summary).

1. Sau khi POST thành công, browser giữ `eventId` mới nhất trong session của tab và gọi `refreshJourney`. Dashboard Home còn poll dữ liệu khi tab/màn hình Home hiện ra, khoảng mỗi 5 giây; nó cũng refresh khi trở lại trang hoặc có mạng lại.
2. Browser gọi **hai** endpoint độc lập: `/api/gateway/events/{id}` để xem `pending/published` của outbox, và `/api/events/{id}` để xem row `tenant_processed_events`. Cả hai đi qua auth/quota và truy vấn theo tenant của token.
3. Nếu gateway trả `pending`, UI nói event đã lưu cục bộ và còn chờ đồng bộ. Nếu gateway `published` nhưng worker status chưa `processed`, UI nói Kafka đã nhận và đang chờ worker.
4. Worker status `processed` nghĩa là transaction lưu event/alert đã commit. Nó **không** đồng nghĩa enrichment xe đã xong. Với synthetic event, UI gọi thêm `/api/vehicles/events/{id}` để hiển thị `pending`, `failed` hoặc `completed`.
5. `/api/events/{id}` trả `404` trước khi có ledger; event không hợp lệ bị đưa DLQ cũng không tạo ledger xử lý bình thường. `404` còn có thể nghĩa event không thuộc tenant hoặc không tồn tại, nên UI không tự suy ra worker lỗi. Nếu không tải được trạng thái, UI hiển thị “Chưa xác nhận”.
6. Dashboard đọc incident/alert từ `/api/home` và `/api/home/incidents`. Nhấn “Đã kiểm tra” hoặc “Báo nhầm” cập nhật trạng thái alert qua route dành cho owner/member. Browser notification chỉ phụ thuộc polling khi view hiển thị, không phải web push nền.

| Mốc | Nói chính xác | Chưa thể kết luận |
| --- | --- | --- |
| Gateway `pending` / HTTP `202 queued_locally` | PostgreSQL outbox đã giữ event. | Kafka đã nhận. |
| Gateway `published` | Kafka ACK rồi gateway cập nhật outbox. | Worker đã lưu event. |
| Worker `processed` | PostgreSQL transaction của event chính đã commit. | Enrichment xe đã hoàn tất. |
| Enrichment `completed` | PostgreSQL có nhãn xe **giả lập**. | AI đã nhận diện xe thật. |

**Nói với nhà tuyển dụng:** “Em hiển thị riêng ba mốc: gateway đã lưu, Kafka đã nhận, worker đã xử lý. UI không coi Kafka ACK là thành công cuối. Với event xe còn một trạng thái enrichment riêng. Các status API đều dùng tenant từ token nên household khác không đọc được hành trình này.”

**Đọc code:** [`wwwroot/app.js`](../wwwroot/app.js) (`trackJourney`, `refreshJourney`, `refreshGateway`, `refreshHome`), [`Gateway.cs`](../Gateway.cs) (`EventStatus`), [`Program.cs`](../Program.cs) (`/api/events/{id}`).

## Cách tập trình bày

1. Học theo thứ tự 1 → 7, mỗi lần một luồng. Tự vẽ lại **một** luồng không nhìn sơ đồ và nói rõ input, điểm commit, output.
2. Với mỗi luồng, tự trả lời: “Nếu dependency này chết ngay ở bước này, event còn ở đâu?” và “Nếu cùng event đến hai lần thì sao?”
3. Demo bằng dữ liệu giả lập: đăng nhập, bật pause publisher, tạo event, thấy `pending`, bỏ pause, thấy `published`, chờ `processed`. Nếu thử xe, đợi thêm `completed`. Pause chỉ là cờ ứng dụng, không phải sự cố Kafka thật.
4. Khi nói về độ tin cậy, dùng đúng phạm vi: outbox + Kafka + ledger cho at-least-once/idempotent effects; Compose một broker, một DB, một gateway không chứng minh high availability. [Bản thiết kế quy mô lớn](system-design-100m.md) là đề xuất riêng, chưa triển khai trong demo.
