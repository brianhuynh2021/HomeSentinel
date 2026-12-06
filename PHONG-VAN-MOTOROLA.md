# Motorola R62212 · Giáo trình System Design 14 ngày (1/3)

[Thực hành ngày 1–9 trên HomeSentinel](docs/thuc-hanh-9-nguyen-tac.md)

Research chốt được gì? JD R62212 ghi rõ team Vehicle Manager Cloud ở TP.HCM làm ingest tốc độ cao, xử lý sự kiện, scale ngang và tích hợp AI. Họ ưu tiên C#/.NET; SQL, messaging, Docker/Kubernetes và tiếng Anh đều đáng ôn. Tài liệu VehicleManager xác nhận người dùng có Search, Dashboard, live Alerts và Assist. Đó là bằng chứng về công việc và sản phẩm, không phải sơ đồ nội bộ. Glassdoor Edinburgh có ứng viên nói bị hỏi sâu vào công việc hiện tại; Jointaro TP.HCM là trải nghiệm AI camera/embedded, không phải vòng này. Chưa xác minh được bộ câu hỏi thật của R62212. Mình dùng 90 phút theo thông tin bạn có, không dành 14 ngày cho Codility.

## Day 1 · API nhận dữ liệu, ACK, Kafka, chống trùng
Camera → API → lưu bền vững → trả 202; consumer → DB + outbox → commit offset
Hỏi: Consumer chết sau khi ghi DB nhưng trước commit thì sao? Chốt: Đọc lại, giữ cùng event ID để DB chống trùng, giữ alert ID để bên nhận chống trùng khi gửi lại. 202 chỉ là xác nhận nhận theo hợp đồng API, không phải đã xử lý xong. Đọc thêm: Kafka, Transactional Outbox.

## Day 2 · Phân quyền dữ liệu và thu hồi quyền
Quản trị viên thu hồi → cập nhật quyền → kiểm tra trước khi gửi/mở chi tiết
Hỏi: Cảnh báo đã nằm trong outbox khi người nhận mất quyền? Chốt: Đừng dùng quyền cũ trong cache để cho phép gửi. Kiểm tra quyền hiện hành, giới hạn quyền theo đơn vị và audit. Phân biệt yêu cầu đã gửi ra ngoài với dữ liệu còn trong tầm kiểm soát; kiểm tra trước gửi không tự loại hết đua đồng thời. Bulletin về lỗi chia sẻ Hot List.

## Day 3 · Cutover và rollback khi vẫn có người dùng
Luồng cũ gửi thật → luồng mới chạy đối chiếu → bàn giao quyền gửi → theo dõi
Hỏi: Chuyển giữa hai consumer mà không gửi hai lần? Chốt: Giữ định dạng tương thích và nguồn để đọc lại, đặt mốc theo partition, chỉ cho một bên quyền gửi ở mỗi mốc. Rollback phải tính bản ghi bên mới đã tạo và những lần gửi chưa rõ kết quả, không chỉ quay về image cũ.

## Day 4 · Camera reconnect, backfill và hot partition
Camera mất mạng → lưu cục bộ → gửi lại có giới hạn → Kafka → worker
Hỏi: Cụm còn dư công suất mà cảnh báo mới vẫn trễ? Chốt: Một partition có thể nhận 1.250/s nhưng xử lý 500/s, nên backlog tăng 750/s dù toàn cụm còn dư. Chia khóa theo camera nếu chỉ cần thứ tự từng camera; giới hạn gửi bù để giữ chỗ cho luồng mới.

## Day 5 · Search, SQL và phân trang
Browser → API kiểm tra quyền → DB lọc bằng index → trả cursor
Hỏi: Tìm đúng biển số và tìm một phần có dùng cùng index không? Chốt: Tìm đúng có thể dùng index ghép tenant + plate + time + id; tìm chuỗi con cân nhắc trigram và chặn khoảng thời gian quá rộng. Khóa phân trang cần thứ tự ổn định; nếu hứa trả đúng ảnh chụp dữ liệu tại một thời điểm thì chỉ có cursor chưa đủ. Đo cả độ trễ ghi khi search tăng tải. PostgreSQL: index ghép · Trigram.

# Motorola R62212 · Day 6–10 (2/3): từ thiết kế sang vận hành

## Day 6 · Redis chết, hệ thống giảm chức năng có kiểm soát
Dashboard → Redis lỗi → snapshot còn hợp lệ / refresh có giới hạn / báo tạm unavailable
Hỏi: Dashboard có 600 request/s, SQL chỉ dư 150 read/s, có fallback hết không? Chốt: Không. Nếu mỗi request là một query, tối đa lý thuyết là 25%, thực tế phải chừa dư địa. Dùng giới hạn tổng, không cấp 150 cho từng API instance; gộp các lượt refresh giống nhau. Hiện giờ dữ liệu hoặc báo không tải được, không hiện số 0 giả. Đo riêng đường cảnh báo. AWS: xử lý khi cache lỗi.

## Day 7 · Retention, xóa dữ liệu và phục hồi
Chính sách hiện hành → ingest/query → DB, object storage và search index → audit
Hỏi: Đổi retention từ 90 xuống 30 ngày, rồi restore backup có bản ghi 40 ngày, làm gì? Chốt: Restore cách ly, áp dụng lại chính sách hiện hành và các lệnh xóa trước khi mở truy cập. Camera gửi dữ liệu cũ và index rebuild cũng phải tuân cùng quy tắc. Nêu rõ đâu là dữ liệu không còn được phục vụ, đâu là dữ liệu chờ hết vòng đời backup; không hứa xóa tức thì mọi bản sao.

