# 05 — Proxy engine

LiteLogin có ba thành phần proxy độc lập:

1. **`ProxyConfig.TryParse`** — parser đa định dạng.
2. **`ProxyChecker`** — kiểm tra sống/chết + GeoIP + phát hiện datacenter.
3. **`LocalProxyBridge`** — relay loopback để chèn authentication cho Chromium.

Cộng thêm **direct MV3 auth extension** để loại bỏ hoàn toàn hop loopback khi có thể.

## 1. Parser proxy

`ProxyConfig.TryParse(input, defaultProtocol, out result)` (`Models/AppModels.cs:110-170`) hỗ trợ:

| Định dạng | Ví dụ | Ghi chú |
|---|---|---|
| `scheme://user:pass@host:port` | `socks5://myuser:mypass@45.10.20.30:1080` | scheme ghi đè protocol |
| `host:port:user:pass` | `103.1.2.3:8080:admin:secret` | password chứa `:` vẫn được ghép lại |
| `host:port` | `118.70.11.22:3128` | dùng protocol mặc định |
| `http://…`, `https://…` | | ép `Http` |
| `socks5://…`, `socks://…` | | ép `Socks5` |

Chi tiết đáng chú ý:

- `atIdx = s.LastIndexOf('@')` (`:133`) — chọn `@` cuối cùng, nên password có thể chứa `@`.
- Password dạng `host:port:user:pass:extra` được ghép bằng `string.Join(':', parts.Skip(3))` (`:164`) — hỗ trợ password chứa dấu `:`.
- Username/password được `Uri.UnescapeDataString` (`:147-148`) — hỗ trợ ký tự đặc biệt encode URL.

`BulkProxyUpdateForm` còn chuẩn hoá thêm format GenLogin có ngoặc nhọn và separator `|`/tab (`Forms/BulkProxyUpdateForm.cs:360-363`):

```csharp
raw.Replace("{","").Replace("}","").Replace('|',':').Replace('\t',':')
```

## 2. `ProxyChecker`

`CheckAsync` (`Services/ProxyRelayService.cs:812-929`):

```mermaid
flowchart TD
    A{proxy.IsEnabled?} -->|không| X[fail: chưa cấu hình]
    A -->|có| B[Tạo WebProxy + credential]
    B --> C[GET ip-api.com/json fields=...]
    C -->|status=success| D[Parse IP/country/city/tz/lat/lon/isp/hosting]
    D --> E[Kết quả success]
    C -->|lỗi/timeout| F[Fallback GET ipinfo.io/json]
    F -->|có ip| G[Parse + IsKnownDatacenterIsp]
    F -->|lỗi| H[fail: exception message]
```

Thông số:

- `ConnectTimeout = 10s`, `HttpClient.Timeout = 12s` (`:830-835`).
- UA giả Chrome 131 (`:836`).
- `LatencyMs` đo bằng `Stopwatch` quanh request.
- `hosting` lấy từ ip-api; nếu false vẫn kiểm tra thêm danh sách ISP datacenter (`:854-856`, `:938+`).
- `ApplyTo` (`:27-47`) copy toàn bộ kết quả vào `ProxyConfig.LastKnown*`, kèm `LastCheckedAt`.

**Hạn chế:** dùng HTTP cho ip-api (gói free), nên kết quả có thể bị ISP can thiệp; fallback HTTPS ipinfo giảm rủi ro nhưng không có trường `hosting` chuẩn.

## 3. `LocalProxyBridge`

### 3.1. Vì sao cần bridge

Chromium nhận `--proxy-server=http://127.0.0.1:<port>` nhưng **không hỗ trợ nhập user/pass proxy qua command line**. Bridge làm nhiệm vụ:

1. Nhận kết nối từ Chromium.
2. Đọc HTTP request header.
3. Chèn `Proxy-Authorization: Basic ...` (HTTP) hoặc thực hiện SOCKS5 greeting + RFC1929 auth (SOCKS5).
4. Chuyển tiếp hai chiều.

### 3.2. Khởi tạo

`LocalProxyBridge` (`:88-130`):

- Clone `ProxyConfig`.
- Cache sẵn header Basic (`:97-98`) và packet SOCKS5 auth (`:100-112`).
- `TcpListener` trên `127.0.0.1:0` → port ngẫu nhiên (`:119-121`).
- Timer prune mỗi 3 giây (`:122`).
- Nếu `prewarmOnStart` → bắt đầu làm ấm pool (`:125-129`).

### 3.3. Warm pool

