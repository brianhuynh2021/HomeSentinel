# Chín nguyên tắc system design trong HomeSentinel

Dùng luồng mà ứng dụng đang phục vụ: một hộ gia đình gửi dữ liệu, theo dõi trạng thái xử lý, đọc nhật ký và xem kết quả bổ sung khi có. Mỗi bài dưới đây bắt đầu bằng hành vi người dùng có thể quan sát. Các lệnh gửi dữ liệu, tạm dừng gateway hoặc thay pod chỉ dành cho stack thử nghiệm riêng.

| Ngày | Quyết định trong repo | Cách kiểm tra |
| --- | --- | --- |
| 1 · Nhận bền và đọc lại | Gateway trả 202 sau khi PostgreSQL lưu bản ghi. Worker ghi dấu đã xử lý cùng dữ liệu nghiệp vụ trước khi commit offset. Cùng mã trong cùng tenant và cùng nội dung có thể gửi lại. | [Journey](../tests/journey_integration.py) giữ gateway ở trạng thái pending, gửi trùng rồi tiếp tục xử lý. [Store tests](../tests/HomeSentinel.Tests/VehicleStoreTests.cs) giao trùng đồng thời và đếm số bản ghi nghiệp vụ. |
| 2 · Quyền tại thời điểm thao tác | API xác định tenant và quyền từ phiên. Nếu yêu cầu ghi của một phiên bị từ chối với 401, giao diện yêu cầu người dùng thao tác lại sau khi đăng nhập. | [Test đăng nhập](../tests/ui_auth_test.js) đếm lần ghi thành công sau đổi phiên. [Test phân quyền](../tests/authz_integration.py) kiểm tra thu hồi membership và đọc chéo hộ gia đình. |
| 3 · Đổi phiên bản và quay lại | Bộ lọc nhật ký là tham số API tùy chọn. UI mới kiểm tra mốc thời gian mà server trả về. Với server cũ, người dùng có thể chuyển về toàn bộ lịch sử. | [Test hai phiên bản](../tests/ui_history_test.js) thực hiện cả hai truy vấn. Dùng biên nhận ở phần bên dưới để kiểm tra dữ liệu qua lần chuyển API. |
| 4 · Khôi phục có giới hạn | Gateway giữ thứ tự hàng chờ theo seq. GATEWAY_PUBLISH_INTERVAL_MS là khoảng nghỉ sau mỗi lần publish thành công của publisher duy nhất, từ 0 đến 60000 ms. Mặc định 0. Khoảng nghỉ áp dụng cả cho dữ liệu mới và dữ liệu tồn. | Đặt biến cho gateway trong Compose, chạy [journey](../tests/journey_integration.py). Script tích năm mục trong lúc tạm ngừng gửi, tiếp tục rồi đo thời gian đến khi đọc được trạng thái processed của cả năm. Tăng khoảng nghỉ bảo vệ downstream nhưng kéo dài thời gian chờ. |
| 5 · Truy vấn đúng phạm vi | Trong **Hoạt động gần đây**, chọn 24 giờ hoặc 7 ngày rồi lọc theo loại. Mốc dưới theo thời điểm xảy ra được giữ nguyên khi bấm **Xem thêm**. SQL lọc theo tenant và dùng cặp thời gian, ID làm cursor. | [HomeStoreTests](../tests/HomeSentinel.Tests/HomeStoreTests.cs) kiểm tra biên thời gian, trang kế tiếp và tenant rỗng. Dữ liệu đến muộn vẫn có thể làm thay đổi kết quả giữa các lần đọc. |
| 6 · Giảm chức năng khi phụ thuộc lỗi | Mỗi tab chỉ chạy một lượt polling tự động cùng lúc. Cache kết quả tùy chọn có thể đọc bù từ PostgreSQL. Nếu Redis không xác minh được phiên hoặc quota, API được bảo vệ trả 503. | [VehicleStoreTests](../tests/HomeSentinel.Tests/VehicleStoreTests.cs) ngắt cache ở tầng đọc. [Quota integration](../tests/quota_integration.py) kiểm tra lỗi ở tầng API trên Compose riêng. Giới hạn polling có hiệu lực trong từng tab. |
| 7 · Vòng đời dữ liệu | Có thể dọn heartbeat cũ theo tenant theo batch, gồm history và biên nhận sau thời hạn đã chọn; event incident và dữ liệu hộ khác được giữ. Gateway bỏ trace context của bản ghi khi đánh dấu đã publish. | [Test retention](../tests/retention.sql) kiểm tra preview, chạy lặp, giới hạn tenant, expiry biên nhận và trace còn cần để gửi. Quy trình phục hồi ở dưới. |
| 8 · Tách việc bổ sung | Worker lưu dữ liệu gốc và việc cần xử lý trong một transaction. Một vòng xử lý riêng chạy provider giả lập với timeout và giới hạn retry. UI hiển thị trạng thái gốc và kết quả bổ sung riêng. | [VehicleStoreTests](../tests/HomeSentinel.Tests/VehicleStoreTests.cs) giữ provider ở trạng thái đang chờ, đọc trạng thái gốc rồi xử lý thêm một yêu cầu độc lập. Các ca timeout và retry kiểm tra đường lỗi. |
| 9 · Kiểm tra qua hành vi người dùng | Probe chạy qua API và đo hai mốc người dùng đọc được, processed và enriched. Có thể đặt ngân sách thời gian cho cả hai qua --budget. | [Kubernetes smoke](../scripts/k8s_smoke.sh) kiểm tra lại biên nhận cũ và gửi yêu cầu mới sau khi thay API pod. CI cũng chạy probe trên Compose. Một mẫu có cả độ trễ polling, chưa đủ để tính p95. |

