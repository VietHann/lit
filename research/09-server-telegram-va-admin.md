# 09 — License server, Telegram và Admin tool

## 1. `LiteLogin-Server`

### 1.1. Tổng quan

ASP.NET Core minimal API, `net9.0`, chạy trên `0.0.0.0:5188` (đổi bằng `LITELOGIN_PORT`) (`Server/ServerProgram.cs:9-10`). Không dùng database — toàn bộ state nằm trong `server_security_db.json` cạnh executable (`:213-214`).

State (`ServerPersistentState`, `:184-195`):

| Trường | Ý nghĩa |
|---|---|
| `AdminSecret` | mặc định `LL-ADMIN-2026-MASTER` |
| `AllowedExeSha256` | hash EXE được phép (rỗng = bỏ qua kiểm tra) |
| `TelegramBotToken` / `TelegramChatId` | cấu hình cảnh báo |
| `AutoBlockOnTamper` | tự khoá khi phát hiện sửa binary |
| `BlockedHwids` / `BlockedKeys` | danh sách chặn |
| `Devices` | thiết bị đã heartbeat |
| `Logs` | tối đa 300 bản ghi |

### 1.2. Route công khai

| Route | Chức năng |
|---|---|
| `GET /` | health + version 1.3.0 |
| `GET /api/v1/blocklist` | trả `AllowedExeSha256`, `BlockedHwids`, `BlockedKeys` |
| `POST /api/v1/heartbeat` | xác thực thiết bị |
| `POST /api/v1/security-event` | nhận sự kiện bảo mật |

### 1.3. Heartbeat — 3 lớp kiểm tra

`POST /api/v1/heartbeat` (`:41-84`):

```
1. hashValid = AllowedExeSha256 rỗng || exeSha == AllowedExeSha256
   → sai: BlockHwid + AddLog + Telegram + Allowed=false

2. IsBlocked(hwid, keyId)
   → đúng: Allowed=false

3. FindOtherDeviceUsingKey(keyId, hwid)
   → có thiết bị khác: Allowed=false + Telegram "dùng chung key"
```

Điểm đáng chú ý: **khi phát hiện EXE bị sửa, server tự khoá vĩnh viễn HWID** (`store.BlockHwid`) chứ không chỉ từ chối một lần. Đây là chính sách cứng, có thể gây false positive nếu người dùng cập nhật bản build hợp lệ nhưng quên cập nhật `AllowedExeSha256`.

### 1.4. Chống chia sẻ key

`FindOtherDeviceUsingKey` (`:287-296`) trả HWID khác đang dùng cùng `KeyId`. Nghĩa là **một key chỉ dùng được trên một máy**. Đây là ràng buộc mạnh hơn HWID binding trong token (vốn cho phép `*`).

Hệ quả vận hành: khách đổi máy phải xin key mới hoặc admin phải xoá thiết bị cũ khỏi state. Không có route admin xoá device — chỉ có block/unblock. Đây là thiếu sót vận hành.

### 1.5. Admin API

Tất cả yêu cầu header `X-Admin-Secret` khớp `State.AdminSecret` (`:15-20`):

| Route | Chức năng |
|---|---|
| `GET /api/admin/overview` | snapshot: devices, logs 100, blocklist |
| `POST /api/admin/block` | khoá HWID/key + Telegram |
| `POST /api/admin/unblock` | gỡ khoá |
| `POST /api/admin/config` | cập nhật hash, Telegram, auto-block |

So sánh secret dùng `StringComparison.Ordinal` (`:19`) — không phải constant-time, nhưng rủi ro timing attack trên HTTP thực tế rất thấp.

### 1.6. Lưu state

`Save()` (`:227-235`) dùng `.tmp` + `File.Move(overwrite)` — cùng pattern atomic với client. Toàn bộ thao tác bọc `lock (_lock)`.

**Rủi ro:** `AdminSecret` mặc định nằm trong source và được in ra console khi khởi động (`:150`). Nếu server lộ log hoặc chạy với secret mặc định, bất kỳ ai cũng gọi được admin API.

### 1.7. Telegram

`SendTelegramAlertAsync` (`:369-386`):

```csharp
POST https://api.telegram.org/bot{token}/sendMessage
{ "chat_id": chatId, "text": message }
```

Timeout 6 giây, lỗi bị nuốt (`catch { }`) — không retry, không queue. Với cảnh báo bảo mật, mất tin nhắn khi mạng lỗi là chấp nhận được, nhưng không có dấu vết ngoài `Logs`.

### 1.8. Đánh giá server

**Mạnh:** minimal, không DB, atomic save, heartbeat đa lớp, Telegram cảnh báo tức thời.

