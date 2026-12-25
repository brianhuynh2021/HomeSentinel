# HomeSentinel — triển khai Always Free, ngày 2026-12-24

Bản này ghi những gì đã kiểm trên máy Windows này và các bước tiếp theo. Chưa có máy cloud, chưa có URL công khai, chưa có số đo hiệu năng trên Internet.

## Đã kiểm trên máy này

| Việc | Kết quả |
| --- | --- |
| Đọc repo `D:\Projects\HomeSentinel` | Được. HEAD `ee9291539aeb655a013b64a3288df64fc409f979`, sau đó có sửa `LiveCamera.cs` chưa commit |
| Terminal PowerShell | Được |
| Web, trang Always Free của Oracle | Được, đã đọc ngày 2026-12-24 |
| OCI CLI / file `~/.oci/config` | Không có |
| AWS CLI | Có, nhưng đó là tài khoản GPU trả phí. Không đụng tới |
| Docker Desktop | Cài rồi. Lúc kiểm, daemon chưa chạy |
| `dotnet`, `java`, `node`, `helm`, `k3s` | Không có trên PATH |
| WSL | Chưa cài bản Linux nào |
| File `.env` | Có, 172 byte. Không đọc và không in nội dung |

Vì chưa có tenancy Oracle và chưa xác nhận quota, không tạo máy, không tạo VCN, không nâng cấp tài khoản.

## Phiên bản mã

HEAD đã push là `ee92915` (“Add on-device vehicle watch alerts and an opt-in live view.”). Workspace còn:

- `LiveCamera.cs` và `tests/HomeSentinel.Tests/LiveCameraTests.cs` vừa sửa để signaling dùng Redis
- `.dockerignore` loại thêm `.vscode`, `GROK-DEPLOY-FREE-VI.md`, APK, khóa
- thư mục `deploy/free/` này
- chưa commit: `.vscode/`, `GROK-DEPLOY-FREE-VI.md`

Có đủ `LiveCamera.cs`, `wwwroot/watch.js`, `VehicleWatch.java`, `LivePublisher.java`, `VehicleWatchTest.java`, `LiveCameraTests.cs`, `tests/watch_test.js`.

Build context của `Dockerfile` loại `.env`, `.env.*`, `.git`, `.local`, `.vscode`, `android-guard/`, `dist/`, `*.apk`, `*.pem`, `tests/`, `docs/`, `scripts/`, `deploy/`. Image không chứa file triển khai này và không chứa `.env`.

Chưa chạy test .NET, Android hay JavaScript trong lượt này. Docker daemon lúc đầu tắt và máy không có SDK.

## Đường đi dữ liệu

Sự kiện, không phải video:

1. API hoặc điện thoại gửi sự kiện. Xe từ Android đi vào `NightGuard.cs` rồi `GatewayProxy.Forward` tới gateway.
2. Gateway ghi PostgreSQL outbox trước (`Gateway.cs` khoảng dòng 101–114).
3. Publisher gửi topic `home-events`, key `tenantId:cameraId`, `Acks.All`, idempotence (`Gateway.cs` dòng 134).
4. Worker nhóm `homesentinel-home-workers` đọc, tắt auto-commit (`HomeSecurity.cs` dòng 183). JSON hỏng hoặc camera lạ được gửi `home-events-dead-letter` (`Program.cs` dòng 135) rồi mới commit. Bản ghi hợp lệ được ghi PostgreSQL trong một transaction, rồi mới commit offset (`HomeSecurity.cs` dòng 184).
5. Dashboard đọc PostgreSQL qua API.

Ảnh Android đi API rồi SMTP (`GuardCamera.cs`). Không vào Kafka. Video WebRTC chỉ trao đổi SDP qua `/api/guard/watch/{camera}` và `/api/guard/device/live` (`LiveCamera.cs`). Không vào Kafka. LiteRT chạy trên điện thoại.

API, gateway và worker là một image. `Dockerfile` build bằng `mcr.microsoft.com/dotnet/sdk:10.0`, chạy bằng `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra`, cổng 8080, entrypoint `dotnet HomeSentinel.dll`. Chế độ: không tham số là API, `--gateway` là gateway (`Program.cs` dòng 8), `--worker` là worker. Health API là `GET /api/health` (dòng 116). Health gateway là `GET /health`. Schema API chạy trong `Identity.Initialize` và các `Initialize` phía sau; mật khẩu demo chỉ được ghi khi chưa có user (`Identity.cs` dòng 35–38). Database đã tồn tại không đổi mật khẩu theo env mới.

