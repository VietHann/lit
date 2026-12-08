# 12 — Hiệu năng và tối ưu

## 1. Mục tiêu hiệu năng

LiteLogin công bố “siêu nhẹ” và “0 MB trình duyệt rác đi kèm” (`Forms/MainForm.cs:1094`). Cụ thể:

- **RAM app**: mục tiêu dưới ~100 MB cho hàng chục profile.
- **CPU**: gần như idle khi không mở browser.
- **Latency mở profile**: ưu tiên cảm giác “bấm là mở”.
- **Throughput proxy**: không để bridge loopback làm nghẽn.

## 2. RAM footprint

### 2.1. Đo lường

- Footer hiển thị `Process.GetCurrentProcess().WorkingSet64` mỗi 3 giây (`Forms/MainForm.cs:2081-2086`).
- Self-test 7 khởi tạo `MainForm` offscreen và đo WorkingSet (`Testing/SelfTestRunner.cs:364-387`).
- `SelfTestRunner` import `EmptyWorkingSet` (`:15`) để trim bộ nhớ sau test.

### 2.2. Chiến lược giảm RAM

| Biện pháp | Tác động |
|---|---|
| Không nhúng Chromium | tiết kiệm hàng trăm MB |
| Chỉ giữ metadata profile trong RAM | DB JSON nhỏ |
| `DoubleBuffered` + custom painting | tránh tạo control con cho mỗi cell |
| Timer 1 giây nhưng chỉ cập nhật RAM mỗi 3 giây | giảm cấp phát |
| `Process` được `using` | giải phóng handle |
| Không cache ảnh/font động | ít GDI object |

### 2.3. Điểm có thể tối ưu

- `DataGridView` bind toàn bộ profile: với 5.000 profile, việc `RefreshProfilesGrid` dựng lại row sẽ chậm. Chưa có virtual mode.
- `UpdateFooterTelemetry` chạy mỗi giây kể cả khi form ẩn xuống tray — có thể dừng timer khi `!Visible`.

## 3. CPU

### 3.1. Timer

| Timer | Chu kỳ | Mục đích |
|---|---|---|
| `_ramTimer` | 1 s | footer telemetry, license check |
| `_healthTimer` | 2 s | kiểm tra process browser còn sống |
| prune pool | 3 s | loại socket cũ |
| compat port | 4 s | thử bind 55550 |
| network clock | 180 s | đồng bộ giờ |
| heartbeat | 20 s | blocklist |

Với 1 profile, tổng tải timer không đáng kể. Với 200 profile, `_healthTimer` duyệt 200 entry mỗi 2 giây — vẫn rẻ vì chỉ kiểm tra `HasExited`.

### 3.2. Chống throttling của Chromium

Đây là tối ưu quan trọng nhất cho use case “nuôi nhiều cửa sổ ẩn”:

```
--disable-backgrounding-occluded-windows
--disable-renderer-backgrounding
--disable-background-timer-throttling
--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,UseEcoQoSForBackgroundProcess
```

Cộng thêm `DisableProcessEcoQoS` (`Services/BrowserRunnerService.cs:837-852`) gọi:

```csharp
SetProcessInformation(hProcess, ProcessPowerThrottling,
    PROCESS_POWER_THROTTLING_STATE { EXECUTION_SPEED = EXCLUSIVE });
```

Nếu không tắt EcoQoS, Windows sẽ hạ xung CPU cho process background → tab “ngủ” và tool automation timeout.

### 3.3. Giới hạn kết nối

`PatchProfileIdentityAndCleanExit` tăng trong `Local State`:

```
net.max_connections_per_proxy = 192
net.max_connections_per_proxy_for_websocket = 64
```

Mặc định Chromium thấp hơn nhiều; với TikTok Studio upload song song, 192 giúp tránh xếp hàng. Việc đặt trong `Local State` thay vì policy registry tránh banner “Managed by your organization”.

## 4. Độ trễ mở profile

Chuỗi tối ưu:

1. **Warm pool proxy** (`LocalProxyBridge`): socket đã CONNECT/auth sẵn, checkout 0-RTT (`Services/ProxyRelayService.cs:194-285`).
2. **Direct MV3 auth**: bỏ hop loopback khi proxy HTTP có auth (`Services/BrowserRunnerService.cs:163-168`, `495-551`).
3. **Cache GeoIP 30 phút**: không gọi ip-api mỗi lần mở.
4. **Patch profile offline**: chỉ sửa 3 file JSON nhỏ.
5. **Không chờ CDP lâu**: tối đa ~2,4 giây (`:190-206`), nếu không có thì vẫn mở.

### 4.1. Đo lường

