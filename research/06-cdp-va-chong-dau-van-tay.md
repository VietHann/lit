# 06 — CDP: điều khiển môi trường và chống dấu vân tay

## 1. Vì sao dùng CDP thay vì extension

LiteLogin cần can thiệp **trước khi JavaScript của trang chạy**. Có ba cách phổ biến:

| Cách | Ưu | Nhược |
|---|---|---|
| Extension content script `document_start` | đơn giản | thứ tự注入 không đảm bảo; dễ bị trang phát hiện extension; không sửa được worker |
| Patch binary Chromium | mạnh nhất | phải build browser riêng, nặng |
| **CDP `Page.addScriptToEvaluateOnNewDocument`** | chạy trước mọi script trang, áp dụng cả iframe/worker | cần bật `--remote-debugging-port`, có thể bị site dò |

LiteLogin chọn CDP và **chỉ bật debug port khi thực sự cần** (`needsCdpController`, `Services/BrowserRunnerService.cs:181-184`). Với Fingerprint-Chromium dùng cờ native `--fingerprint-brand`/`--timezone` thì không cần JS injection (`NativeCppHandled`).

## 2. Kiến trúc `CdpEnvironmentController`

```
CdpEnvironmentController
├── StartAsync()                       # kết nối lần đầu + spawn supervisor
├── ConnectAndInitializeOnceAsync()    # GET /json/version → WS → Target.setAutoAttach
├── SupervisorLoopAsync()              # phát hiện mất kết nối → reconnect
├── ReceiveLoopAsync()                 # đọc message, dispatch Target.attachedToTarget
├── ConfigureAttachedSessionAsync()    # mỗi target mới: emulation + inject script
├── ApplyEmulationCommandsAsync()      # timezone / locale / UA
├── InjectWindowFingerprintScriptAsync()
├── InjectWorkerFingerprintScriptAsync()
└── NavigateInitialAsync()             # Page.navigate sau khi script đã cài
```

### 2.1. Auto-attach mọi target

`ConnectAndInitializeOnceAsync` (`:79-112`) gửi:

```json
{ "method": "Target.setAutoAttach",
  "params": { "autoAttach": true, "waitForDebuggerOnStart": true, "flatten": true } }
```

`waitForDebuggerOnStart=true` là điểm mấu chốt: target mới **dừng lại trước khi chạy JS**, chờ controller cấu hình xong mới `Runtime.runIfWaitingForDebugger`. Nhờ vậy không có “khe thời gian” để trang đọc giá trị thật.

### 2.2. Supervisor

`SupervisorLoopAsync` (`:113-143`) kiểm tra định kỳ; nếu WebSocket đóng (browser crash, renderer restart) thì kết nối lại. Điều này cần thiết vì Chromium có thể tạo target mới (tab, iframe, worker) bất kỳ lúc nào.

### 2.3. Phân loại target

`ConfigureAttachedSessionAsync` (`:266-345`):

| Loại | Nhận diện | Hành vi |
|---|---|---|
| DOM target | `page`, `iframe`, `webview` | emulation + script window + navigate |
| Worker | `worker`, `service_worker`, `shared_worker` | emulation một phần + script worker |
| Khác (browser, devtools) | | bỏ qua |

Bỏ qua `devtools://` và `chrome-extension://` để không phá UI DevTools hoặc extension.

## 3. `Emulation.setTimezoneOverride` và `setLocaleOverride`

`ApplyEmulationCommandsAsync` (`:347-384`):

```csharp
if (!string.IsNullOrWhiteSpace(_overrides.TimezoneId))
    Emulation.setTimezoneOverride { timezoneId }

if (!string.IsNullOrWhiteSpace(_overrides.PrimaryLocale) && targetType is "page" or "iframe" or "webview")
    Emulation.setLocaleOverride { locale }
```

Timezone lấy từ:

1. `profile.CustomTimezone` nếu người dùng đặt.
2. Ngược lại, `GeoLocaleHelper` suy ra từ `Proxy.LastKnownCountry` (`Services/GeoLocaleHelper.cs`).

Điểm quan trọng: **timezone và locale phải khớp với IP proxy**. Nếu proxy Nhật mà timezone Việt Nam, site có thể phát hiện. `BrowserRunnerService` đảm bảo điều này qua `AutoGeoMatchProxy`.

## 4. UA: nguyên tắc “không sửa nếu không cần”

Comment trong code (`:365-368`) nói rõ:

> **NEVER call Emulation.setUserAgentOverride when CustomUserAgent is empty!**
> Native Chrome already receives --lang and clean --accept-lang at launch, preserving 100% authentic `navigator.userAgentData.brands`, `getHighEntropyValues()`, `Sec-CH-UA` headers, and clean `navigator.languages`.

Đây là bài học thực chiến: UA override qua CDP **không tự đồng bộ** với `userAgentData`/Client Hints, nên sẽ tạo mâu thuẫn dễ bị phát hiện hơn là không sửa gì. Khi buộc phải override, `BuildUserAgentMetadata` (`:395-428`) dựng metadata nhất quán:

```
brands: Google Chrome <major>, Chromium <major>, Not_A Brand 24
fullVersionList: ... <full>
platform: Windows, platformVersion: 15.0.0
architecture: x86, bitness: 64, wow64: false, mobile: false
```

