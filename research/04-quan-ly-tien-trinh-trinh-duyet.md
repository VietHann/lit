# 04 — Quản lý tiến trình trình duyệt

Đây là subsystem lõi của LiteLogin: biến một `BrowserProfile` thành một tiến trình Chromium độc lập, có proxy riêng, môi trường riêng, và vòng đời được giám sát.

## 1. Trạng thái profile

`ProfileRunStatus` (`Models/AppModels.cs:20-26`):

```mermaid
stateDiagram-v2
    [*] --> Ready
    Ready --> Starting: StartProfileAsync
    Starting --> Running: CDP port online
    Starting --> Ready: lỗi / kill
    Running --> Stopping: StopProfileAsync
    Stopping --> Ready: cleanup
    Running --> Ready: process exit (health timer)
```

UI hiển thị pill màu tương ứng (`Forms/MainForm.cs:712-733`).

## 2. Bắt đầu profile

`StartProfileAsync` (`Services/BrowserRunnerService.cs:88-280`):

```mermaid
flowchart TD
    A[EnsureAuthorizedForOperation] --> B{Đã có session?}
    B -->|có| Z[return]
    B -->|không| C[Chọn proxy từ rotation pool]
    C --> D[ResolveExecutable]
    D --> E{File tồn tại?}
    E -->|không| E1[throw FileNotFoundException]
    E -->|có| F[Tạo profileDir]
    F --> G[PatchProfileIdentityAndCleanExit]
    G --> H{Proxy enabled?}
    H -->|có| I{Geo cache < 30 phút?}
    I -->|không| J[ProxyChecker.CheckAsync]
    J --> K{Thành công?}
    K -->|không, chưa có cache| K1[throw — chặn mở để bảo vệ IP]
    K -->|có| L[ApplyTo + Save + patch lại profile]
    H -->|không| M
    I -->|có| M
    L --> M[ResolveEnvironmentOverrides]
    M --> N[Chọn proxyArg: direct / bridge / raw]
    N --> O[BuildLaunchArguments]
    O --> P[Process.Start]
    P --> Q[DisableProcessEcoQoS]
    Q --> R[Đăng ký session + Exited handler]
    R --> S[Chờ CDP port tối đa ~2.4s]
    S --> T{Cần CDP controller?}
    T -->|có| U[CdpEnvironmentController.StartAsync]
    T -->|không| V[Notify Running]
    U --> V
```

### 2.1. Vì sao phải check GeoIP trước khi mở

Nếu proxy bật và cache GeoIP cũ hơn 30 phút, app **kiểm tra lại proxy và lấy IP/timezone mới**. Nếu proxy chết và **chưa từng có cache**, app ném exception thay vì mở browser:

> “Đã tự động chặn mở trình duyệt để bảo vệ tài khoản không lộ IP gốc!” (`Services/BrowserRunnerService.cs:148-152`)

Đây là quyết định thiết kế đúng cho use case nuôi tài khoản: thà không mở còn hơn mở bằng IP thật.

### 2.2. Ba chế độ proxy khi launch

| Điều kiện | `proxyArg` | Cơ chế |
|---|---|---|
| Có direct MV3 extension | `http://<upstream-host>:<port>` | Chromium nối trực tiếp proxy, auth do extension `webRequestAuthProvider` xử lý |
| Có auth nhưng không dùng extension | `http://127.0.0.1:<LocalPort>` | `LocalProxyBridge` chèn `Proxy-Authorization` |
| Không auth | `<scheme>://<host>:<port>` | Chromium tự nối |

Xem chi tiết ở `05-proxy-engine.md`.

### 2.3. `needsCdpController`

Controller được bật khi **một trong** các điều kiện (`Services/BrowserRunnerService.cs:181-184`):

- không phải engine fingerprint native;
- có spoof dấu vân tay;
- có custom UA;
- có direct proxy auth extension.

Mục đích: đảm bảo timezone/locale/fingerprint được áp dụng **trước khi trang đầu tiên chạy JS**.

### 2.4. Trì hoãn URL

Nếu cần CDP controller và URL đầu tiên không rỗng, app mở `about:blank` trước rồi mới `Page.navigate` từ CDP (`Services/BrowserRunnerService.cs:190-206`, `Services/CdpEnvironmentController.cs:307-330`). Nhờ vậy script chống dấu vân tay được cài trước navigation → trang web không kịp đọc giá trị thật.

