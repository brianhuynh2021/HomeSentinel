# Ôn phỏng vấn system design cùng HomeSentinel

Dùng hệ thống ở commit `f3ee67b` làm nền: [kiến trúc](architecture.md), [giải thích từng luồng](architecture-walkthrough-vi.md), và [đề xuất quy mô lớn](system-design-100m.md). Các số liệu thiết kế trong câu hỏi là giả định; không nói đây là năng lực đã đo của hệ thống. Nói rõ hành vi hiện có trước khi đề xuất cải tiến. Không gửi dữ liệu thật hay thông tin nhạy cảm trong buổi ôn tập.

## Cách luyện

Nhờ ChatGPT hỏi từng câu, chờ bạn trả lời, sau đó phản biện theo correctness, trade-off, failure, vận hành và dẫn file code. Không công bố đáp án trước. Sau mỗi câu, tóm tắt điểm mạnh, điểm thiếu và một câu hỏi tiếp nối. Khi cần, yêu cầu dẫn đường dẫn và dòng code; chỉ suy luận từ code khi có bằng chứng.

## A. Tổng quan và yêu cầu

1. **Giới thiệu HomeSentinel trong 90 giây.** Ba luồng event demo, browser guard và Mac guard khác nhau thế nào? Phần nào thực sự chạy qua Kafka? Gợi ý: `docs/architecture.md`, `Gateway.cs`, `GuardCamera.cs`, `mac-guard/GuardMail.swift`.
2. **Phân biệt requirement hiện tại với yêu cầu sản phẩm tìm điện thoại.** Chức năng nào có thật, chức năng nào chưa có? PWA, native app, quyền camera và vị trí ảnh hưởng thế nào? Gợi ý: `Program.cs`, `wwwroot/guard.js`.
3. **Thiết kế cho 1.000 camera.** Hỏi những thông số nào trước khi chọn kiến trúc? Ước tính băng thông nếu mỗi camera 2 Mb/s; phân biệt đó với năng lực đã kiểm thử. Gợi ý: `docs/engineering-workflow.md`, `docs/system-design-100m.md`.
4. **Vì sao tách API, gateway và worker?** Những ranh giới này chạy như thế nào trong Compose? Sự đánh đổi khi chúng dùng chung image và chỉ có một gateway? Gợi ý: `Program.cs`, `compose.yaml`, `Gateway.cs`.

## B. Event, Kafka và độ tin cậy

5. **Theo dõi một event từ khi gửi đến lúc xử lý xong.** HTTP 202, `published` và `processed` lần lượt chứng minh gì? Gợi ý: `Gateway.cs`, `HomeSecurity.cs`, `docs/architecture.md`.
6. **Vì sao dùng transactional outbox?** Nếu PostgreSQL, Kafka hoặc gateway không khả dụng thì event nào được nhận, event nào còn chờ? Gợi ý: `Gateway.cs`.
7. **Gateway chết sau Kafka ACK nhưng trước khi cập nhật outbox.** Điều gì xảy ra khi khởi động lại? Vì sao worker không ghi trùng? Gợi ý: `Gateway.cs`, `HomeSecurity.cs`.
8. **At-least-once và exactly-once khác nhau ra sao trong hệ thống này?** Nêu ranh giới thực sự được chống trùng và những gì chưa được bảo đảm. Gợi ý: `HomeSecurity.cs`, `docs/architecture.md`.
9. **Tại sao worker commit offset sau transaction?** So sánh với commit trước; xử lý message sai và lỗi DLQ như thế nào? Gợi ý: `HomeSecurity.cs`.
10. **Thứ tự event theo camera được bảo đảm đến đâu?** Kafka key, partition và nhiều worker ảnh hưởng thế nào? Những chỗ nào chưa thể kết luận? Gợi ý: `Gateway.cs`, `Program.cs`.
11. **Kafka down 4 giờ trong khi sự kiện tiếp tục đến.** Ước tính backlog theo tốc độ giả định, điểm nghẽn PostgreSQL, phục hồi và giới hạn retention hiện tại. Gợi ý: `Gateway.cs`, `docs/architecture.md`.
12. **Có nên chạy nhiều gateway publisher?** Phân tích cơ chế hiện tại, duplicate, và thiết kế claim/lease nếu cần mở rộng. Gợi ý: `Gateway.cs`, `docs/system-design-100m.md`.
13. **Thiết kế retry và dead-letter cho enrichment xe.** Trạng thái pending/failed/completed, thời điểm retry và ai có quyền retry? Gợi ý: `VehicleEnrichment.cs`.

