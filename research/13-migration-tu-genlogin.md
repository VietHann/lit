# 13 — Migration từ GenLogin

## 1. Bối cảnh

LiteLogin được định vị là lựa chọn thay thế nhẹ hơn GenLogin. Để giảm ma sát chuyển đổi, nó cung cấp:

1. **API tương thích** trên cổng `55550` (xem `07-automation-api-va-cookie.md`).
2. **Import profile** từ GenLogin đang chạy hoặc từ file `profiles.json`.
3. **Chuyển cookie phiên đăng nhập trực tiếp** qua CDP — không cần export/import thủ công.

Điểm thứ 3 là khác biệt lớn: người dùng không phải login lại TikTok.

## 2. Luồng `ImportFromGenLoginAsync`

`Services/GenLoginMigrationService.cs:23-252`:

```mermaid
flowchart TD
    A[GET :55550/backend/profiles/running] --> B{Có data?}
    B -->|có| C[Lưu map ApiId → debugPort]
    B -->|không| D[Map rỗng]
    C --> E[GET :55550/backend/profiles?offset=0&limit=100]
    D --> E
    E --> F{Có items?}
    F -->|không| G[Fallback đọc %USERPROFILE%\\Documents\\Tool_FastUpload\\profiles.json]
    F -->|có| H[Parse id, name, proxy]
    G --> H
    H --> I{discovered rỗng?}
    I -->|có| Z[Trả kết quả 0 + thông báo]
    I -->|không| J[Đảm bảo group 'TikTok Reup']
    J --> K[Với mỗi profile:]
    K --> L{Đã có ApiId?}
    L -->|chưa| M[Tạo BrowserProfile mới + seed + AddProfile]
    L -->|rồi| N[Cập nhật proxy/URL nếu thiếu]
    M --> O{Có debugPort đang chạy?}
    N --> O
    O -->|có| P[Storage.getCookies qua CDP → ImportCookiesAsync]
    O -->|không| Q[Ghi chú 'chưa hút cookie']
```

## 3. Phát hiện nguồn dữ liệu

### 3.1. GenLogin đang chạy

- `GET http://127.0.0.1:55550/backend/profiles/running` (`:38`) → map `id → port`.
- `GET http://127.0.0.1:55550/backend/profiles?offset=0&limit=100` (`:65`) → danh sách profile.

Điểm tinh tế: LiteLogin **không tự bind cổng 55550 khi GenLogin đang chạy** (`MaintainCompatPortLoopAsync` chỉ thử lại mỗi 4 giây). Nhờ vậy hai app có thể cùng tồn tại trong giai đoạn chuyển đổi.

### 3.2. Fallback `profiles.json`

Nếu GenLogin tắt, tìm:

```
%USERPROFILE%\Documents\Tool_FastUpload\profiles.json
```

(`:117-119`). File này là của **Tool_FastUpload**, không phải GenLogin — nhưng dùng chung `ApiId` để tool upload tiếp tục hoạt động.

### 3.3. Ý nghĩa của `ApiId`

Đây là điểm quan trọng nhất về mặt nghiệp vụ:

- `ApiId` (int, ví dụ `100001`) là khoá mà tool bên thứ ba dùng.
- LiteLogin **giữ nguyên** `ApiId` khi import (`:191`).
- Nhờ vậy `Tool_FastUpload` không cần biết LiteLogin — nó vẫn gọi `id=100001` và nhận đúng profile.

`BrowserProfile` có cả `Id` (hex nội bộ) và `ApiId` (int tương thích). `FindByApiIdOrId` (`StorageService`) cho phép lookup bằng cả hai.

## 4. Cấu hình profile được tạo

Khi tạo mới (`:189-209`):

| Trường | Giá trị |
|---|---|
| `ApiId` | giữ nguyên từ GenLogin |
| `Name` | lấy từ `profile_data.name` |
| `GroupId` | `tiktok-reup` (tự tạo) |
| `Tags` | `["tiktok", "id:<ApiId>"]` |
| `Notes` | `"ID gốc Tool_FastUpload: <ApiId>"` |
| `BrowserType` | Fingerprint-Chromium nếu có, ngược lại luân phiên Chrome/Edge |
| `WindowWidth/Height` | 1280×840 |
| `ScreenWidth/Height` | 1920×1080 |
| `AutoGeoMatchProxy` | true |
| `DisableWebRtcUdpLeak` | true |
| `SpoofFingerprint` | true |
| `StartupUrl` | `https://www.tiktok.com/tiktokstudio/upload?from=upload` |
| `RestoreLastSession` | false |
| `Proxy` | từ GenLogin API |
| `FingerprintSeed` | `ComputeDeterministicSeed(profile.Id)` |