Hằng số (`:52-54`):

```csharp
MaxIdlePoolSize = 4
MaxIdleAgeMs = 10_000
ActiveReplenishWindowMs = 30_000
```

`WarmSingleUpstreamAsync` (`:242-285`):

- Tạo `TcpClient` với `NoDelay` + keepalive.
- Timeout 8 giây.
- Nếu SOCKS5: **auth trước** (`AuthenticateSocks5Async`) để tiết kiệm 2 RTT quốc tế khi có request thật.
- Đẩy vào `ConcurrentQueue` nếu chưa đủ 4.

`PruneAndReplenishPool` (`:211-240`): loại socket cũ/quá 10 giây, bổ sung nếu đang trong cửa sổ hoạt động 30 giây.

`TryCheckoutWarmUpstream` (`:194-210`): lấy socket, kiểm tra healthy, nếu lỗi thì bỏ.

Điểm mấu chốt: **0-RTT checkout** cho CONNECT — self-test kiểm chứng (`Testing/SelfTestRunner.cs:701-783`).

### 3.4. Socket tuning

`ConfigureSocketKeepAlive` (`:132-146`) có comment rất đáng chú ý:

> “CRITICAL: NEVER set Socket.ReceiveBufferSize / SendBufferSize explicitly! On Windows (tcpip.sys), explicit SO_RCVBUF / SO_SNDBUF disables TCP Window Auto-Tuning and clamps high-RTT (JP/KR/US) throughput to 256KB / RTT (~24 Mbps instead of 65+ Mbps).”

Đây là tối ưu đúng và ít người biết: chỉ bật `NoDelay` và keepalive, để OS tự autotune window.

### 3.5. Xử lý request

`HandleClientAsync` (`:312-358`):

1. Đọc HTTP header tối đa 10 giây.
2. Parse request line.
3. Nếu `CONNECT` tới host TOS upload → đi thẳng, không qua proxy (`:338-342`).
4. HTTP proxy → `ForwardViaHttpProxyAsync`.
5. SOCKS5 → `ForwardViaSocks5ProxyAsync`.

### 3.6. HTTP path

`ForwardViaHttpProxyAsync` (`:407-465`):

- `InjectProxyAuth` thay header (xem dưới).
- Với `CONNECT`: thử **warm pool** trước; nếu socket chết giữa đường thì fallback tạo socket mới (`:413-449`).
- Tạo `TcpClient`, `ConnectUpstreamAsync` (timeout 15 giây), ghi header, pump hai chiều.

`InjectProxyAuth` (`:467-489`):

- Loại `Proxy-Authorization` cũ nếu upstream có auth (tránh gửi sai).
- Với request HTTP thường (không CONNECT), ép `Connection: close` để đơn giản hoá vòng đời.
- Thêm header Basic đã cache.

### 3.7. SOCKS5 path

`ForwardViaSocks5ProxyAsync` (`:491-568`):

- Parse đích từ request line.
- Với HTTP thường: chuyển request-line tuyệt đối thành relative path (`:598`), đổi `Proxy-Connection` thành `Connection`.
- `AuthenticateSocks5Async` (`:609-631`): gửi greeting `0x05 0x02 0x00 0x02` nếu có auth; đọc method; gửi RFC1929 packet; kiểm tra status.
- `SendSocks5ConnectCommandAsync` (`:633-671`): **dùng domain name (ATYP=0x03) để DNS resolve tại proxy**, chống DNS leak.
- Đọc reply và bỏ qua địa chỉ bind tương ứng ATYP.

### 3.8. Pump hai chiều

`PumpBidirectionalAsync` (`:755-784`) chạy hai `PumpHalfAsync`, dùng `Socket` để shutdown chiều khi một bên đóng. Điều này giải phóng socket upstream nhanh khi client abort — self-test yêu cầu < 800ms (`Testing/SelfTestRunner.cs:514-578`).

## 4. Direct MV3 proxy auth

Khi engine là Fingerprint-Chromium và proxy là HTTP có auth, LiteLogin **không dùng bridge** mà tạo extension MV3 tạm:

`PrepareDirectProxyAuthExtension` (`Services/BrowserRunnerService.cs:495-551`):

```
<profileDir>/_ll_proxy_auth/
├── manifest.json   (MV3, permissions: webRequest, webRequestAuthProvider)
└── bg.js           (onAuthRequired → trả username/password)
```

`bg.js` có chống lặp:

```js
const n = (tried.get(details.requestId) || 0) + 1;
if (n > 2) return { cancel: true };
return { authCredentials: { username: U, password: P } };
```