## C. Data, cache và bảo mật

14. **Tenant isolation được thực hiện ở đâu?** Nếu client gửi tenant khác, API/gateway và SQL xử lý thế nào? Direct gateway khác gì API? Gợi ý: `Program.cs`, `Gateway.cs`, `Identity.cs`.
15. **Một token đã ký bị thu hồi hoặc đổi role.** Hệ thống phát hiện thế nào và ảnh hưởng của cache 5 giây là gì? Gợi ý: `Identity.cs`, `Quota.cs`.
16. **Redis ngừng hoạt động.** Phân biệt auth/quota fail-closed với cache enrichment fallback. Tác động với người dùng là gì? Gợi ý: `Program.cs`, `Quota.cs`, `VehicleEnrichment.cs`.
17. **Vì sao phân biệt email người nhận trên web và Mac?** Ai có quyền sửa, dữ liệu và App Password được lưu ở đâu? Gợi ý: `GuardCamera.cs`, `mac-guard/GuardMail.swift`.
18. **Nếu thiết kế lưu ảnh và vị trí trên cloud,** đề xuất xác thực thiết bị, phân quyền, mã hóa, giới hạn truy cập, thời gian lưu và xóa. Đánh dấu đây là đề xuất, chưa được triển khai.
19. **JPEG được gửi đến API an toàn đến đâu?** Kích thước, xác thực, rate limit, nội dung hợp lệ và rủi ro còn lại là gì? Gợi ý: `GuardCamera.cs`.

## D. Camera, UI và thông báo

20. **So sánh camera demo và browser guard.** Dữ liệu nào rời thiết bị? Khi nào camera ngừng? Ảnh có trong event history không? Gợi ý: `wwwroot/app.js`, `wwwroot/guard.js`, `GuardCamera.cs`.
21. **Một người vào khung hình, đứng yên rồi tiến gần.** Mô tả cách browser guard quyết định gửi ảnh; việc sample, so sánh pixel và tốc độ mô hình có giới hạn gì? Gợi ý: `wwwroot/guard.js`.
22. **App Mac phát hiện chuyển động cửa sổ thế nào?** Tại sao cây và ánh sáng có thể gây báo nhầm? Điều gì xảy ra nếu camera ngắt? Gợi ý: `mac-guard/GuardZone.swift`, `mac-guard/HomeSentinelGuard.swift`.
23. **Email đã gửi nghĩa là người nhận đã đọc chưa?** Phân biệt SMTP acceptance, delivery và failure; đề xuất retry/idempotency mà không khẳng định đã có. Gợi ý: `GuardCamera.cs`, `mac-guard/GuardMail.swift`.
24. **Thiết kế thử nghiệm trên máy thực tế** để đánh giá camera khóa màn hình, ánh sáng, chuyển động, gửi email và các lỗi, tránh dùng dữ liệu riêng. Chỉ ra phần chưa được đo.

## E. Quan sát, mở rộng và thảo luận

25. **SLO cho event ingestion nên đo những mốc nào?** Phân biệt chấp nhận, Kafka ACK, xử lý xong và email đến inbox. Gợi ý: `docs/architecture.md`, `Observability.cs`.
26. **Nếu p95 xấu đi sau tối ưu batching,** bạn sẽ phân tích và đo lại ra sao? Gợi ý: `docs/benchmark-local.md`.
27. **Scale API và worker có giải quyết single point of failure không?** Phân tích Kafka, PostgreSQL, Redis, gateway và chưa kiểm chứng Kubernetes. Gợi ý: `compose.scale.yaml`, `deploy/kubernetes/README.md`.
28. **Phân tích PWA tìm điện thoại thất lạc:** khi tab bị đóng, máy khóa, mất mạng hoặc hết pin, cần phân biệt điều gì giữa phiên bản hiện tại, ý tưởng và tính năng hệ điều hành? Gợi ý: `docs/architecture.md`, `Program.cs`.
29. **Kể một sự cố sau khi thay đổi do AI tạo.** Bạn dùng graph, diff, test và Git như thế nào để tìm tác động, xác minh và rollback? Gợi ý: `AGENTS.md`, `docs/engineering-workflow.md`.
30. **Nếu chỉ có một tuần để nâng độ tin cậy,** chọn ba thay đổi nào, đo thành công bằng gì, và chấp nhận trade-off nào? Nói rõ đây là đề xuất.