## 3. Tham số khởi chạy

`BuildLaunchArguments` (`Services/BrowserRunnerService.cs:361-493`) sinh danh sách argument có chủ đích:

### 3.1. Nhóm cơ bản

| Argument | Mục đích |
|---|---|
| `--user-data-dir=<profileDir>` | cô lập hoàn toàn dữ liệu |
| `--profile-directory=Default` | dùng profile con `Default` |
| `--remote-debugging-port=<port>` | CDP |
| `--no-first-run`, `--no-default-browser-check` | bỏ wizard |
| `--disable-popup-blocking` | cho tool automation |
| `--disk-cache-size=268435456` | cache 256 MB |
| `--new-window` | mở cửa sổ mới |

### 3.2. Nhóm chống “ngủ” và tăng hiệu năng

```
--disable-backgrounding-occluded-windows
--disable-renderer-backgrounding
--disable-background-timer-throttling
--enable-features=ParallelDownloading
--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,UseEcoQoSForBackgroundProcess
```

Mục tiêu: cửa sổ bị che khuất vẫn chạy full speed — quan trọng khi nuôi nhiều profile cùng lúc. Ngoài ra `DisableProcessEcoQoS` gọi `SetProcessInformation(ProcessPowerThrottling)` để tắt EcoQoS (`Services/BrowserRunnerService.cs:837-852`).

### 3.3. Nhóm fingerprint

- Với engine fingerprint: `--fingerprint-brand=Chrome`, `--timezone=<IANA>` (`:391-402`).
- Với Chrome/Edge thường: `--disable-blink-features=AutomationControlled` (`:403-406`).

Chú thích trong code giải thích vì sao **không** dùng `--fingerprint=<seed>`:

> “Fingerprint-Chromium 150's C++ `--fingerprint=<seed>` flag causes a renderer segfault (Crashpad_NotConnectedToHandler) on TikTok webmssdk login pages” (`:323-325`)

Đây là kiến thức vận hành rất cụ thể, được self-test xác nhận (`Testing/SelfTestRunner.cs:466-469`).

### 3.4. Nhóm locale

- `--window-size=W,H`, `--window-name=<name>` (`:408-415`).
- `--lang=<primary>`, `--accept-lang=<clean>` — **loại bỏ `;q=`** trước khi truyền (`:417-428`) để `navigator.languages` không lộ quality weights.

### 3.5. Nhóm chống leak

- `--webrtc-ip-handling-policy=disable_non_proxied_udp` + `--force-webrtc-ip-handling-policy` (`:435-439`).
- `--disable-quic` khi có proxy (`:452-453`) — ép toàn bộ lưu lượng qua TCP proxy, tránh QUIC UDP đi thẳng.

### 3.6. Proxy bypass

Danh sách bypass (`:451`) chỉ mở loopback và các host upload TOS của TikTok:

```
<-loopback>;
tos-*.tiktokcdn.com; tos-*.tiktokcdn-us.com; tos-*.tiktokcdn-eu.com; tos-*.tiktokcdn-kr.com;
tos-*.byteoversea.com; tos-*.ibyteimg.com; tos-*.tiktokv.com; tos-*.tiktokv-us.com; tos-*.tiktokv-eu.com;
*-up.tiktokcdn.com; *-up.tiktokcdn-us.com; *-up.tiktokcdn-eu.com; *-tos.tiktokcdn.com
```

Logic: traffic tài khoản/nội dung đi qua proxy; traffic upload file tĩnh đi thẳng để tận dụng băng thông. Đây là lựa chọn có chủ đích nhưng cũng là **điểm lệch fingerprint** (một số request đi IP thật).

### 3.7. Extension

Gộp 3 nguồn, loại trùng bằng `HashSet` (`:456-475`):

1. Extension proxy auth nội bộ (`_ll_proxy_auth`).
2. Extension dùng chung bật `EnabledForAll`.
3. Extension riêng của profile.

Chỉ thư mục có `manifest.json` mới được thêm (`IsValidExtensionFolder`, `:553-558`).

## 4. Patch profile trước khi mở

`PatchProfileIdentityAndCleanExit` (`:560-728`) sửa 3 file JSON của Chromium:

### 4.1. `Local State`

- `profile.info_cache.Default.name = "<Tên> [<Country>]"`.
- Tắt profile picker.
- Tạo entry `_ll_badge` để thanh avatar luôn hiện tên.
- Tăng `net.max_connections_per_proxy = 192`, `max_connections_per_proxy_for_websocket = 64` (`:618-623`).

