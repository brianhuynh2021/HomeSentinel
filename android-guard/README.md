# HomeSentinel Guard cho Android (bản thử nghiệm)

App native dùng điện thoại Android cũ làm camera nhận diện người. Mục tiêu ban đầu là **một điện thoại cho một khu vực, cùng mạng LAN với máy chủ HomeSentinel**. Cài bằng APK; không cần Google Play, API key AI hoặc SMTP password trên điện thoại. SMTP chỉ cấu hình trên máy chủ. Máy chủ phải chạy và truy cập được để gửi email; đóng Docker/máy chủ sẽ gián đoạn cảnh báo.

## Những phần đã viết

- Camera sau qua CameraX, phân tích tối đa khoảng một mẫu mỗi giây; model SSD MobileNet v1 COCO nằm sẵn trong APK, chạy trên CPU qua LiteRT. Đây là tần suất lấy mẫu đặt trong code, không phải tốc độ đã đo trên điện thoại.
- Phải phát hiện người ở ít nhất hai mẫu gần nhau mới tạo cảnh báo; cách nhau tối thiểu 30 giây giữa các ảnh cảnh báo. Khác bản web, app có thể gửi lại sau 30 giây ngay cả khi người vẫn đứng yên. Không nhận diện danh tính, người lạ, hành vi trộm hay biển số.
- Ghép nối bằng QR dùng một lần trong 5 phút; token riêng cho một hộ gia đình/khu vực, được mã hóa bằng Android Keystore. Ghép nối thành công thay thế token cũ của khu vực. Tạo QR mới chưa thu hồi điện thoại đang hoạt động.
- Người dùng bấm Bật khi app đang hiển thị để chạy camera foreground service với thông báo và nút Dừng. Service dùng partial wake lock trong thời gian bật canh phòng. `START_NOT_STICKY`: không tự bật lại sau khi hệ thống dừng process, force-stop hoặc khởi động lại điện thoại.
- Flash Tắt/Bật/Theo lịch. Lịch chỉ điều khiển **đèn** trong phiên camera đã được bật, theo giờ của điện thoại; bằng giờ bắt đầu/kết thúc nghĩa là cả ngày. Không có lịch tự khởi động camera từ nền.
- Nút gửi ảnh thử sau khi camera hoạt động; email thử được ghi rõ là thử, không phải cảnh báo có người.
- JPEG tối đa 350.000 byte; hàng đợi SQLite riêng của app mã hóa AES-GCM, tối đa 20 ảnh (xấp xỉ 7 MB dữ liệu ảnh, chưa tính overhead SQLite). Khi đầy, bỏ ảnh cũ nhất và báo trên app. Không gửi ảnh quá 24 giờ hoặc sau 8 lần thử không thành công; thử lại có khoảng chờ tăng dần đến 5 phút. Không gửi tiếp khi đã dừng canh phòng; ảnh còn chờ được xử lý trong phiên sau.
- Dọn ảnh khi mở app, khi xử lý hàng đợi và bằng WorkManager mỗi khoảng 15 phút. Android có thể trì hoãn tác vụ khi ngủ hoặc force-stop: **24 giờ là giới hạn gửi, không phải cam kết xóa vật lý đúng thời điểm**. Xóa ghép nối sẽ xóa hàng đợi trên máy.
- Gửi trạng thái mỗi khoảng 15 giây gồm tuổi khung hình đã phân tích, đèn và pin. Portal chỉ hiện đang canh khi trạng thái nhận trong 90 giây và khung hình trong 30 giây. API quét mỗi 30 giây để tạo cảnh báo trên dashboard khi mất liên lạc/khung hình quá 90 giây hoặc app báo lỗi; dừng chủ động không tạo cảnh báo này. Đây là cảnh báo dashboard, không có email offline hay push nền ở phiên bản này.
- Nếu Android báo mức nhiệt severe trở lên (Android 10+), app dừng camera; camera/AI lỗi hoặc khung hình đứng cũng dừng. Chưa đo nhiệt, pin, độ chính xác hoặc thời gian chạy trên thiết bị thật.

## Build và cài APK

Yêu cầu JDK 21, Android SDK platform 35/build-tools 35.0.0 và mạng để tải dependency lần đầu. `ANDROID_HOME` trỏ SDK; có thể mở thư mục này bằng Android Studio hoặc đặt `sdk.dir` trong `local.properties` (không commit file đó).