## 5. Script chống dấu vân tay

### 5.1. Nguyên tắc thiết kế

Script (`:447-620`) tuân thủ 4 quy tắc:

1. **Guard symbol** `Symbol.for('__ll.native.v2')` — không inject hai lần, kể cả khi iframe cùng realm.
2. **Patch ở prototype**, không thêm own-property lên instance → `Object.keys(navigator)` sạch.
3. **`Function.prototype.toString` được proxy** để mọi hàm giả trả `[native code]`.
4. **Không phá chức năng**: canvas noise chỉ trên **clone offscreen**, WebGL/DOM thật không bị đổi pixel.

### 5.2. Các bề mặt được patch

| Bề mặt | Kỹ thuật | Ghi chú |
|---|---|---|
| `navigator.hardwareConcurrency` | proxy getter prototype | chọn từ `[8,12,16]` theo seed |
| `navigator.deviceMemory` | proxy getter prototype | chọn từ `[8,16,32]` |
| `screen.width/height/avail*` | proxy getter prototype | `availHeight = height - 40` |
| `WebGLRenderingContext.getParameter` | wrap, chỉ sửa `0x9245/0x9246` | vendor/renderer ANGLE Direct3D11 |
| `WebGL2RenderingContext.getParameter` | như trên | |
| Canvas 2D `toDataURL`/`getImageData` | noise trên **clone** | delta ±1 theo seed, giữ ảnh gốc |
| `AudioBuffer.getChannelData` | nhân sai số cực nhỏ | `±1e-7 × (seed%7+1)` |
| Worker (`importScripts`/`self`) | script riêng qua `Runtime.evaluate` trong worker context | che hardwareConcurrency/deviceMemory |

### 5.3. Chọn thông số “hợp lý”

`ResolveConsistentHardware` (`:430-445`):

```csharp
seed       = fp.Seed > 0 ? fp.Seed : 184521;
preset     = WindowsAnglePresets[abs(seed) % length];
vendor     = fp.WebGlVendor     ?? preset.Vendor;
renderer   = fp.WebGlRenderer   ?? preset.Renderer;
hwConc     = fp.HardwareConcurrency >= 4 ? ... : [8,12,16][abs(seed>>3) % 3];
devMem     = fp.DeviceMemoryGb     >= 4 ? ... : [8,16,32][abs(seed>>5) % 3];
scrW/scrH  = fp.ScreenWidth/Height ?? 1920×1080;
```

`WindowsAnglePresets` (`:40-50`) là danh sách cặp vendor/renderer thực tế của Windows (Intel UHD, NVIDIA RTX…), tránh giá trị vô lý kiểu “Apple M1” trên Windows.

### 5.4. Canvas noise không phá ảnh

Đây là điểm khó nhất của chống fingerprint: nếu sửa trực tiếp `toDataURL`, ảnh người dùng upload có thể bị hỏng. LiteLogin giải quyết bằng cách:

- tạo canvas offscreen, copy nội dung;
- thêm nhiễu vào **bản copy**;
- trả kết quả từ bản copy cho API fingerprint.

Nhờ vậy `canvas.toDataURL()` dùng để hiển thị/upload vẫn cho ảnh gốc, nhưng hash fingerprint lại khác nhau giữa các profile. Trade-off: nếu site so sánh `toDataURL` với pixel thật (ví dụ chụp lại qua `drawImage`), có thể phát hiện — nhưng đây là kỹ thuật phổ biến và khó tránh.

## 6. Điều hướng có kiểm soát

Khi cần controller, `BrowserRunnerService` mở `about:blank` trước, sau đó `CdpEnvironmentController` mới `Page.navigate` tới URL thật (`:307-330`). Mục đích: đảm bảo script đã được cài trước request đầu tiên tới domain đích.

## 7. Giới hạn của cách tiếp cận CDP

1. **Debug port là dấu hiệu nhận biết.** Một số site (đặc biệt nền tảng chống gian lận) kiểm tra `--remote-debugging-port` hoặc hành vi CDP. LiteLogin không che dấu điều này.
2. **Script injection có thể bị phát hiện** qua `Function.prototype.toString` đệ quy, `Object.getOwnPropertyDescriptor`, hoặc so sánh `Error.stack`.
3. **Không chống được TLS/JA3 fingerprint** — proxy HTTP thay đổi đặc điểm TLS so với Chrome native.
4. **Không xử lý Client Hints đầy đủ** khi override UA; chỉ dựng metadata tĩnh.
5. **Worker patch phụ thuộc timing** — worker tạo trước khi auto-attach có thể chạy vài dòng JS đầu.

## 8. Đánh giá

Đây là phần được đầu tư kỹ nhất về mặt kỹ thuật trong toàn bộ codebase:

- Hiểu rõ trade-off “sửa càng nhiều càng dễ lộ”.
- Có ý thức bảo toàn tính nhất quán (timezone ↔ IP, UA ↔ Client Hints).
- Có cơ chế chống inject lặp và bảo toàn `[native code]`.

Điểm cần cải thiện: không có kiểm thử tự động nào đánh giá “độ lộ” fingerprint (kiểu creepjs/bot.sannysoft); self-test chỉ kiểm tra timezone/locale được áp dụng, không kiểm tra site có phát hiện hay không.