Điểm tinh tế: chỉnh giới hạn socket **trong Local State** thay vì policy registry, nên không hiện banner “Managed by your organization”.

### 4.2. `Default/Preferences`

- `profile.exit_type = "Normal"`, `exited_cleanly = true` → tránh “restore pages?”.
- `net.network_prediction_options = 0`.
- `bookmark_bar.show_on_all_tabs = true`.

### 4.3. `Default/Bookmarks`

- Xoá badge LiteLogin cũ (theo `meta_info.litelogin_badge == "1"`).
- Chèn 2 bookmark: `🎛 <Tên>` trỏ tới `StartupUrl` (mặc định TikTok Studio) và `🎬 TikTok Studio`.
- Xoá `checksum` để Chromium tự tính lại, tránh reset bookmark (`:723-725`).

Đây là “ảo giác thương hiệu” (branding) chứ không phải bảo mật; nhưng nó giải thích vì sao người dùng thấy tên profile ngay trên toolbar.

## 5. Giám sát và dừng

### 5.1. Health timer

`System.Threading.Timer` chu kỳ **2 giây** (`:39`). `CheckRunningSessionsCallback` (`:778-805`):

- bỏ qua session đang `Stopping`;
- kiểm tra `HasExited`;
- nếu process chết, thử thêm `IsDebugPortAliveAsync` (phòng trường hợp process cha thoát nhưng Chromium còn sống);
- nếu chết thật → `CleanupExitedSessionAsync` xoá session + phát `Ready`.

### 5.2. Dừng mềm

`StopProfileAsync` (`:730-767`) theo thứ tự:

1. Dispose CDP controller.
2. `TryGracefulCloseBrowserAsync` qua CDP `Browser.close` — cho Chromium ghi cookie/session sạch.
3. Chờ tối đa 5 giây.
4. `CloseMainWindow` + chờ 1,2 giây.
5. `Kill(entireProcessTree: true)`.

Thứ tự này giảm mạnh rủi ro mất cookie so với kill ngay.

### 5.3. Dừng tất cả

`StopAllProfilesAsync` dùng `Parallel.ForEachAsync` (`:769-776`) — dừng song song, phù hợp khi hết hạn license hoặc bị thu hồi từ xa.

## 6. Cửa sổ và sắp xếp

`WindowArrangerService.ArrangeBrowserWindows` (`Services/WindowArrangerService.cs:37-88`):

1. `EnumWindows`, lọc cửa sổ visible, có title, thuộc PID mục tiêu, class bắt đầu bằng `Chrome_WidgetWin_`.
2. Tính lưới: `cols = ceil(sqrt(n))` hoặc số cột người dùng chọn; `rows = ceil(n/cols)`.
3. Mỗi ô `>= 360x300`.
4. `ShowWindow(SW_RESTORE)` + `SetWindowPos` + `SetForegroundWindow`.

Giới hạn: dùng `Screen.PrimaryScreen` nên luôn xếp trên màn hình chính, không hỗ trợ multi-monitor.

## 7. Phát hiện trình duyệt

`BrowserDetector` (`Services/BrowserDetector.cs`):

- `DetectInstalledBrowsers` trả `(chrome, edge)`.
- `FindFingerprintChromium` tìm bản đóng gói riêng.
- `ResolveExecutable(profile, settings)` chọn theo `BrowserType`; `Custom` dùng `CustomBrowserPath`.
- Registry: đọc `App Paths\chrome.exe` / `msedge.exe` (`:72+`).

Thứ tự ưu tiên giúp app vẫn chạy trên máy chỉ có Edge.

## 8. Đánh giá

**Mạnh:** vòng đời rõ, graceful close, health timer kép (process + CDP), chặn mở khi proxy chết, patch profile tinh vi, giảm background throttling.

**Yếu / rủi ro:**

- `--window-name` không phải flag chuẩn của Chrome; có thể bị bỏ qua.
- Bypass TOS làm lộ IP thật cho một phần request upload — cần cân nhắc theo mô hình mối đe dọa.
- Health timer 2 giây là polling; với hàng trăm profile sẽ tốn CPU nhẹ.
- `PatchProfileIdentityAndCleanExit` ghi file trực tiếp, không atomic; nếu app crash giữa chừng có thể để lại `Preferences` hỏng (Chromium thường tự phục hồi).