## Day 8 · AI enrichment không làm nghẽn backend
Lưu detection gốc → phát việc enrichment → gọi model có timeout → lưu thuộc tính + version
Hỏi: Người dùng tìm “xe van màu trắng” nhưng model timeout? Chốt: Không chặn lưu detection gốc. Dùng hàng đợi riêng, giới hạn retry và cho tìm bằng bộ lọc có sẵn. UI phân biệt “chưa có thuộc tính AI” với “không có kết quả”; AI không quyết định người dùng được xem dữ liệu nào. VehicleManager Assist.

## Day 9 · Kubernetes, CI/CD và độ tin cậy
Build/test → canary → đo ingest, DB và tuổi cảnh báo → tăng tải hoặc rollback
Hỏi: Pod đều xanh nhưng cảnh báo đến muộn thì kiểm gì trước? Chốt: Health check không chứng minh trải nghiệm người dùng. Đo thời gian từ sự kiện hợp lệ đi vào đến cảnh báo xuất hiện; tách nguồn nghẽn ở Kafka, DB hay outbox. Readiness quyết định pod nhận traffic, không thay thế phép đo end-to-end. Test tối thiểu: retry trùng, chết trước commit, schema cũ/mới và rollback. Kubernetes Deployments · Google SRE: cảnh báo theo SLO.

## Day 10 · Nói tiếng Anh và bảo vệ thiết kế
Người dùng cần gì → mình chọn gì → vì sao → kiểm chứng thế nào
Hỏi: “Why did you put a queue here, and when would you remove it?” Chốt: Giải thích ai cần phản hồi ngay, việc nào có thể làm sau, đổi lại phải chịu delay và khả năng đọc lại. Tập ba đoạn ngắn: mở đề, báo sự cố 45 giây, kể một query Python/PostgreSQL ở LHV hoặc phần Kafka chính bạn phụ trách ở Bstar. Không nhớ con số thì nói cách đo, không bịa. Khi JD ưu tiên .NET, trình bày các ranh giới API, transaction và worker áp dụng được sang .NET; đừng nhận đã làm production .NET/Kubernetes nếu chưa làm.

# Motorola R62212 · Day 11–14 (3/3): thi thử và sửa điểm yếu

## Day 11 · Mock 1, 90 phút, không AI.

Đề: Design a cloud service that ingests detections from cameras and shows authorized live alerts. Tự hỏi quy mô, độ trễ và camera offline; vẽ hai client là camera và browser. Interviewer đổi đề giữa chừng: camera reconnect hàng loạt, rồi worker chết sau khi ghi DB. Bài đạt nếu bạn giải thích được chính xác ACK lúc nào, đọc lại từ đâu, chống trùng ở đâu và đo cảnh báo đến trễ bằng gì.

## Day 12 · Chữa Mock 1 bằng thực nghiệm nhỏ.

Tự tạo dữ liệu giả và chạy 3 ca: gửi trùng cùng event_id, dừng consumer ngay sau khi ghi DB, rồi thu hồi quyền khi cảnh báo còn chờ. Hỏi: Làm sao biết sửa đúng, không chỉ thấy log “OK”? Chốt: Kiểm tra một bản ghi nghiệp vụ, không có cảnh báo hiển thị trùng, không gửi sai quyền. Có thể làm bằng Python + PostgreSQL bạn quen; bài này kiểm tra hành vi, không phải thi dựng cả cụm Kafka.

## Day 13 · Mock 2, 90 phút, không AI.

Đề: Design a searchable detection history that stays useful when cache or AI is unavailable. Interviewer đổi đề: người dùng tìm biển số trên khoảng thời gian rộng, Redis sập khi tải cao, rồi dữ liệu đến muộn sau khi phân trang. Bài đạt nếu bạn biết khi nào phải trả dữ liệu cũ có nhãn, khi nào phải từ chối bớt tải, và chứng minh ingest/cảnh báo không bị kéo sập theo search.

## Day 14 · Tổng duyệt, không nhồi công nghệ mới.

Vẽ lại flow từ trang trắng trong 5 phút; trả lời bằng tiếng Anh: “What breaks first if load doubles? How would you know? What would you change first?” Chuẩn bị hai câu chuyện thật: LHV một lần chỉnh truy vấn bạn trực tiếp làm và cách kiểm chứng; Bstar một phần producer/consumer bạn trực tiếp phụ trách, retry và offset được xử lý ra sao. Nếu Mock 2 còn vấp hai điểm chính, làm lại đúng hai đoạn đó.

Khung 90 phút để tập: 0–10 hỏi người dùng cần gì → 10–20 chốt số liệu giả định → 20–35 vẽ luồng từ client → 35–50 API và dữ liệu → 50–65 lỗi, retry, tải tăng → 65–80 đo, test, rollout → 80–90 chốt trade-off bằng tiếng Anh.

Nếu thiếu thời gian, mình chọn Day 1, 4, 5, 6 và hai mock. Mỗi ngày giữ một tờ ghi: client chờ gì → chỗ nào có thể hỏng → mình đo gì. Đủ sẵn sàng là khi bạn tự trả lời được hai đề khác nhau, không phải khi đọc xong 14 bài.
