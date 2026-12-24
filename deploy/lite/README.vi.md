# HomeSentinel Lite

Một tiến trình ASP.NET, một file SQLite, không Postgres, Redis, Kafka hay Gateway. Bản Full và thư mục `deploy/free` giữ nguyên cho học và phỏng vấn.

Điện thoại dùng APK `com.homesentinel.guard` hiện tại. Không cần build lại app. App chỉ gọi HTTPS.

## Chạy trên laptop để phát triển

Từ thư mục gốc của repo:

```powershell
$env:LITE_URLS = "http://127.0.0.1:8090"
dotnet run --project lite
```

Mở `http://127.0.0.1:8090`. Đăng nhập bằng tài khoản chủ nhà đã cấu hình. Lưu email nhận ảnh. Điện thoại không dùng được địa chỉ localhost. Cần một tên HTTPS mà Android tin sẵn, rồi dán tên đó vào ô địa chỉ trước khi tạo QR.

Biến môi trường, không ghi giá trị vào git:

- `HOMESENTINEL_USER`, `HOMESENTINEL_PASSWORD`: tài khoản chủ nhà. Mật khẩu ít nhất 12 ký tự.
- `AUTH_SIGNING_KEY`: ít nhất 32 byte. Nếu bỏ trống, tiến trình tạo `data/signing.key` cạnh file SQLite.
- `GUARD_SMTP_HOST`, `GUARD_SMTP_PORT`, `GUARD_SMTP_USER`, `GUARD_SMTP_PASSWORD`, `GUARD_SMTP_FROM`: SMTP. Thiếu cấu hình thì ảnh trả 503 và không gửi.
- `LIVE_ICE_URL`, `LIVE_ICE_USER`, `LIVE_ICE_PASSWORD`: TURN khi hai máy không gọi thẳng được cho nhau. Bỏ trống thì trang xem trả danh sách ICE rỗng.
- `LITE_DATA`: thư mục chứa `homesentinel.db`. Mặc định là `lite/data`.

Cổng 8080 của bản Full không được dùng cho Lite. Proxy điện thoại đang ghép cũng để nguyên.

## Đưa lên VPS nhỏ

1. Máy Linux có cổng ra internet. Mục tiêu RAM là 1 GB. Con số này chưa được đo khi nhiều điện thoại gửi ảnh và mở xem trực tiếp cùng lúc.
2. Cài .NET 10 runtime. Trên laptop chạy `dotnet publish lite -c Release -o publish-lite`. Chép thư mục đó lên VPS. Không chép file `signing.key` của máy phát triển nếu VPS là nhà khách khác.
3. Tạo user hệ thống riêng. Đặt biến môi trường trong systemd, không đặt trong file git.
4. Service lắng nghe `http://127.0.0.1:8090` thôi. Không mở cổng 8090 ra internet.
5. Cài `cloudflared` và một named tunnel trỏ tên miền thật vào `http://127.0.0.1:8090`. Chứng chỉ do Cloudflare cấp. Điện thoại không phải cài chứng chỉ riêng.
6. Mở đúng tên HTTPS đó, đăng nhập, lưu email, tạo QR, cài APK đã ký và quét QR.
7. Backup là copy `homesentinel.db` cùng `signing.key`. Nên dừng tiến trình rồi copy, hoặc dùng `sqlite3 homesentinel.db ".backup 'homesentinel.db.bak'"`. Mất file ký là mọi phiên đăng nhập cũ hết hiệu lực. Mất file SQLite là mất tài khoản, máy đã ghép và biên nhận ảnh.
8. Laptop tắt, ngủ, hoặc rớt mạng thì bản đang chạy trên laptop cũng tắt. Bản khách để trên VPS.

APK ký để khách tải và bấm cài nằm ở `.local/android-release/` trên máy phát triển. File đó không nằm trong git. Cài lên điện thoại đang chạy bản debug thì phải gỡ bản debug trước, và ghép nối trên máy đó mất theo.

## Những gì Lite cố ý không làm

Không có hành trình Kafka, Gateway, worker hay trang mô phỏng của bản Full. Ảnh không lưu trên server sau khi SMTP nhận. Tín hiệu xe được ghi vào SQLite để chủ nhà xem lại sau khi tiến trình khởi động lại. Tín hiệu đó không đi qua outbox.

Biên nhận ảnh giữ `sending`, `sent` và `unknown`. SMTP đã nhận nhưng tiến trình chết trước khi ghi `sent` thì lần đọc sau 45 giây trả `unknown`. App bỏ ảnh đó và không gửi lại.
