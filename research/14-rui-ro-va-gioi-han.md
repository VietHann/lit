# 14 — Rủi ro, giới hạn phân tích và khuyến nghị

## 1. Giới hạn của lần phân tích này

### 1.1. Không có binary để phân tích tĩnh

Đây là giới hạn lớn nhất và cần nói rõ:

| Công cụ | Kỳ vọng ban đầu | Thực tế |
|---|---|---|
| REA `inspect_desktop_application` | tìm EXE/DLL/Electron/Unity | `candidates=[]`, `components=[]` |
| REA `inspect_artifact` | kiểm kê cây | 33 file, 11 thư mục, 0 symlink, 0 mâu thuẫn |
| Ghidra 12.2 | decompile PE | **không có PE** → N/A |
| Hopper 6.6.4 | đối chứng | **không có binary Mach-O/PE** → N/A |

Bằng chứng: `ev_3447a406ea061a83abafaf9ab1f77f800386c9ff1822af9a3b3c9f382d63af15`,
`ev_1e3a4e7ad47dc678773b742115c49d2e6458c9f1fdf5e04ad83c6b27e6ae130b`.

Hệ quả:

- Không xác minh được hành vi runtime thực tế (chỉ suy luận từ source).
- Không kiểm tra được binary có bị cài backdoor/thêm code ngoài source hay không.
- Không phân tích được `LiteLogin.exe` thật mà người dùng chạy — source có thể khác bản build.
- Không trích xuất được string/import table/PDB.

**Khuyến nghị:** nếu cần đánh giá bảo mật nghiêm túc, phải lấy đúng binary phát hành và chạy lại REA/Ghidra trên đó, đối chiếu hash với guard.

### 1.2. Không có toolchain

`dotnet` không có trên máy phân tích (exit 127) → **không build được**, không chạy được self-test, không tái tạo bản phát hành. Mọi kết luận về hành vi là suy luận từ mã nguồn.

### 1.3. Không thực thi, không sửa

Theo yêu cầu:

- Không chạy bất kỳ file nào trong thư mục.
- Không sửa file gốc.
- Không trích xuất thông tin đăng nhập.
- Không vượt license/cơ chế bảo vệ.

Private key owner và token Telegram **không được in ra** trong bộ tài liệu này.

### 1.4. Những gì chưa phân tích

- `Assets/LiteLogin.ico` — chỉ xác nhận là icon, không phân tích.
- Nội dung bên trong file ZIP/DB mẫu — không có file mẫu.
- Hành vi mạng thực tế (packet capture) — không chạy.
- Tương tác với Chromium thật — không chạy.

## 2. Rủi ro bảo mật theo mức độ

### 2.1. Nghiêm trọng

#### R1. Private key owner nằm trong source

`AdminKeyTool/AdminProgram.cs:62` chứa hằng số private key, và `AdminKeyTool/owner_ecdsa_keypair.json` chứa nguyên keypair.

Hệ quả:

- Bất kỳ ai có repo đều **ký được license hợp lệ** cho bất kỳ HWID nào.
- Toàn bộ cơ chế ECDSA mất giá trị nếu repo bị lộ/copy.
- Kẻ tấn công có thể ký guard `LLG1` và blocklist `LLB1` giả.

**Khuyến nghị khẩn:**

1. Coi private key hiện tại là **đã bị xâm phạm**.
2. Rotate keypair mới.
3. Không commit key vào repo; dùng secret manager/HSM.
4. Thêm `owner_ecdsa_keypair.json` vào `.gitignore` và xoá khỏi history nếu đã commit.

#### R2. ZIP import có thể path traversal

`ImportProfilesZip` (`Services/StorageService.cs:527-532`) tính đích bằng `Path.Combine(dir, rel)` mà không kiểm tra `..`:

```csharp
var dest = Path.Combine(profileDir, rel);
Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
entry.ExtractToFile(dest, overwrite: true);
```