```bash
cd android-guard
./gradlew testDebugUnitTest lintDebug assembleDebug
adb install -r app/build/outputs/apk/debug/app-debug.apk
```

Mặc định hỗ trợ Android 8.0/API 26 trở lên; chưa kiểm tra tương thích các hãng máy. APK debug dùng cho thử nghiệm, không chứa credential. Bản release phải được ký bằng keystore riêng bên ngoài repo; không dùng debug signing để phân phối lâu dài. CI tạo artifact APK debug khi các bước kiểm tra qua.

## HTTPS LAN và ghép nối

1. Khởi động HomeSentinel theo README gốc, cấu hình SMTP và email nhận. Không dùng ảnh camera thật cho đến khi HTTPS được thiết lập và kiểm tra.
2. Dùng hướng dẫn HTTPS LAN trong README gốc. Proxy Caddy dùng CA nội bộ; cài CA đó vào kho chứng chỉ CA của điện thoại qua Settings. App tin cậy CA hệ thống và CA do chủ máy cài, vẫn kiểm tra chứng chỉ và hostname/IP. Không chấp nhận HTTP, không bỏ kiểm tra TLS. Địa chỉ IP/hostname phải khớp chứng chỉ.
3. Chủ nhà đăng nhập portal → **Điện thoại Android làm camera AI**. Nhập địa chỉ như `https://192.168.1.10:8443` mà điện thoại truy cập được; `localhost` trên điện thoại là chính điện thoại, không phải máy chủ.
4. Chọn khu vực và tạo QR. Trên điện thoại mở app, quét QR, kiểm tra địa chỉ máy chủ và xác nhận. Người dùng không nhập token. QR chứa quyền ghép nối tạm thời, đừng chia sẻ ảnh QR.
5. Bật canh phòng, cấp quyền camera/thông báo, rồi bấm Gửi ảnh thử. Chỉ coi email hoạt động sau khi đã kiểm tra hộp thư nhận. API báo SMTP thành công chưa chứng minh email tới Inbox.
6. Khóa màn hình và kiểm tra trạng thái, khung hình mới trên portal. Sau đó thử mất Wi-Fi, bật lại Wi-Fi, Dừng, thu hồi token. Cần thử qua đêm trên máy mục tiêu trước khi dùng thường xuyên.

Nếu phản hồi ghép nối bị mất, token được lưu trước khi gửi nên nút Bật có thể kiểm tra lại. Nếu mã hết hạn hoặc bị thay thế, tạo QR mới. Nếu ghép nối mới thất bại, token cũ trên điện thoại này có thể đã bị thay thế trong lưu trữ cục bộ; quét QR mới để khôi phục. Dừng xong mới ghép nối/đổi máy chủ để tránh gửi ảnh sang cấu hình khác.

## API và giao nhận ảnh

Các API quản trị cần phiên chủ nhà; danh sách trạng thái cần phiên thành viên của đúng hộ gia đình:

- `POST /api/guard/devices/{camera}/pairing` → `{code, expiresAt}`. Tạo mới thay mã cũ của khu vực.
- `DELETE /api/guard/devices/{camera}/pairing`: hủy mã chờ.
- `POST /api/guard/device/pair` với `{code, deviceToken}`: app tự tạo token ngẫu nhiên 32 byte dạng base64url, lưu an toàn trước khi đổi mã. Mã được dùng đúng một lần trong transaction PostgreSQL; server chỉ lưu hash.
- `GET /api/guard/devices`: trạng thái riêng từng hộ gia đình. Không lộ token/hash.
- `POST /api/guard/device/heartbeat` với bearer token thiết bị và `{state, frameAgeSeconds, torch, batteryPercent}`. State là `watching`, `stopped` hoặc `error`. Frame age do client tự báo, không phải chứng thực hình ảnh/video đang hoạt động.
- API trạng thái/gửi ảnh/thu hồi token có sẵn vẫn hoạt động. App native thêm `X-Guard-Event-ID` là UUID cho mỗi ảnh; retry giữ nguyên ID và nội dung. `X-Guard-Captured-At` mang thời gian chụp UTC; server từ chối ảnh quá 24 giờ hoặc quá 5 phút trong tương lai, đưa thời gian chụp vào hash và email phân biệt giờ chụp với giờ gửi. Cần đặt đúng giờ trên điện thoại. `reason=test` chỉ cho thiết bị, email thử có nhãn riêng.

