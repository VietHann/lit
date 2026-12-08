# 07 — Automation API và quản lý cookie

## 1. `LocalAutomationApiServer` — vì sao không dùng ASP.NET

Client là WinForms. Kéo `Microsoft.AspNetCore` vào client sẽ tăng dung lượng và yêu cầu quyền mở HTTP listener (HTTP.sys/UrlAcl → cần UAC). Thay vào đó, LiteLogin viết **TCP server thuần** trên `127.0.0.1`:

- Không cần UAC, không cần đăng ký URL ACL.
- Không phụ thuộc Kestrel.
- Kiểm soát hoàn toàn header/response → dễ mô phỏng API GenLogin.

`HandleClientAsync` (`Services/LocalAutomationApiServer.cs:122-207`) tự parse:

- đọc tới `\r\n\r\n`, giới hạn **32 KB** header (`:133`);
- đọc `Content-Length`, giới hạn **256 KB** body (`:169`);
- luôn trả `Connection: close` (`:195`) — không keep-alive, đơn giản hoá.

## 2. Hai cổng

| Cổng | Mục đích | Ghi chú |
|---|---|---|
| `55555` | cổng riêng của LiteLogin | bind ngay khi Start |
| `55550` | cổng GenLogin | chỉ bind khi cổng trống (GenLogin đóng) |

`MaintainCompatPortLoopAsync` (`:87-104`) thử bind lại mỗi **4 giây** cho tới khi thành công. Nhờ vậy khi người dùng đóng GenLogin, LiteLogin tự động “chiếm” cổng tương thích mà không cần restart. Đây là thiết kế thực dụng cho giai đoạn chuyển đổi.

## 3. Bảng route

| Method | Path | Chức năng | Dòng |
|---|---|---|---|
| GET | `/`, `/backend/health` | health: engine, version, running, total | `:223-233` |
| GET | `/backend/profiles?offset&limit` | danh sách profile có phân trang | `:236-294` |
| GET | `/backend/profiles/running` | danh sách đang chạy + wsEndpoint | `:297-330` |
| GET | `/backend/profiles/running/{id}` | chi tiết một profile đang chạy | `:333-363` |
| GET/PUT/POST | `/backend/profiles/{id}/start` | mở profile | `:366-427` |
| GET/PUT/POST | `/backend/profiles/{id}/stop`, `/backend/profiles/stop/{id}` | đóng profile | `:430-448` |
| PUT/POST | `/backend/profiles/{id}/proxy`, `.../update-proxy` | cập nhật proxy | `:451-527` |

### 3.1. Tương thích GenLogin

Response được thiết kế để tool bên thứ ba (ví dụ `Tool_FastUpload`) đọc được mà không sửa:

```json
{
  "success": true,
  "code": "SUCCESS",
  "message": "OK",
  "data": {
    "items": [{
      "id": 100001,
      "litelogin_id": "a1b2c3d4e5",
      "status": 1,
      "profile_data": {
        "name": "...",
        "browser": "Chrome",
        "browser_version": "155",
        "proxy": { "type": "http", "host": "...", "port": "8080", "login": "...", "password": "..." }
      }
    }],
    "pagination": { "offset": 0, "limit": 100, "next_offset": null, "total_items": 42 }
  }
}
```

`browser_version` hardcode `"155"` (`:263`, `:534`) vì tool gọi có thể kỳ vọng số phiên bản; giá trị thật lấy từ CDP ở route running.

### 3.2. `start` trả gì

`start` trả `wsEndpoint`, `port`, `pid`, `browser_version` (`:397-412`). Đây chính là dữ liệu để tool automation kết nối Playwright/Puppeteer qua `connectOverCDP`.

Điểm quan trọng: route dùng `_profileLocks` (`ConcurrentDictionary<string, SemaphoreSlim>`, `:34`, `:373`) để tránh hai request đồng thời mở cùng profile.

### 3.3. `proxy` linh hoạt

`proxy` chấp nhận **hai dạng**:

1. Chuỗi: `{"proxy": "socks5://u:p@1.2.3.4:1080"}` → `ProxyConfig.TryParse` (`:465-473`).
2. Object: `{"proxy": {"type":"socks5","host":"...","port":1080,"login":"...","password":"..."}}` (`:476-499`).

Hỗ trợ `type = "none"/"without_proxy"` để xoá proxy. Sau khi cập nhật, **xoá rotation pool** (`:509`) để tránh ghi đè.

## 4. Giới hạn API

- **Không có authentication.** Bất kỳ process nào trên máy chạy dưới cùng user đều gọi được. Với mục tiêu “loopback cho tool nội bộ” thì chấp nhận được, nhưng là bề mặt tấn công nếu máy bị nhiễm malware.
- **Không có rate limit.**
- **Không hỗ trợ HTTPS** (không cần vì loopback).
- **Không có versioning route** (`/v1/...`).
- Chỉ hỗ trợ một số route GenLogin; các route khác trả 404 kèm `Unknown route`.

## 5. `CdpCookieService`

### 5.1. Chức năng

| Hàm | Mục đích |
|---|---|
| `IsDebugPortAliveAsync` | health check `/json/version` |
| `TryGracefulCloseBrowserAsync` | `Browser.close` qua WS |
| `ImportCookiesAsync` | ghi cookie vào profile qua `Network.setCookie` |
| `ExportCookiesAsync` | đọc qua `Storage.getCookies` |
| `AllocateFreePort` | cấp `--remote-debugging-port` trống |
| `ParseFlexibleCookies` | parse 4 định dạng input |
| `SerializeCookiesJson` | xuất JSON chuẩn |

### 5.2. Bốn định dạng cookie được chấp nhận

`ParseFlexibleCookies` (`Services/CdpCookieService.cs:307+`):

1. **JSON array** chuẩn Chrome export: `[{"name":...,"value":...,"domain":...}]`.
2. **J2Team JSON object**: `{"url":"...","cookies":[...]}`.
3. **Netscape cookie file** (tab-separated).
4. **Chuỗi `name=value; name2=value2`** — gán `fallbackDomain` (mặc định `.facebook.com`).

Đây là quyết định thực dụng: người dùng thường copy cookie từ nhiều nguồn khác nhau.

### 5.3. Graceful close quan trọng thế nào

`TryGracefulCloseBrowserAsync` (`:37-60`) gửi `Browser.close` trước khi kill. Chromium khi nhận lệnh này sẽ:

- flush cookie/session xuống disk;
- ghi `Preferences.exit_type = Normal`;
- đóng SQLite (`Cookies`, `History`) sạch.

Nếu kill ngay, cookie đăng nhập mới có thể mất → user phải login lại. Đây là lý do `StopProfileAsync` luôn thử graceful trước (`Services/BrowserRunnerService.cs:742-748`).

### 5.4. `Storage.getCookies` vs `Network.getAllCookies`

LiteLogin dùng `Storage.getCookies` (browser-level) khi export toàn bộ, và `Network.setCookie` theo từng cookie khi import. Cách này đảm bảo cookie được ghi đúng `SameSite`, `Secure`, `HttpOnly`, `ExpirationDate` — điều mà copy file SQLite không làm được khi browser đang chạy.

## 6. Đánh giá

**Mạnh:** API nhẹ, tương thích GenLogin, không UAC, lock theo profile, cookie parser linh hoạt, graceful close.

**Yếu:** không auth, không rate limit, hardcode version `155`, chỉ hỗ trợ subset route GenLogin, không có tài liệu OpenAPI. Nếu muốn dùng làm nền tảng automation nghiêm túc, cần thêm token header và versioning.