Compose local tạo `home-events` 12 partition, replication factor 1 (`compose.yaml` dòng 88) và `home-events-dead-letter` 1 partition. Chưa có cluster nên chưa đếm partition trên broker thật. Hai camera có thể rơi vào cùng partition. Thêm worker không làm một key nóng nhanh hơn.

Image `postgres:16-alpine`, `redis:7-alpine`, `apache/kafka:4.1.2` là tag đang dùng trong `compose.yaml`. Chưa kéo manifest và chưa đối chiếu digest ARM64 trên máy này. Lúc build trên VM ARM phải kiểm `docker buildx imagetools inspect` trước khi coi là chạy được. Không dùng registry công khai cho image ứng dụng: build trên VM rồi `k3s ctr images import`, `imagePullPolicy: Never`.

## Signaling WebRTC

`LiveCamera` cũ giữ phiên trong `MemoryCache` của từng process. Bản mới:

- key Redis `hs:live:{tenantId}:{cameraId}`
- owner tạo hoặc gia hạn bằng script Lua, TTL 24 giây
- camera ghi answer bằng `SET PX` đúng phần TTL còn lại, không gia hạn
- session id cũ không ghi đè và không đóng session mới
- Redis lỗi trả 503, không mở phiên
- token thiết bị đã thu hồi trả 401 trước khi chạm Redis (`RejectRevoked`, và `GuardSettingsTests` đã có trường hợp revoke ra `null`)
- giới hạn body 50.000 byte, SDP chỉ video, rate limit cũ giữ nguyên

API trong `deploy/free/k3s/stack.yaml` cố định 1 replica. Chỉ tăng sau khi test `LiveCameraRedisTests` chạy thật trên Redis của cụm.

## Phương án được chọn

Một VM Always Free `VM.Standard.A1.Flex`, 2 OCPU, 12 GB RAM, boot 50 GB, Ubuntu aarch64 có nhãn Always Free Eligible, cộng laptop Windows này làm node K3s thứ hai qua Tailscale.