Lợi ích: **không có hop loopback**, Chromium nối trực tiếp proxy, giữ TCP window autotuning và giảm latency. Đây là lý do `proxyArg` là `http://<upstream>` thay vì `127.0.0.1` (`Services/BrowserRunnerService.cs:163-168`).

Giới hạn: chỉ áp dụng cho HTTP proxy; SOCKS5 có auth vẫn phải dùng bridge (vì MV3 `webRequestAuthProvider` không xử lý SOCKS auth).

## 5. Bypass TOS upload

Hai nơi định nghĩa cùng logic:

- `--proxy-bypass-list` cho Chromium (`Services/BrowserRunnerService.cs:451`).
- `IsStatelessTosUploadHost` cho bridge (`Services/ProxyRelayService.cs:360-385`).

Điều kiện:

- port **phải là 443**;
- host bắt đầu `tos-` và kết thúc bằng một trong các domain TikTok CDN/byteoversea;
- hoặc kết thúc `-up.tiktokcdn*` / `-tos.tiktokcdn.com`.

Khi khớp, bridge mở kết nối trực tiếp và giả `200 Connection Established` (`:387-405`).

**Đánh giá rủi ro:** đây là lựa chọn tối ưu tốc độ upload nhưng làm một phần traffic đi IP thật. Với mục tiêu “không lộ IP gốc”, cần xác nhận lại chính sách: các host này chỉ phục vụ upload tĩnh, không gắn với account? Nếu có cookie/session trong request thì vẫn có thể tương quan. Đây là điểm cần chủ phần mềm quyết định.

## 6. Rotation pool

`BrowserProfile.ProxyRotationPoolIds` + `ProxyRotationIndex` (`Models/AppModels.cs:210-215`).

`StartProfileAsync` (`Services/BrowserRunnerService.cs:95-108`):

```csharp
int idx = profile.ProxyRotationIndex % poolIds.Count;
var nextId = poolIds[idx];
var poolProxy = _storage.Db.SavedProxies.FirstOrDefault(p => p.Id == nextId);
if (poolProxy != null) {
    profile.Proxy = poolProxy.Proxy.Clone();
    profile.ProxyRotationIndex = (idx + 1) % poolIds.Count;
    _storage.Save();
}
```

Nhờ lưu index, round-robin **sống sót qua restart**. Khi người dùng gán proxy thủ công qua bulk form, pool bị xoá (`Forms/BulkProxyUpdateForm.cs:568-570`).

## 7. Gán proxy hàng loạt

`BulkProxyUpdateForm` (`Forms/BulkProxyUpdateForm.cs`) có 4 chế độ (`:116-122`):

| Mode | Hành vi |
|---|---|
| 0 | Mỗi dòng proxy gán lần lượt; có wrap-around |
| 1 | Dùng chung proxy dòng 1 cho tất cả |
| 2 | Lấy từ `SavedProxies` theo vòng |
| 3 | Xoá proxy → Direct |

`BuildAssignments` (`:323-401`) là hàm thuần (pure) → dễ test. Preview grid cập nhật theo từng thay đổi text (`:177`).

`TestPreviewProxiesAsync` (`:448-514`) kiểm tra song song **8 luồng** (`MaxDegreeOfParallelism = 8`), cập nhật UI qua `BeginInvoke`.

`ApplyProxyUpdatesAsync` (`:516-600`):

- Nếu bật auto-geo: kiểm tra song song, đếm fail; nếu có fail hỏi người dùng có tiếp tục.
- Gán proxy, xoá rotation pool.
- Tuỳ chọn lưu vào `SavedProxies` (dedupe theo host+port+username, `:575-586`).
- `Save()`.

## 8. Đánh giá

**Mạnh:** parser linh hoạt, warm pool 0-RTT, SOCKS5 remote DNS, không phá TCP autotuning, direct MV3 loại hop, xử lý abort sạch.

**Yếu:**

- `ProxyChecker` phụ thuộc dịch vụ ngoài (ip-api/ipinfo) — không có cache offline cho GeoIP.
- Bypass TOS là điểm lệch IP có chủ đích, cần review theo mục tiêu ẩn danh.
- Bridge chỉ hỗ trợ HTTP/1.1; không có xử lý HTTP/2 đặc thù (Chromium tự negotiate qua CONNECT nên thực tế ổn).
- Không có giới hạn số kết nối đồng thời trong bridge; một profile bị nhiễm độc có thể mở nhiều socket.
