# HomeSentinel Guard cho Android (bản thử nghiệm)

## Thử nghiệm 0.5 trên hai máy

1. Build API, worker và gateway cùng phiên bản. Dùng một API, HTTPS được điện thoại tin cậy, cấu hình SMTP và email nhận như bên dưới. Trong thư mục android-guard chạy `./gradlew testDebugUnitTest assembleDebug` với JDK 17, SDK 35. Cài `app/build/outputs/apk/debug/app-debug.apk`.
2. Ghép hai mã QR cho hai khu vực khác nhau. Đặt máy cố định, chọn canh liên tục và đủ ánh sáng. Bật quyền xem trực tiếp trên từng máy rồi bật canh. Chế độ nghỉ ngắt hình và có thể bỏ qua chuyển động.
3. Trên máy nhìn ra xe chọn vùng giữa (25–75% chiều rộng), trái, phải hoặc toàn khung. Gửi ảnh thử đến email đã cấu hình để kiểm tra khung xanh, nhãn và điểm tin cậy. Chỉ ảnh thử có lớp đánh dấu. Model lọc người, xe đạp, ô tô, xe máy, xe buýt và xe tải từ 0,55. Cần thử lại nhãn và độ chính xác trên máy thật.
4. Để một xe đứng yên ít nhất 5 giây. Đứng gần xe 10 giây rồi dịch xe từ từ qua biên vùng hai mẫu liên tiếp. Để kiểm tra cảnh báo gần xe, đặt quy tắc người gần xe tối đa 10 giây trong khung giờ hiện tại. Mất dấu 8 giây tạo cảnh báo riêng. Toàn khung thường chỉ thấy mất dấu. Vị trí là tâm khung trong ảnh, không đo khoảng cách thực. Xe cùng loại, vật che và camera rung có thể gây nhầm. Không suy ra ý định trộm.
5. Chủ nhà mở bảng ghép nối Android trên web, chọn lần lượt từng khu vực và bấm **Xem trực tiếp khu vực đã chọn**. Mỗi camera có một phiên, người xem mới thay phiên cũ. Đóng bảng hoặc ẩn tab để dừng. Video không âm thanh, không lưu. CameraX yêu cầu 640×480, giới hạn cấp hình khoảng 5 FPS, giảm còn 2 khi máy nóng hoặc phân tích chậm. Đây là giới hạn cấu hình, chưa đo hiệu năng.
6. Thử LAN trước. Để xem từ 4G, cả hai phía cần truy cập HTTPS của API qua mạng riêng hoặc điểm truy cập được bảo vệ. Với NAT khó kết nối, cấu hình TURN riêng qua LIVE_ICE_URL, LIVE_ICE_USER và LIVE_ICE_PASSWORD cho API rồi tạo lại container. Thông tin TURN được cấp cho chủ nhà và thiết bị khi kết nối, dùng tài khoản giới hạn và xoay vòng. Không công khai cổng database, Kafka hoặc Gateway. Không dùng tài khoản demo mặc định trên mạng ngoài.

Tín hiệu xe gửi trực tuyến tới API, qua Gateway vào Outbox rồi Kafka. Khi mất mạng, hàng đợi ảnh cũ chỉ giữ ảnh thử hoặc ảnh người. Chưa có hàng đợi offline cho tín hiệu xe. Không có ảnh email riêng cho xe. Phiên WebRTC dùng HTTPS trao đổi SDP, lưu tạm trên một tiến trình API và hết hạn sau 24 giây thiếu gia hạn. Máy kiểm tra phiên khoảng 3 giây/lần. Đo nhiệt, pin, độ trễ và thử thu hồi ghép nối khi chạy thật.

App native dùng điện thoại Android cũ làm camera nhận diện người. Mục tiêu ban đầu là **một điện thoại cho một khu vực, cùng mạng LAN với máy chủ HomeSentinel**. Cài bằng APK; không cần Google Play, API key AI hoặc SMTP password trên điện thoại. SMTP chỉ cấu hình trên máy chủ. Máy chủ phải chạy và truy cập được để gửi email; đóng Docker/máy chủ sẽ gián đoạn cảnh báo.