## Kiểm tra qua lần chuyển API

Trên hai bản API cùng dùng các dịch vụ dữ liệu thử nghiệm, chạy probe qua bản cũ, chuyển HOMESENTINEL_URL sang bản mới rồi chạy lại bằng cùng tệp biên nhận. Để thử rollback, tạo một biên nhận mới bằng bản mới rồi replay qua bản cũ. Dùng cùng tài khoản, tenant và payload trong cửa sổ thời gian mà gateway chấp nhận (một ngày). Probe trả mã lỗi nếu trạng thái không đúng hoặc quá thời gian.

~~~bash
python3 scripts/processing_probe.py /tmp/hs-receipt.json --budget 45
# Sau khi đổi HOMESENTINEL_URL sang API cần kiểm tra
python3 scripts/processing_probe.py /tmp/hs-receipt.json --replay --budget 45
~~~

## Áp chính sách khi phục hồi

Khôi phục backup vào PostgreSQL cách ly. Khởi tạo schema bằng phiên bản ứng dụng cần dùng trước khi cho người dùng truy cập. Chọn tenant và thời hạn theo chính sách hiện hành. Ví dụ sau dùng 30 ngày cho dữ liệu heartbeat của hộ thử nghiệm.

~~~bash
psql -X -v tenant_id=local-demo -v keep_days=30 -f scripts/retain_heartbeats.sql
~~~

Lệnh mặc định chỉ báo số dòng trong lô rồi rollback. Thêm `-v apply=true` để dọn tối đa 500 heartbeat đã xử lý mỗi lần, gồm cả biên nhận trong `tenant_processed_events`; trạng thái `/api/events/{id}` của heartbeat đó sẽ hết hạn và trả 404. Event incident, biên nhận incident và event còn trong thời hạn được giữ. Lặp trên bản phục hồi cách ly đến khi lô rỗng. Với dữ liệu cũ của local-demo, script cũng dọn dòng nguồn tương ứng mà quá trình khởi tạo có thể nhập lại. Kiểm tra ID đã hết hạn, dữ liệu còn hạn và dữ liệu của hộ khác trước khi mở truy cập. Khi vận hành, heartbeat đến muộn đủ điều kiện cho lượt dọn tiếp theo. Payload ở gateway, dữ liệu Kafka và bản backup có vòng đời riêng.

Để dọn trace context còn lại từ phiên bản cũ, chạy [script dọn trace](../scripts/clear_published_trace_context.sql) theo lô trên bản phục hồi. Các bản ghi pending giữ context để gateway tiếp tục publish. Quy trình không tự lên lịch xóa dữ liệu.