Đây là “preset nuôi TikTok” hợp lý: fingerprint bật, WebRTC chặn, geo khớp proxy, mở thẳng Studio upload.

### 4.1. Chọn engine

```
hasFpChrome ? FingerprintChromium
            : (hasEdge && engineToggle++ % 2 == 1) ? Edge : Chrome
```

Nếu không có Fingerprint-Chromium, profile được chia đều Chrome/Edge để đa dạng hoá fingerprint tự nhiên.

### 4.2. Kiểm tra proxy

Nếu proxy bật, gọi `ProxyChecker.CheckAsync` (`:171`) và đếm `IsDatacenterHosting` để cảnh báo. Đáng chú ý: lỗi proxy **không chặn import** — chỉ ghi nhận.

## 5. Chuyển cookie trực tiếp

### 5.1. Cơ chế

Với mỗi profile có `debugPort` đang chạy (`:224-244`):

1. `ExtractCookiesFromDebugPortAsync(port)` (`:254-308`):
   - `GET /json/version` lấy `webSocketDebuggerUrl`;
   - mở WebSocket;
   - gửi `{"id":1,"method":"Storage.getCookies"}`;
   - đọc response, map sang `CookieEntry` (name, value, domain, path, secure, httpOnly, sameSite, expires).
2. `CdpCookieService.ImportCookiesAsync(targetProfile, storage, litePort, cookies)`:
   - mở LiteLogin profile (nếu chưa mở) để có CDP port;
   - gửi `Network.setCookie` cho từng cookie.

### 5.2. Vì sao phải qua CDP thay vì copy file

- Copy `Network/Cookies` SQLite chỉ an toàn khi browser **đóng**; nếu đang chạy, Chromium giữ file lock và cache trong RAM.
- CDP `Storage.getCookies` đọc được cả cookie **session-only** (không có expires) mà file SQLite có thể chưa flush.
- `Network.setCookie` ghi đúng `SameSite`/`Secure`/`HttpOnly` — copy file dễ sai metadata.

### 5.3. Giới hạn

- Chỉ chuyển được khi GenLogin **đang mở** profile đó. Nếu GenLogin đóng, không có CDP port → không lấy được cookie.
- Chỉ chuyển cookie, **không chuyển localStorage/IndexedDB**. Một số site lưu token trong localStorage → vẫn phải login lại.
- Không kiểm tra cookie hết hạn; chuyển tất cả, kể cả cookie đã expired.
- Nếu profile đích đang chạy với session khác, `Network.setCookie` ghi đè — có thể gây xung đột.

## 6. UI trigger

`MainForm.ImportFromGenLoginClickedAsync` (`Forms/MainForm.cs:2285+`) gọi service, hiển thị tiến trình và báo cáo:

- số profile import/update;
- số cookie chuyển được;
- số cảnh báo datacenter;
- chi tiết từng profile.

## 7. Đánh giá

**Mạnh:**

- Giữ `ApiId` — yếu tố sống còn để không phá tool bên thứ ba.
- Chuyển cookie “nóng” qua CDP — giảm ma sát cực lớn.
- Fallback `profiles.json` khi GenLogin tắt.
- Preset cấu hình hợp lý cho TikTok.

**Yếu:**

- Không chuyển localStorage/IndexedDB.
- Không có “dry-run” để xem trước sẽ import gì.
- Không có rollback nếu import giữa chừng lỗi.
- Chỉ đọc 100 profile đầu (`limit=100`) — GenLogin nhiều profile hơn sẽ bị bỏ sót (không có vòng phân trang).
- Phụ thuộc đường dẫn `Documents\Tool_FastUpload` — không cấu hình được.
- Không kiểm tra phiên bản GenLogin/tool tương thích.