## Những phần đã viết

- Camera sau qua CameraX, thường lấy mẫu cách nhau ít nhất một giây, khi đèn đêm bật là 600 ms. model SSD MobileNet v1 COCO nằm sẵn trong APK, chạy trên CPU qua LiteRT. Đây là tần suất lấy mẫu đặt trong code, không phải tốc độ đã đo trên điện thoại.
- Phải phát hiện người ở ít nhất hai mẫu gần nhau mới tạo cảnh báo; cách nhau tối thiểu 30 giây giữa các ảnh cảnh báo. Khác bản web, app có thể gửi lại sau 30 giây ngay cả khi người vẫn đứng yên. Không nhận diện danh tính, người lạ, hành vi trộm hay biển số.
- Ghép nối bằng QR dùng một lần trong 5 phút; token riêng cho một hộ gia đình/khu vực, được mã hóa bằng Android Keystore. Ghép nối thành công thay thế token cũ của khu vực. Tạo QR mới chưa thu hồi điện thoại đang hoạt động.
- Người dùng bấm Bật khi app đang hiển thị để chạy camera foreground service với thông báo và nút Dừng. Service chỉ giữ partial wake lock khi mở camera và nhả khi chuyển sang chờ. `START_NOT_STICKY`: không tự bật lại sau khi hệ thống dừng process, force-stop hoặc khởi động lại điện thoại.
- Đèn có bốn chế độ Tắt, Bật, Theo lịch và Canh đêm tự động. Lịch chỉ điều khiển **đèn** trong phiên camera đã được bật, theo giờ của điện thoại; bằng giờ bắt đầu/kết thúc nghĩa là cả ngày. Không có lịch tự khởi động camera từ nền.
- Nút gửi ảnh thử sau khi camera hoạt động; email thử được ghi rõ là thử, không phải cảnh báo có người.
- JPEG tối đa 350.000 byte; hàng đợi SQLite riêng của app mã hóa AES-GCM, tối đa 20 ảnh (xấp xỉ 7 MB dữ liệu ảnh, chưa tính overhead SQLite). Khi đầy, bỏ ảnh cũ nhất và báo trên app. Không gửi ảnh quá 24 giờ hoặc sau 8 lần thử không thành công; thử lại có khoảng chờ tăng dần đến 5 phút. Không gửi tiếp khi đã dừng canh phòng; ảnh còn chờ được xử lý trong phiên sau.
- Dọn ảnh khi mở app, khi xử lý hàng đợi và bằng WorkManager mỗi khoảng 15 phút. Android có thể trì hoãn tác vụ khi ngủ hoặc force-stop: **24 giờ là giới hạn gửi, không phải cam kết xóa vật lý đúng thời điểm**. Xóa ghép nối sẽ xóa hàng đợi trên máy.
- Gửi trạng thái khoảng 15 giây một lần khi đang xem và 30 giây khi chờ nếu Android cho phép. Khi chờ, camera tắt, tuổi khung hình trống và chỉ thời gian mất liên lạc được dùng để cảnh báo. Portal chỉ hiện đang canh khi trạng thái nhận trong 90 giây và khung hình trong 30 giây. API quét mỗi 30 giây để tạo cảnh báo trên dashboard khi mất liên lạc/khung hình quá 90 giây hoặc app báo lỗi; dừng chủ động không tạo cảnh báo này. Đây là cảnh báo trên trang chủ. Máy chủ có thể gửi thêm Web Push đến trình duyệt đã đăng ký. Không gửi email khi mất liên lạc.
- Nếu Android báo mức nhiệt severe trở lên (Android 10+), app dừng camera; camera/AI lỗi hoặc khung hình đứng cũng dừng. Chưa đo nhiệt, pin, độ chính xác hoặc thời gian chạy trên thiết bị thật.

## Cảnh báo sớm từ bản 0.4.0