Receipt chỉ lưu hash nội dung và trạng thái, không lưu ảnh trên server. Trùng ID khác nội dung trả 409. Trùng ảnh đã gửi trả lại kết quả, không gửi SMTP lần nữa. Đang gửi trả 202. Nếu SMTP có kết quả mơ hồ hoặc process chết sau đặt chỗ, receipt trở thành `unknown` (sau 45 giây nếu còn `sending`); app hiển thị chưa xác nhận và không tự gửi lại ảnh đó. Có thể mất cảnh báo trong trường hợp này: đây là lựa chọn ưu tiên tránh email trùng, **không phải exactly-once hay bảo đảm giao nhận**. Receipt được giữ ít nhất 7 ngày và dọn theo batch tối đa 500 mỗi chu kỳ quét. Ảnh từ app hết hạn gửi trước mốc đó.

Luồng này không đi qua Kafka/outbox sự kiện và không lưu ảnh vào lịch sử. Các luồng web, Mac, mô phỏng và outbox sự kiện hiện có giữ nguyên.

## Kiểm tra

```bash
node tests/native_guard_ui_test.js  # chạy từ thư mục gốc
python3 tests/native_guard_integration.py  # cần stack thử riêng; tạo dữ liệu tổng hợp
# Từ thư mục gốc, với TEST_DATABASE_URL/TEST_REDIS_URL cho môi trường thử riêng:
dotnet test tests/HomeSentinel.Tests/HomeSentinel.Tests.csproj --configuration Release
# Trong android-guard:
./gradlew testDebugUnitTest lintDebug assembleDebug
```

Test backend kiểm tra mã một lần/hết hạn/đua tranh, tenant/camera isolation, thu hồi, heartbeat, hash nội dung, retry và SMTP mơ hồ bằng mailer giả. Test Java kiểm tra điều kiện cảnh báo, backoff, lịch xuyên đêm và URL QR. Các test này không thay thế kiểm tra camera, AI, Keystore, TLS, flash, nhiệt và service khi khóa màn hình trên Android thật. Không có khả năng nhìn trong tối hoàn toàn nếu không có ánh sáng bổ sung; flash là ánh sáng trắng, không phải hồng ngoại.

## Kết quả kiểm tra cục bộ ngày 08/12/2026

- `testDebugUnitTest`, `assembleDebug`, `lintDebug`: qua; 4 test Java, lint không có lỗi. Còn 2 cảnh báo: chuỗi số giây có thể dùng plurals khi mở rộng ngôn ngữ, và việc tin cậy CA do người dùng cài (chủ đích để dùng HTTPS LAN; không bỏ xác thực TLS).
- Chữ ký APK debug được `apksigner verify` xác nhận và ZIP alignment 16 KB qua `zipalign -c -P 16 4`.
- `dotnet test ... --configuration Release`: 19 test qua, không bỏ qua, với PostgreSQL/Redis dành riêng cho test; SMTP được thay bằng mailer giả.
- Hai bài integration `native_guard_integration.py` và `guard_device_auth_integration.py`: qua với API chạy trên cơ sở dữ liệu thử riêng; không có ảnh camera/email thật.
- 6 bài test JavaScript (PWA, browser guard, Android pairing UI, auth, history, journey) và bài provisioning Python hiện có: qua.
- Không có thiết bị trong `adb devices`. Chưa chạy camera, model inference, QR scanner, flash, Keystore, HTTPS từ điện thoại, khóa màn hình, đo nhiệt/pin hay thử qua đêm trên Android. Browser automation host không khả dụng nên chưa thực hiện QA giao diện bằng ảnh chụp. Docker daemon không chạy; không khởi động hoặc tác động stack demo hiện có, không chạy các bài thử dừng Kafka/Redis.

APK thử nghiệm được xuất vào `../dist/HomeSentinelGuard-0.1.0-debug.apk` (thư mục artifact bị git ignore). Mã nguồn, wrapper, model và workflow CI mới là phần cần đưa vào quản lý phiên bản.
