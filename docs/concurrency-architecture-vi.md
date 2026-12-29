# Kiến trúc đồng thời của HomeSentinel

Tài liệu này bám đúng code đang có trong working tree. Phần **Đã làm** là code và test đơn vị. Phần **Chưa đo** hoặc **Đề xuất** không phải tính năng đang chạy.

## Thread và process

Một thread là một luồng trong một process. `lock` và `SemaphoreSlim` chỉ có tác dụng trong process đó. API, gateway và worker là ba process, có thể là ba container. Singleton của DI cũng chỉ sống trong một process.

Muốn nhiều replica không xử lý trùng, HomeSentinel dùng PostgreSQL (`SKIP LOCKED`, advisory lock, unique key) và Redis Lua. Không dùng biến `static` để khóa giữa các máy.

## Async và parallel

`async/await` nhường thread trong lúc chờ mạng hoặc database. Nó không làm PBKDF2 nhanh hơn. PBKDF2 là CPU-bound, 600.000 vòng, không đổi. Hash chạy sau khi đã đóng kết nối database, trong `PasswordHasherGate` mặc định 1 luồng, hàng đợi 8, chờ tối đa 2 giây. Hết chỗ thì HTTP 503, cùng câu cho mọi tài khoản, nên không lộ user có tồn tại hay không.

Parallel có giới hạn: push trong một batch, SMTP trong một process, publisher của gateway, worker làm giàu dữ liệu xe. Không có `Task.WhenAll` trên toàn bộ outbox và không có một thread cho mỗi camera.

## Kafka

Key là `tenant:camera`. Cùng một camera vào cùng partition nên thứ tự trong partition được giữ. Nhiều camera khác partition thì nhiều worker xử lý song song. Group là `homesentinel-home-workers`. Topic `home-events` có 12 partition. `EnableAutoCommit` là false. Commit offset chỉ sau khi transaction database thành công. Consumer không bọc từng message trong `Task.Run`. Scale bằng thêm process worker (`--scale worker=N`), không thêm consumer song song trong một process.

## PostgreSQL SKIP LOCKED

Gateway và hàng đợi push, cùng job làm giàu xe, claim bằng `FOR UPDATE SKIP LOCKED`. Replica khác bỏ qua dòng đang bị khóa và lấy dòng khác. Với gateway, câu `NOT EXISTS` chặn event sau của cùng camera khi event trước vẫn pending, kể cả khi dòng trước đang bị khóa. Vì vậy camera A và camera B có thể publish cùng lúc khi tăng `GATEWAY_PUBLISH_CONCURRENCY`, còn hai event của camera A không đổi chỗ. Mặc định concurrency là 1 để giữ hành vi cũ.

## Web Push

`attempts` tăng ngay lúc claim và được trả về cho worker. Lúc xong, `UPDATE` hoặc `DELETE` có `AND attempts = @attempt`. Worker cũ không xóa job của worker mới và không đổi lịch retry của worker mới. Gone/NotFound chỉ xóa subscription nếu vẫn còn đúng lần claim. Lease 20 giây dài hơn timeout HTTP 8 giây. Job sống lại khi worker chết vì lease hết và worker khác claim được. Đây không phải exactly-once: nhà cung cấp push không cam kết idempotent đến thiết bị.

## Làm giàu dữ liệu xe

`claim_version` tăng mỗi lần claim và không bị đặt về 0 khi người dùng thử lại job failed. `attempts` chỉ đếm số lần thử. Reader đóng xong rồi transaction mới commit. Provider chạy sau commit. Worker bị hủy thì lần claim đó được trả lại nếu vẫn đúng `claim_version`.

## Offline

`CheckOffline` không còn nằm trong vòng `Consume`. `HomeOfflineMonitor` chạy `PeriodicTimer` 30 giây. Advisory lock `918277` chặn hai scan cùng lúc. Bảng `home_offline_scans` chặn hai replica scan nối tiếp trong cùng chu kỳ. Cảnh báo offline vẫn `ON CONFLICT DO NOTHING`. Scan chậm không giữ consumer Kafka.

## Email

Mỗi lần gửi tạo một `SmtpClient` riêng. Semaphore của process giới hạn số lần gửi. Chờ slot cộng timeout 15 giây phải nhỏ hơn TTL Redis `sending` 20 giây. Hết chỗ thì 503 trước khi SMTP bắt đầu, trạng thái `failed` để gửi lại cùng event id. Nếu SMTP đã bắt đầu rồi mất kết nối, trạng thái là `unknown` và không tự gửi lại. Không có hàng đợi JPEG bền: muốn gửi lại sau khi process chết thì phải lưu ảnh, việc đó chưa được chấp nhận. Hàng đợi đó là đề xuất, mặc định tắt.

## Câu hỏi phỏng vấn

**Vì sao không dùng `Task.Run` cho mỗi request login?** PBKDF2 chiếm CPU. `Task.Run` không giới hạn sẽ chiếm hết ThreadPool và các request I/O khác phải chờ. Gate có sức chứa và timeout. Quá tải trả 503.

**Vì sao vẫn giữ transaction khi gateway gọi Kafka?** Nếu produce xong mà chưa đánh dấu published, crash sẽ gửi lại. Unique key và idempotent producer xử lý bản gửi trùng. Nếu nhả lock trước khi produce, replica khác có thể gửi event sau của cùng camera trước. Chưa có test fault injection đủ để chuyển sang lease, nên giữ lock trong transaction. Trade-off: một kết nối database bị giữ trong lúc chờ Kafka, nên concurrency publisher không được vượt `DB_POOL_MAX`, và mặc định vẫn là 1.

**Làm sao biết worker cũ không xóa job của worker mới?** Claim tăng `attempts`. Finish chỉ khớp đúng số đó. Test `StalePushCompletionDoesNotOwnTheNewerClaim` mô phỏng hai claim và một finish trễ.

**Offline scan chậm có làm Kafka lag không?** Không còn gọi scan trong vòng consume. Lag Kafka của demo đang chạy không được đo lại trong lượt này (NOT MEASURED).

**Browser có đưa detection sang Web Worker không?** Không. Vòng so pixel 64×48 đo được khoảng 15,6 µs/frame trên máy này, nhỏ hơn chi phí chuyển frame sang worker. Model người vẫn ở main thread. `guardSampling` chặn hai frame chồng nhau. Test 25–27 khóa hành vi đó.