Một ZIP độc hại với entry `Profiles/<id>/../../../../AppData/.../startup.bat` có thể ghi ra ngoài thư mục profile — dẫn tới thực thi mã khi user đăng nhập.

**Khuyến nghị:** chuẩn hoá đường dẫn và kiểm tra `dest.StartsWith(rootCanonical)` trước khi ghi; hoặc dùng `ZipFileExtensions.ExtractToDirectory` có kiểm tra.

### 2.2. Cao

#### R3. Automation API không có authentication

`LocalAutomationApiServer` bind `127.0.0.1:55555`/`55550` và phục vụ mọi request không token (`Services/LocalAutomationApiServer.cs`). Bất kỳ process nào chạy cùng user — kể cả malware — có thể:

- liệt kê toàn bộ profile (bao gồm **proxy username/password** trả về trong JSON, `:270`);
- mở/đóng profile;
- đổi proxy sang proxy của kẻ tấn công (MITM).

**Khuyến nghị:** thêm header token ngẫu nhiên sinh mỗi phiên, hoặc ít nhất không trả password proxy qua API.

#### R4. `AdminSecret` mặc định và bị in ra console

`Server/ServerProgram.cs:186` đặt mặc định `LL-ADMIN-2026-MASTER`, và `:150` in ra stdout. Nếu admin không đổi và log bị lộ → toàn quyền block/unblock/config.

**Khuyến nghị:** bắt buộc đọc từ biến môi trường, từ chối khởi động nếu dùng mặc định; không in secret.

#### R5. Blocklist chấp nhận JSON thô không ký

`SecurityGuardPolicyService.CheckRemoteAuthorizationAsync` (`:229-243`) chấp nhận hai định dạng: envelope `LLB1` (có verify) **hoặc JSON thô**. JSON thô không có chữ ký → kẻ tấn công kiểm soát DNS/HTTP có thể chèn blocklist giả hoặc `AllowedExeSha256` giả.

**Khuyến nghị:** chỉ chấp nhận `LLB1`, từ chối JSON thô trong bản phát hành.

#### R6. TOS bypass làm lộ IP thật

`--proxy-bypass-list` và `IsStatelessTosUploadHost` (`Services/ProxyRelayService.cs:360-385`) cho traffic upload TikTok đi thẳng. Nếu request upload mang cookie/session, có thể tương quan tài khoản với IP thật của người dùng — phá mục tiêu ẩn danh.

**Khuyến nghị:** tài liệu hoá rõ; cung cấp tuỳ chọn tắt bypass; xác nhận với mục tiêu sử dụng.

### 2.3. Trung bình

#### R7. Self-integrity không chống được patch cùng process

Pin public key + kiểm tra debugger đều chạy trong process bị kiểm soát. Attacker đủ khả năng patch cả public key lẫn pin hash sẽ vượt qua. Đây là giới hạn cố hữu, không phải lỗi.

#### R8. Chống chia sẻ key có thể false positive

`FindOtherDeviceUsingKey` chỉ cần một thiết bị khác từng heartbeat với cùng `KeyId` là chặn. Nếu người dùng cài lại Windows (HWID đổi) hoặc dùng máy ảo clone, họ có thể bị khoá oan và **không có route admin xoá device**.

**Khuyến nghị:** thêm `DELETE /api/admin/device` để admin reset binding.

#### R9. Heartbeat có thể treo khởi động

`CheckRemoteAuthorizationAsync` được `await` trong `Program.Main` (`Program.cs:76`). Nếu `HttpClient` không có timeout ngắn, app có thể treo lâu khi server không phản hồi.

**Khuyến nghị:** đặt timeout 3–5 giây cho heartbeat lúc start; coi timeout là “không chặn”.

#### R10. Kill cứng khi cài đặt/cập nhật

Installer kill `LiteLogin` không qua graceful close (`Setup/SetupProgram.cs:76-79`) → có thể mất cookie mới.

**Khuyến nghị:** gọi một endpoint `/backend/shutdown` hoặc gửi WM_CLOSE và chờ lâu hơn.

#### R11. DPAPI gắn user profile