Self-test 13 kiểm chứng warm pool checkout; self-test 12 kiểm chứng teardown nhanh. Không có benchmark end-to-end “thời gian từ click tới tab load xong” — đây là thiếu sót nếu muốn tối ưu tiếp.

## 5. Throughput proxy

### 5.1. Không phá TCP autotuning

Comment trong `Services/ProxyRelayService.cs:132-146` là điểm kỹ thuật quan trọng nhất của toàn bộ proxy engine:

> Trên Windows, đặt `SO_RCVBUF`/`SO_SNDBUF` thủ công sẽ **tắt TCP Window Auto-Tuning**, giới hạn throughput high-RTT xuống ~24 Mbps thay vì 65+ Mbps.

LiteLogin chỉ bật `NoDelay` + keepalive. Đây là lựa chọn đúng và ít người làm.

### 5.2. SOCKS5 remote DNS

`SendSocks5ConnectCommandAsync` dùng `ATYP=0x03` (domain) để proxy resolve DNS (`:633-671`). Lợi ích:

- không DNS leak;
- giảm latency (resolve gần proxy hơn);
- tránh DNS poisoning từ ISP.

### 5.3. Pump hai chiều

`PumpBidirectionalAsync` (`:755-784`) dùng `Socket.Shutdown` để đóng từng chiều, giải phóng upstream ngay khi client abort. Self-test yêu cầu < 800 ms.

### 5.4. Bypass upload TOS

Traffic upload file tĩnh (`tos-*.tiktokcdn.com`) đi thẳng, không qua proxy (`Services/BrowserRunnerService.cs:451`, `Services/ProxyRelayService.cs:360-405`). Mục tiêu: tận dụng băng thông thật cho upload lớn, tránh nghẽn proxy.

**Trade-off:** một phần request đi IP thật. Cần đánh giá lại theo mô hình mối đe dọa (xem `12-rui-ro-va-gioi-han.md`).

## 6. I/O và lưu trữ

### 6.1. Ghi DB

- Mỗi thao tác CRUD gọi `Save()` → ghi toàn bộ JSON.
- Với 1.000 profile, file có thể vài MB; ghi lại toàn bộ mỗi lần sửa Notes là lãng phí.
- Chưa có debounce/coalesce.

**Đề xuất:** debounce 500 ms cho các thao tác UI, hoặc tách metadata nhẹ khỏi dữ liệu nặng.

### 6.2. Dọn cache

`CleanProfileCache` xoá đúng 15 thư mục, trả về số byte. Với profile lớn (vài GB cache), thao tác này chặn UI nếu chạy trên thread chính. Hiện tại `CleanSelectedCaches` chạy đồng bộ trong `MainForm` → có thể treo vài giây.

### 6.3. ZIP export

Nén `SmallestSize` — chậm hơn `Fastest` nhưng file nhỏ hơn. Với vài GB dữ liệu, export có thể mất phút và chặn UI. Chưa có progress cancellation đầy đủ.

## 7. Khởi động

Chuỗi khởi động có 2 điểm chặn:

1. `SyncNetworkClockAsync` — **fire-and-forget** (`Program.cs:64`), không chặn.
2. `CheckRemoteAuthorizationAsync` — **await** (`Program.cs:76`), có timeout ngầm qua `HttpClient` (mặc định 100 giây nếu không cấu hình!).

> **Rủi ro:** nếu `LicenseServerUrl` trỏ tới host không phản hồi, app có thể treo ở màn hình khởi động tới khi timeout. Cần đặt `Timeout` ngắn (3–5 s) cho heartbeat lúc start.

## 8. Đánh giá tổng hợp

| Khía cạnh | Điểm | Ghi chú |
|---|---|---|
| RAM app | Tốt | không kèm Chromium |
| CPU idle | Tốt | timer rẻ |
| Latency mở profile | Tốt | warm pool + direct MV3 |
| Throughput proxy | Rất tốt | giữ autotuning, remote DNS |
| Khả năng mở rộng số profile | Trung bình | DataGridView + JSON monolithic |
| I/O | Trung bình | ghi toàn file mỗi thay đổi |
| Khởi động khi mạng lỗi | Yếu | heartbeat có thể treo |

## 9. Đề xuất tối ưu ưu tiên

1. Đặt `Timeout = 5s` cho heartbeat lúc khởi động.
2. Debounce `Save()` cho thao tác UI.
3. Virtual mode cho `DataGridView` khi > 500 profile.
4. Dừng `_ramTimer` khi form ẩn xuống tray.
5. Chạy dọn cache/export ZIP trên background thread có progress + cancel.
6. Thêm benchmark “click → tab ready” vào self-test.