**Yếu:**

- Không có HTTPS/TLS — phải đặt sau reverse proxy.
- Admin secret mặc định yếu, in ra console.
- Không có xoá device (chỉ block).
- Không có rate limit → có thể bị spam heartbeat.
- Log giới hạn 300 bản ghi trong file JSON, ghi lại toàn file mỗi lần → I/O tăng theo số sự kiện.

## 2. `LiteLogin-Admin`

### 2.1. Vai trò

Đây là **công cụ của chủ phần mềm**, không phát hành cho khách. Nó làm 4 việc:

1. Ký license token `LLK1`.
2. Ký guard manifest `LLG1`.
3. Ký online blocklist `LLB1`.
4. Mã hoá cấu hình nhạy cảm (Telegram token) để nhúng vào guard.
5. Điều khiển server qua admin API (block/unblock/config).
6. Đóng gói client (`dotnet publish` + copy).

### 2.2. CLI mode

`AdminProgram.Main` (`AdminKeyTool/AdminProgram.cs:76-106`):

| Tham số | Hành vi |
|---|---|
| `--activate-owner` | tạo license owner vĩnh viễn cho HWID hiện tại, ghi vào vault local |
| `--sign-guard <exe> <out>` | ký guard manifest và ghi cả vào `%LOCALAPPDATA%\LiteLogin\SecurityVault\litelogin.guard` |
| (không tham số) | mở `AdminKeyGenForm` |

### 2.3. Khoá

Tool chứa:

- public key `Qx`, `Qy`;
- **private key owner** dạng base64 hằng số (`:62`);
- salt cấu hình AES.

> **Cảnh báo bảo mật:** private key nằm trực tiếp trong source (`AdminKeyTool/AdminProgram.cs:62`) **và** trong `AdminKeyTool/owner_ecdsa_keypair.json`. Bất kỳ ai có repo đều ký được license hợp lệ. Đây là rủi ro nghiêm trọng nhất của toàn bộ hệ thống, được phân tích ở `12-rui-ro-va-gioi-han.md`. Không in giá trị key trong báo cáo.

### 2.4. Ký license

`SignLicenseToken` (đối xứng với `VerifyLicenseToken` của client):

1. Tạo `AdminLicensePayload` (KeyId, Customer, HardwareId, MaxProfiles, IssuedUnix, ExpiresUnix).
2. Serialize JSON.
3. Ký ECDSA P-256/SHA-256 bằng private key.
4. Ghép `LLK1.<payloadB64url>.<sigB64url>`.

`KeyId` format `K-XXXXXXXX`; `HardwareId` có thể là `*` cho license không gắn máy.

### 2.5. Ký guard

`BuildAndSignGuardManifest` (`:141-159`):

1. Tính SHA-256 của `clientExePath`.
2. Tạo `SignedGuardManifest` với hash, Telegram token/chat đã mã hoá, URL server/blocklist, danh sách thu hồi.
3. Ký envelope `LLG1`.

`BuildSignedOnlineBlocklist` (`:161+`) tương tự cho `LLB1`.

### 2.6. Mã hoá cấu hình

`EncryptConfigString` dùng AES-GCM với key suy ra từ salt + toạ độ public key. Client giải mã bằng cùng công thức (`SecurityGuardPolicyService.DecryptConfigString`). Đây là **obfuscation**, không phải bảo mật thật: ai có binary client đều trích được thuật toán và key (vì key suy ra từ dữ liệu công khai). Mục tiêu chỉ là tránh lộ token khi ai đó mở guard bằng text editor.

### 2.7. Đóng gói

`AdminKeyTool/AdminProgram.cs:917` chạy:

```
dotnet publish <setupProj> -c Release -r win-x64 --self-contained false
  -p:PublishSingleFile=true -p:DebugType=none -o <releaseOut>
```

Sau đó copy `LiteLogin.exe` vào `ReleaseApp/Portable/` để project Setup nhúng làm resource.

**Hệ quả:** quy trình phát hành phụ thuộc thứ tự: publish client → đặt vào `ReleaseApp/Portable` → publish setup. Nếu bỏ bước giữa, setup build ra nhưng thiếu payload (`Setup/LiteLogin.Setup.csproj:20-21` tham chiếu file không tồn tại).

### 2.8. Đánh giá admin tool

**Mạnh:** gộp toàn bộ vận hành vào một chỗ, có CLI cho CI, ký/verify đối xứng rõ ràng.

**Yếu:** private key trong repo; mật khẩu/secret mặc định; UI admin là WinForms (khó tự động hoá ngoài CLI); không có audit log cục bộ cho thao tác ký.