- Cố định điện thoại trước khi bật và giữ yên ít nhất hai giây. Nếu có gia tốc kế, app theo dõi thay đổi hướng trọng lực kéo dài khoảng 1,5 giây. Máy có thể phát hiện nghiêng khi chờ. Xoay ngang quanh trục thẳng đứng hoặc dịch chuyển mà giữ nguyên góc có thể không được phát hiện.
- Khi đang có hình, app kiểm tra hình ảnh tối đen liên tục ít nhất bốn giây sau khi từng thấy đủ sáng. Tắt đèn cũng có thể gây ra cảnh báo này. Không dùng khoảng nghỉ giữa hai lượt camera để tính thời gian bị che.
- App gửi tín hiệu `person_seen`, `camera_moved` hoặc `camera_obstructed` qua `POST /api/guard/device/signal` bằng token của máy. Máy chủ lấy hộ và khu vực từ token. Tín hiệu trực tiếp không có hàng đợi gửi lại khi mất mạng. Ảnh email vẫn dùng hàng đợi mã hóa riêng. Ảnh thử không phát sự kiện có người.
- Trên **máy nhận**, làm theo [hướng dẫn Web Push](../README.md#early-warning). APK đóng vai trò máy canh. Vẽ khung tài sản hiện có ở Camera nhanh trên web.

## Chọn cách dùng pin

Cập nhật máy chủ trước khi dùng bản 0.4.0. Sau khi ghép, chọn **Khi nào mở camera?** rồi bấm **Bật canh phòng**.

- **Chỉ khi có tín hiệu** mở camera khoảng 15 giây khi cảm biến của máy ghi nhận hai lần rung riêng biệt hoặc ánh sáng chuyển từ tối sang sáng. Có thể dùng **Kiểm tra ngay**. Máy đặt trên kệ cách xa cửa có thể không cảm nhận được cửa rung.
- **Cân bằng** là mặc định. Ngoài các tín hiệu trên, máy kiểm tra khoảng 10 giây sau mỗi phút nghỉ. Khoảng nghỉ tăng lên hai phút khi pin còn tối đa 20% và không sạc hoặc khi cơ chế bảo vệ đèn báo pin yếu hay máy nóng.
- **Liên tục** giữ camera mở trong cả phiên. Chế độ này cần nguồn điện phù hợp.

Khi có người hoặc tín hiệu mới, phiên ngắn có thể kéo dài đến khoảng một phút tính từ mẫu đầu. CameraX nhả camera khi chờ. App đăng ký cảm biến có sẵn và duy trì thông báo dịch vụ. Sau mỗi lượt có ba giây nghỉ trước khi mở lại. Rung máy hoặc ánh sáng thay đổi chỉ yêu cầu kiểm tra, không tự gửi ảnh người.

Bật **Nhận tín hiệu từ máy cùng khu vực qua mạng** để nhận báo rung từ máy gắn vào cửa hoặc xe và báo chuyển động từ Camera nhanh. Thử bằng hai lần gõ lên giá đỡ máy cảm biến. Kiểm tra cả khi tắt màn hình. Cảm biến không đánh thức được CPU trên một số điện thoại. Khi ngủ sâu, thiết bị có thể bỏ lỡ tín hiệu, trễ lịch hoặc báo mất kết nối. Máy đang chờ không thấy hình ảnh. Chưa có khả năng phát hiện người qua điện thoại họ mang theo.

Khi rút sạc, app ước tính số phút đến mức dự phòng 20% sau ít nhất 15 phút và mức giảm ít nhất ba điểm phần trăm. Công thức lấy thời gian đo nhân số điểm pin còn trên 20% rồi chia cho số điểm đã giảm. Khi sạc, mức pin tăng hoặc bắt đầu phiên mới, app đo lại. Xem kết quả trên điện thoại hoặc mục Android trên trang chủ. Tần suất kích hoạt và nhiệt độ có thể làm ước tính sai lệch.

## Canh đêm tự động

1. Ghép Android bằng mã **Camera AI trên Android** và cấu hình người nhận email. Chọn **Canh đêm tự động**, bật canh, chọn **Kiểm tra ngay** nếu đang chờ rồi bấm **Thử đèn 5 giây**. Lượt thử đèn không tự gửi ảnh trong lúc thử.
2. Bật nhận tín hiệu qua mạng. Đặt cảm biến cửa hoặc xe trên máy khác trong cùng khu vực. Khi trời tối, Android có thể nhận tín hiệu từ cảm biến hay chuyển động của Camera nhanh. Máy cũng kiểm tra chuyển động cục bộ trên lưới độ sáng 40 × 30. Trong bóng tối hoàn toàn cần tín hiệu độc lập hoặc đèn cảm ứng. Máy không có hồng ngoại.
3. Mỗi lần bật tự động kéo dài tối đa khoảng 5 giây, hai lần bắt đầu cách nhau ít nhất 30 giây trong phiên. Máy bỏ qua giai đoạn đầu chờ ổn định sáng. AI phân tích tối đa bốn mẫu trong lượt chiếu sáng. Cần thấy người ở ít nhất hai mẫu. App chọn một ảnh dựa trên độ tương phản và vùng quá tối hoặc quá sáng rồi dùng hàng đợi email hiện có. Đây là cách ước tính chất lượng, chưa có kết quả đo trên máy thật.
4. App chặn lần bật tự động khi mức pin đọc được dưới 15% hoặc Android 10+ báo nhiệt độ từ mức moderate. Khi quá nóng ở mức severe, dịch vụ dừng. Nếu không tắt được đèn, app dừng camera. Thử cả chế độ tiết kiệm pin, mất Wi-Fi và khóa màn hình trên thiết bị đích.
5. `GET /api/guard/device/night` dùng token thiết bị để kiểm tra tín hiệu khi bật liên kết, khoảng 2,5 giây sau mỗi phản hồi. Trong chế độ liên tục chỉ kiểm tra khi canh đêm và trời tối. Phản hồi chỉ chứa mã tạm thời trong phạm vi thiết bị đã ghép. Tín hiệu hết hạn sau 8 giây. Mạng chậm hoặc gián đoạn có thể khiến máy bỏ lỡ tín hiệu.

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
3. Chủ nhà đăng nhập portal → **Camera AI trên Android**. Nhập địa chỉ như `https://192.168.1.10:8443` mà điện thoại truy cập được; `localhost` trên điện thoại là chính điện thoại, không phải máy chủ.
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
- `POST /api/guard/device/heartbeat` với bearer token thiết bị và `{state, frameAgeSeconds, torch, batteryPercent, reserveMinutes}`. Số phút dự báo là tùy chọn. State là `watching`, `waiting`, `stopped` hoặc `error`. Frame age do client tự báo, không phải chứng thực hình ảnh/video đang hoạt động.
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

## Kiểm tra bản 0.2.0 ngày 18/12/2026

- 7 bài kiểm thử Java qua, gồm giới hạn thời gian chiếu sáng, thay đổi ánh sáng đồng đều và chọn ảnh có người. Lint còn hai cảnh báo như bản trước.
- Đã kiểm tra chữ ký debug, ZIP alignment 16 KB và SHA-256. APK cần máy chủ HomeSentinel đã cập nhật để nhận tín hiệu canh đêm.
- Thử API trên PostgreSQL và Redis tách biệt đã kiểm tra phạm vi khu vực, thay token và hết hạn tín hiệu. Chưa đo trên điện thoại thật hay chạy qua đêm.

APK thử nghiệm được xuất vào `../dist/HomeSentinelGuard-0.2.0-debug.apk` (thư mục artifact bị git ignore). Mã nguồn, wrapper, model và workflow CI mới là phần cần đưa vào quản lý phiên bản.

## Bản thử 0.3.0

- APK debug ở `../dist/HomeSentinelGuard-0.3.0-debug.apk`. Đã kiểm tra chữ ký, căn chỉnh ZIP 16 KB và SHA-256.
- 13 kiểm thử Java qua. Lint còn hai cảnh báo về định dạng số giây và CA cài thủ công để dùng HTTPS trong mạng nội bộ.
- Đo trên cùng điện thoại, vị trí, độ sáng và mạng khi rút sạc. Thử từng chế độ cả khi yên tĩnh và khi kích hoạt nhiều lần, ghi thời gian, pin đầu và cuối, số lần nhận đúng và độ trễ từ tín hiệu đến hình đầu. Chưa có kết quả thử trên điện thoại thật.