Lý do: tài liệu K3s yêu cầu server tối thiểu 2 core và 2 GB RAM ([Requirements](https://docs.k3s.io/installation/requirements), trang cập nhật 2026-12-22). Một VM 1 OCPU không đạt mức đó. Hai VM 1 OCPU cũng không có máy nào đủ 2 core cho control plane. Gộp 2 OCPU và 12 GB vào một VM thì đúng hạn mức Always Free và đủ mức K3s server. Laptop là máy thứ hai, nhận worker phụ. Postgres, Redis, Kafka, gateway, API và Caddy ở trên VM. Monitoring nặng ở laptop.

Khi laptop tắt hoặc ngủ, worker trên laptop mất. Pod được xếp lại lên VM nếu còn chỗ. API công khai vẫn ở VM. Đây không phải HA: một broker Kafka, một PostgreSQL, một Redis, một control plane. Mất VM là mất dịch vụ cho đến khi VM đó chạy lại. Đĩa local-path nằm trên VM đó.

### Phương án dự phòng

Nếu home region không có chỗ cho 2 OCPU trên một VM, hoặc bạn không muốn laptop trong cụm:

Hai VM 1 OCPU / 6 GB, Docker Compose, không K3s. VM dữ liệu giữ Postgres, Redis, Kafka, gateway. VM còn lại giữ API, Caddy và worker. `deploy/free/scripts/worker-scaler.sh` chỉnh số worker theo lag, có khóa, cooldown, và giữ mức an toàn nếu không đọc được lag. Socket Docker chỉ ở localhost trên VM.

Cách này vẫn là hai máy, nhưng không có KEDA. Chọn nó chỉ khi phương án K3s không tạo được.

Không gọi nhiều container trên một laptop là triển khai hai máy.

## Chi phí 31 ngày

Nguồn: [Always Free Resources](https://docs.oracle.com/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm), đọc 2026-12-24.

| Hạng mục | Hạn mức trang chính thức | Phương án này | Tiền |
| --- | --- | --- | --- |
| Ampere A1 | 1.500 OCPU-giờ và 9.000 GB-giờ mỗi tháng. Always Free tương đương 2 OCPU và 12 GB | 2 OCPU × 24 × 31 = 1.488 OCPU-giờ. 12 GB × 24 × 31 = 8.928 GB-giờ | 0 nếu không vượt và không có máy A1 khác trong tháng |
| Phần dư | 12 OCPU-giờ và 72 GB-giờ | Đủ khoảng 6 giờ chạy chồng khi thay máy 2 OCPU. Tắt máy cũ trước | Vượt là mất mức 0 đồng |
| Block volume | 200 GB, boot cộng data. Trang Compute nói boot tối thiểu 47 GB. Trang Block nói boot mặc định và tối thiểu 50 GB | Boot 50 GB + PVC trong đĩa đó. Chưa thêm block volume riêng | 0 trong 200 GB |
| Backup volume | 5 bản, trong home region | Chưa tạo | 0 cho đến khi tạo |
| Public IPv4 của VNIC | Trang Always Free không liệt kê phí riêng | Một IP public gắn VM. Không mua reserved IP | Chưa thấy dòng phí. Phải xem Cost Analysis sau 24 giờ |
| Internet gateway | Không có dòng giá trên trang Always Free | Có, để VM ra Internet | Không tạo NAT Gateway |
| NAT Gateway | Không nằm trong danh sách miễn phí đã đọc | Không tạo | Dừng nếu console báo giá |
| Load balancer | 1 flexible 10 Mbps với tenancy từ 2020-12-15 | Không tạo. 10 Mbps chật cho relay video | 0 vì không tạo |
| Egress | 10 TB/tháng | Chưa đo | 0 dưới 10 TB |
| Logging free tier không credit | Tới 10 GB flow log/tháng nếu tenancy chỉ còn Always Free | Không bật VCN flow log lúc đầu | 0 |
| Email Delivery | 3.000 thư/tháng, cần sender đã duyệt | Không bật. Cổng 25 bị chặn mặc định | 0 |
| Monitoring | 500 triệu điểm ingest | Chưa bật agent OCI | 0 |
| Registry, CI cloud | Không dùng | Build trên VM | 0 |
| TURN | Không có dịch vụ TURN miễn phí riêng trên trang này | Tự chạy sau, chỉ khi xem 4G thất bại. Traffic tính vào 10 TB | 0 cho đến khi bật |
| Tailscale cá nhân | Ngoài OCI | Kênh điều khiển laptop–VM | 0 trong gói cá nhân. Không bật Funnel trả phí |
| DuckDNS + Let's Encrypt | Ngoài OCI | HTTPS điện thoại tin được | 0. Không mua tên miền |
| Laptop điện | Ngoài cloud | Node thứ hai | Không tính vào hóa đơn cloud |

Oracle thu hồi VM Always Free nếu trong 7 ngày cả ba điều kiện đều đúng: CPU phân vị 95 dưới 20%, mạng dưới 20%, và với A1 thì RAM dưới 20%. Ngưỡng RAM 20% của 12 GB là 2,4 GB. Stack dự kiến có thể vượt, nhưng chưa đo. Không thêm tiến trình đốt CPU để né thu hồi.

Ngân sách OCI là cảnh báo, không phải phanh cứng. Không nâng lên Pay As You Go. Không dùng credit trial để tạo shape trả phí. Hết trial, máy Always Free còn lại nếu không vượt hạn mức. Máy tạo bằng credit mà không thuộc Always Free sẽ bị lấy lại.

Trang chính thức cũng nói Chuncheon (South Korea North) không tạo được A1. Home region chọn một lần, không đổi. Chưa biết region nào hôm nay còn capacity.

## Sơ đồ máy

VM cloud, nhãn `homesentinel.io/node=cloud`:

- Ubuntu, K3s server, Traefik tắt
- Postgres 8 Gi, Redis 1 Gi, Kafka 8 Gi, đĩa local-path
- gateway, API (1 replica), Caddy cổng 80/443
- worker tối thiểu 1

Laptop, nhãn `homesentinel.io/node=laptop`:

- K3s agent
- worker thứ hai khi KEDA tăng
- Prometheus và Grafana từ `deploy/observability/`, chỉ nghe trên mạng Tailscale

Request CPU trên VM khoảng 0,5 core cho pod cộng phần dành cho K3s. Limit cộng lại lớn hơn 2 core là bình thường vì limit là trần, không phải phần giữ chỗ. Kafka heap giữ `-Xms128m -Xmx256m` như Compose.

Dừng nếu đĩa VM trên 80%, lag không giảm sau khi đã có 2 worker, hoặc Cost Analysis khác 0.

`lagThreshold: "50"` trong `keda.yaml` là núm khởi tạo, chưa hiệu chuẩn. Số 3 sự kiện/giây trong `docs/benchmark-vehicle-local.md` là máy Mac M1 ngày 2026-12-03, không phải VM này, không dùng làm kết quả cloud.

## Đợt 1 — bạn làm trên web, chưa tạo máy

Chạy trên trình duyệt của bạn. Không gửi mật khẩu, OTP, thẻ, nội dung `.env` vào chat.

1. Mở https://www.oracle.com/cloud/free/ và đăng ký Free Tier nếu chưa có tài khoản. Thẻ, nếu trang yêu cầu, bạn tự nhập. Không bấm Upgrade hoặc Pay As You Go.
2. Chọn home region một lần. Tránh South Korea North (Chuncheon). Chọn region gần bạn. Ghi lại tên region.
3. Đăng nhập Console. Góc trên, chọn đúng home region.
4. Menu **Governance & Administration** → **Tenancy Management** → **Limits, Quotas and Usage**.
5. Xem Compute, shape `VM.Standard.A1.Flex`: OCPU còn, RAM còn, số instance còn. Xem Block Volume còn bao nhiêu GB. Trừ mọi VM và boot disk đang có, kể cả máy Stopped.
6. Nếu console cho tạo budget mà không đòi nâng cấp: budget 1 USD, email của bạn, alert ở 1 USD. Nếu trang đòi nâng cấp, đóng trang đó.
7. Gửi lại cho tôi, chỉ các con số: home region, OCPU A1 còn, GB RAM còn, GB block còn, số instance A1 đang có, có tên miền riêng hay không, laptop có được làm node thứ hai không, đã có SMTP cổng 587 hay chưa. Không gửi mật khẩu SMTP.

Kỳ vọng: các số còn lại đủ 2 OCPU, 12 GB và ít nhất 50 GB block, và không có dòng giá. Nếu thiếu chỗ, dừng tạo máy và chuyển phương án dự phòng. Nếu có “out of host capacity” ở đợt sau, thử availability domain khác hoặc đợi. Không nâng cấp để lấy chỗ.

## Đợt 2 — tạo đúng một VM, chỉ sau khi đợt 1 đủ số

Console, vẫn ở home region.

1. **Compute** → **Instances** → **Create instance**.
2. Tên `homesentinel-a`.
3. Image: Ubuntu, bản có nhãn Always Free Eligible, aarch64. Không chọn Oracle Linux Cloud Developer.
4. Shape: **Ampere** → `VM.Standard.A1.Flex`. OCPU = 2. Memory = 12 GB. Nếu không nhập được hai số này, dừng.
5. Networking: tạo VCN mới chỉ khi chưa có. Subnet public. Gán public IPv4. Không tạo NAT Gateway. Không tạo Load Balancer.
6. Boot volume: 50 GB. Không bật backup trả phí. Không mã hóa bằng key HSM nếu trang báo giá.
7. Thêm SSH key: dán nội dung file `.pub` bạn tự tạo trên máy này. Không dán private key vào Console hay vào chat.

PowerShell, máy này:

```powershell
ssh-keygen -t ed25519 -f "$env:USERPROFILE\.ssh\homesentinel_a" -C "homesentinel-a"
Get-Content "$env:USERPROFILE\.ssh\homesentinel_a.pub"
```

Chỉ dòng `.pub` được dán vào Oracle.

Security list của subnet, ingress:

- TCP 22, nguồn là IP public hiện tại của máy bạn `/32`. Xem IP bằng cách bạn tự mở https://ifconfig.me . Không mở 22 cho `0.0.0.0/0`.
- TCP 80 và 443, nguồn `0.0.0.0/0`, chỉ khi sắp xin chứng chỉ.
- Không thêm 5432, 6379, 9092, 6443, 2375, 3478.

SSH từ PowerShell, sau khi instance Running:

```powershell
ssh -i "$env:USERPROFILE\.ssh\homesentinel_a" ubuntu@IP_PUBLIC
```

Kỳ vọng: đăng nhập được, `nproc` in `2`, `free -g` thấy khoảng 12 GB. Ghi `lscpu` có `aarch64`. Nếu `nproc` là 1, máy sai shape, dừng và tắt instance đó trước khi tạo máy khác.

Trên VM, firewall host:

```bash
sudo apt-get update
sudo apt-get install -y ufw
sudo ufw default deny incoming
sudo ufw default allow outgoing
sudo ufw allow from DIA_CHI_IP_CUA_BAN to any port 22 proto tcp
sudo ufw allow 80/tcp
sudo ufw allow 443/tcp
sudo ufw enable
sudo ufw status
```

## Đợt 3 — K3s và laptop

Cài Tailscale trên VM và trên Windows từ https://tailscale.com/download . Đăng nhập cùng một tài khoản cá nhân. Ghi Tailscale IP của VM, dạng `100.x.y.z`.

Trên VM, tải script K3s, đọc xong rồi mới chạy. Tắt Traefik vì Caddy sẽ giữ cổng 80/443. Không mở cổng 6443 trên security list.

```bash
curl -fsSL -o /tmp/k3s-install.sh https://get.k3s.io
less /tmp/k3s-install.sh
sudo INSTALL_K3S_EXEC="server --disable traefik --write-kubeconfig-mode 600 --tls-san TAILSCALE_IP" sh /tmp/k3s-install.sh
k3s --version
sudo k3s kubectl get node -o wide
```

Kỳ vọng: một node `Ready`, version in ra được ghi vào nhật ký. Chưa có số version cố định ở đây vì chưa cài.

Token agent nằm ở `/var/lib/rancher/k3s/server/node-token` trên VM. Không dán token vào chat. Trên laptop, agent join qua Tailscale IP và token đó. Laptop Windows không chạy K3s agent gốc. Cần một Linux nhỏ trên laptop (WSL Ubuntu hoặc một VM Linux local) làm agent. Máy này hiện chưa có bản WSL nào. Đợt join laptop dừng lại cho đến khi bạn cài Ubuntu trong WSL và nói tiếp.

Sau khi agent vào:

```bash
sudo k3s kubectl label node TEN_NODE_CLOUD homesentinel.io/node=cloud
sudo k3s kubectl label node TEN_NODE_LAPTOP homesentinel.io/node=laptop
sudo k3s kubectl get node --show-labels
```

Kỳ vọng: hai dòng `Ready`. Nếu chỉ một dòng, chưa được gọi là hai máy.

## Đợt 4 — secret, image, apply

Trên Windows, tại repo:

```powershell
powershell -NoProfile -File deploy\free\scripts\new-secrets.ps1
```

Script ghi `deploy\free\.env.cloud`, file này khớp `.gitignore`. Nó chỉ in tên biến. Sửa hai dòng `HOMESENTINEL_DOMAIN` và `ACME_EMAIL` trước khi bật Caddy. Để trống SMTP, TURN và Web Push. Web Push để trống thì tắt. Nếu điền một phần, API từ chối khởi động.

Copy file lên VM bằng `scp`. Trên VM:

```bash
sudo k3s kubectl -n homesentinel create secret generic homesentinel-env --from-env-file=/root/homesentinel.env
sudo install -d -m 700 /root/src
# giải nén mã nguồn đã loại .env, .git, .vscode, apk, data
cd /root/src
docker build -t homesentinel-app:free .
docker save homesentinel-app:free | sudo k3s ctr images import -
```

VM Ubuntu mặc định chưa có Docker. Cài Docker engine từ kho Ubuntu, hoặc dùng `nerdctl`/`buildah` có sẵn theo cách K3s của bạn, rồi import cùng tag `homesentinel-app:free`. Không `docker push` lên Docker Hub.

Apply phần dữ liệu và app, chưa Caddy, chưa KEDA:

```bash
sudo k3s kubectl apply -k /root/src/deploy/free/k3s
sudo k3s kubectl -n homesentinel delete job topic-init --ignore-not-found
sudo k3s kubectl apply -f /root/src/deploy/free/k3s/stack.yaml
sudo k3s kubectl -n homesentinel rollout status statefulset/postgres --timeout=180s
sudo k3s kubectl -n homesentinel rollout status statefulset/redis --timeout=180s
sudo k3s kubectl -n homesentinel rollout status statefulset/kafka --timeout=240s
sudo k3s kubectl -n homesentinel wait --for=condition=complete job/topic-init --timeout=240s
sudo k3s kubectl -n homesentinel get pod -o wide
```

Kỳ vọng: postgres, redis, kafka, gateway, api, worker đều `Running`, và `topic-init` `Completed`. `describe` của `home-events` in `PartitionCount: 12` và `ReplicationFactor: 1`. API vẫn 1 replica.

Kiểm health từ trong cụm, không từ Internet:

```bash
sudo k3s kubectl -n homesentinel exec deploy/api -- wget -qO- http://127.0.0.1:8080/api/health
```

Image chiseled có thể không có `wget`. Khi lệnh đó thiếu công cụ, dùng một pod tạm `curlimages/curl` trong namespace và gọi `http://api:8080/api/health`. Kỳ vọng JSON `status` là `ok`. Nếu `degraded`, dừng và xem log, không tăng replica.

## Đợt 5 — HTTPS

Chưa có tên miền thì dùng DuckDNS, không mua domain.

1. Bạn tạo hostname tại https://www.duckdns.org/ . Trỏ nó tới public IPv4 của VM.
2. Điền `HOMESENTINEL_DOMAIN` và `ACME_EMAIL` (đúng dạng `ban@example.com`, không thêm `mailto:`) vào secret. Tạo lại secret rồi restart Caddy sau này khi deployment đã có.
3. `sudo k3s kubectl apply -f deploy/free/k3s/caddy.yaml`

Caddy image chính thức không bind được cổng 80/443 khi chạy non-root. Manifest đặt `runAsUser: 0` chỉ cho container Caddy, trên node cloud. Container .NET không chạy root.

Từ điện thoại, mở `https://TEN.duckdns.org/api/health`. Chrome phải hết cảnh báo chứng chỉ. `PairingPayload.java` chỉ nhận `https`, không user/password, không path. `network_security_config.xml` cấm cleartext và tin CA hệ thống. `native-guard.js` từ chối `localhost`. Không tắt kiểm tra TLS.

Let's Encrypt giới hạn số lần cấp. Nếu fail, đọc log Caddy trước khi xóa hostname và thử lại.

## Đợt 6 — hai điện thoại

Redmi 8A và Xiaomi 14 cần cùng mở được URL HTTPS ở trên.

Android không bật camera khi `mailReady` hoặc `recipientConfigured` là false (`GuardService.java` dòng 146). Trên VM, SMTP để trống thì hai cờ này false. Bạn tự điền `GUARD_SMTP_*` vào secret trên server, cổng 587, không gửi mật khẩu vào chat. Người nhận cấu hình trong UI sau khi đăng nhập. Web Push vẫn tắt cho đến khi có cặp VAPID riêng.

Đăng nhập bằng user trong `.env.cloud`. Mật khẩu env chỉ có hiệu lực lúc user chưa tồn tại. Database đã khởi tạo sẽ không đổi mật khẩu theo file mới.

Ghép hai QR cho hai khu vực khác nhau, `front` và `gate` hoặc `back`. Bật xem trực tiếp trên từng máy, rồi trên web bấm **Xem trực tiếp khu vực đã chọn**. Thử Wi-Fi nhà trước. Sau đó một máy Wi-Fi, một máy 4G. Nếu 4G không có hình, mới cấu hình TURN trên VM và điền `LIVE_ICE_*`. Không mở cổng TURN trước bước đó. Không hứa video qua mọi NAT.

Thu hồi một máy trong UI. Máy đó phải nhận 401 ở `/api/guard/device/live` và không còn ghi answer.

## Đợt 7 — scale và đo

Cài KEDA theo https://keda.sh/docs/latest/deploy/ . Ghi version đã cài. Rồi:

```bash
sudo k3s kubectl apply -f deploy/free/k3s/keda.yaml
sudo k3s kubectl -n homesentinel get hpa,scaledobject
```

`minReplicaCount` 1, `maxReplicaCount` 2, cooldown 180 giây, fallback 1 replica nếu không đọc được lag. `offsetResetPolicy` là `earliest` cho khớp consumer. `scaleToZeroOnInvalidOffset` là false. `excludePersistentLag` là true để một partition kẹt không kéo thêm worker. Hai worker không chữa một camera chiếm một partition.

Chỉ dùng tenant test và sự kiện giả. `scripts/k8s_smoke.sh` dành cho kind local, không chạy vào cụm Oracle. `scripts/load_test.py` đăng nhập và gửi heartbeat giả. `scripts/provision_load_tenants.py` tạo household giả và đọc `.env` trên máy chạy script. `scripts/http_scale.js` là k6. Không chạy chúng khi có người đang dùng hệ thống. Không gửi email, push, hoặc ảnh thật trong lúc đo.

Trước, trong và sau mỗi bậc tải, ghi:

```bash
sudo k3s kubectl -n homesentinel get pod -o wide
sudo k3s kubectl -n homesentinel exec statefulset/kafka -- /opt/kafka/bin/kafka-consumer-groups.sh --bootstrap-server kafka:9092 --describe --group homesentinel-home-workers
```

Thêm tuổi outbox từ Postgres, đĩa `df -h`, và `kubectl top pod` nếu metrics-server có số. Không điền số khi lệnh không in ra. Dừng nếu đĩa trên 80%, pod bị OOM, hoặc Cost Analysis khác 0.

Một bài đo: nhiều camera rải đều, rồi một camera chiếm phần lớn. Xóa một worker pod, đợi pod mới, đối chiếu event id đã nhận, đã xử lý, bị trùng, còn chờ, hoặc vào dead-letter. Chưa chạy bài này.

## Lưu và khôi phục giả

`deploy/free/scripts/fake-restore.sh` tạo bảng `drill_restore`, dump, xóa dòng, restore, so marker, rồi xóa bảng. Không xóa volume. Chạy trên VM sau khi Postgres sẵn sàng. Chưa chạy.

Reboot VM là bài persistence thật: `sudo reboot`, đợi node Ready, xem pod và một dòng giả còn đó. Chưa làm.

## Rollback

Giữ image cũ bằng tag git sha trước khi import image mới. Rollback là trỏ lại deployment về tag cũ và `kubectl rollout undo`, không xóa PVC. Lệnh cụ thể phụ thuộc tag lúc build. Chưa có tag nào trên VM.

## Dừng mà giữ dữ liệu

Tắt instance trong Console bằng **Stop**. Không tích xóa boot volume. PVC nằm trên boot disk nên còn khi Start lại. Laptop tắt không xóa dữ liệu trên VM. Stopped vẫn chiếm boot volume trong 200 GB và vẫn chiếm một instance. OCPU-giờ của máy Stopped cần đối chiếu Cost Analysis. Chưa đo trên tenancy của bạn.

## Lệnh xóa vĩnh viễn

Không chạy các lệnh này trong triển khai thường. Chỉ khi bạn cố ý bỏ dữ liệu.

- Console: Terminate instance và tích xóa boot volume.
- `sudo k3s kubectl -n homesentinel delete pvc --all` xóa Postgres, Kafka, Redis và chứng chỉ.
- Xóa tenancy là việc của trang Oracle Account Management, không làm từ repo này.

## Chưa kiểm chứng

- Chưa có tài khoản OCI trên máy này, chưa có quota thật, chưa có VM, chưa có hai node.
- Chưa build image ARM64, chưa đối chiếu digest.
- Chưa chạy test .NET, JVM, JavaScript, health HTTPS, đăng nhập, hai điện thoại, reboot, benchmark, KEDA.
- `lagThreshold` 50 chưa được đo trên phần cứng này.
- Chi phí 0 đồng là suy từ trang Always Free cho đúng hạn mức. Hóa đơn thật chỉ có sau khi tài khoản tồn tại và Cost Analysis được xem.