Vault license dùng DPAPI `CurrentUser` + entropy chứa HWID (`Services/LicenseGuardService.cs:337-342`). Nếu user profile bị roaming sang máy khác, vault không giải mã được — hành vi đúng về bảo mật nhưng có thể gây khó chịu.

#### R12. Đường dẫn cá nhân hardcode trong installer

`Setup/SetupProgram.cs:157`:

```
C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\bin\Release\net9.0-windows\Data
```

Không gây hại trên máy khác nhưng là dấu hiệu cần làm sạch trước phát hành.

#### R13. Không có versioning schema DB

`AppDatabase` không có trường `SchemaVersion`. Khi thêm/bớt trường, dữ liệu cũ được xử lý “best effort” trong `EnsureDefaults`/`NormalizeOrder`. Rủi ro mất dữ liệu khi nâng cấp lớn.

### 2.4. Thấp

- `JsonOpts` dùng `UnsafeRelaxedJsonEscaping` — an toàn cho file, nhưng nếu JSON này được nhúng vào HTML sẽ có rủi ro XSS (hiện không có).
- `File.Move` không fsync — mất dữ liệu nếu mất điện đúng lúc.
- `ProxyChecker` dùng ip-api HTTP — có thể bị ISP can thiệp.
- Không ký Authenticode installer → SmartScreen cảnh báo.
- `Command` line chứa proxy credentials có thể lộ qua process listing? Không — LiteLogin dùng bridge/extension, không đưa password vào CLI. Điểm tốt.

## 3. Rủi ro vận hành

| Rủi ro | Tác động | Giảm thiểu |
|---|---|---|
| Guard không khớp hash sau update | toàn bộ user không mở được app | quy trình ký guard bắt buộc, có script |
| Server tự khoá khi hash lạ | khoá oan hàng loạt | kiểm tra kỹ trước khi bật `AllowedExeSha256` |
| Mất `ReleaseApp/Portable` | không build được setup | lưu artifact build |
| Blocklist URL chết | không heartbeat được (fall through) | dùng HTTPS + timeout ngắn |
| Key sharing enforcement | khách đổi máy bị khoá | route admin xoá device |

## 4. Khuyến nghị ưu tiên

### P0 — trước khi phát hành tiếp

1. Rotate ECDSA keypair; xoá private key khỏi repo.
2. Sửa ZIP path traversal.
3. Bắt buộc `AdminSecret` từ env, bỏ mặc định.
4. Chỉ chấp nhận blocklist có chữ ký.

### P1 — trong 1–2 sprint

5. Thêm token cho automation API; không trả proxy password.
6. Timeout ngắn cho heartbeat lúc start.
7. Route admin xoá device binding.
8. Xoá đường dẫn cá nhân trong installer.
9. Debounce `Save()`; chạy dọn cache/export trên background.

### P2 — cải thiện dài hạn

10. Thêm `SchemaVersion` + migration.
11. Virtual mode cho grid; tìm kiếm/lọc text.
12. Tách `MainForm` thành các user control.
13. Ký Authenticode installer.
14. Bổ sung test fingerprint detection (creepjs) và benchmark end-to-end.
15. Tài liệu hoá rõ chính sách TOS bypass.

## 5. Kết luận

LiteLogin là codebase có chất lượng kỹ thuật **trên trung bình** cho một công cụ nội bộ:

- Proxy engine và CDP fingerprint được đầu tư nghiêm túc, có hiểu biết thực chiến.
- Vòng đời browser và lưu trữ có các biện pháp an toàn dữ liệu tốt (atomic write, graceful close, clone chọn lọc).
- Self-test tích hợp là điểm cộng lớn.

Đổi lại, mô hình bảo mật có **ba lỗ hổng nghiêm trọng** (private key trong repo, ZIP traversal, API không auth) và một số quyết định thiết kế cần review theo mục tiêu ẩn danh (TOS bypass). Đây là những việc cần xử lý trước khi coi sản phẩm là “an toàn để phát hành rộng”.
