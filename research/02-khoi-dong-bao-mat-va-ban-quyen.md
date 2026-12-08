# 02 — Khởi động, bảo mật và cấp phép

## 1. Chuỗi kiểm tra khi khởi động

`Program.Main` chạy tuần tự 7 cổng kiểm tra trước khi tạo `MainForm` (`Program.cs:13-122`):

```mermaid
sequenceDiagram
    participant OS
    participant P as Program.Main
    participant G as SecurityGuard
    participant L as LicenseGuard
    participant S as License Server / Blocklist
    participant M as MainForm

    OS->>P: khởi chạy LiteLogin.exe
    P->>P: ApplicationConfiguration.Initialize()
    P->>G: VerifyBinaryAndGuardIntegrity()
    alt guard/hash sai
        G-->>P: false
        P->>L: RevokeLocalAuthorization()
        P-->>OS: exit 0
    end
    P->>L: EnforceRuntimeIntegrity()
    alt debugger / pubkey bị patch
        L-->>P: false
        P-->>OS: exit 0
    end
    P->>P: Mutex Local\LiteLogin_SingleInstance_v1
    alt đã có instance
        P->>OS: Set event ActivateWindow
        P-->>OS: exit 0
    end
    P->>L: SyncNetworkClockAsync() (fire-and-forget)
    P->>L: TryLoadSavedLicense()
    alt chưa có / không hợp lệ
        P->>P: ActivationForm.ShowDialog()
        alt huỷ
            P-->>OS: exit 0
        end
    end
    P->>S: CheckRemoteAuthorizationAsync()
    alt bị chặn / hash online sai
        P->>L: RevokeLocalAuthorization()
        P-->>OS: exit 0
    end
    P->>L: EnsureAuthorizedForOperation()
    P->>M: new MainForm(storage, runner)
    P->>OS: Application.Run(mainForm)
```

Điểm quan trọng: **mọi nhánh thất bại đều `return 0`** thay vì ném exception. Đây là chủ ý để không lộ stack trace và không tạo crash dialog có thể bị dùng để debug.

## 2. Lớp 1 — Toàn vẹn file thực thi (`litelogin.guard`)

### 2.1. Cấu trúc guard

`SignedGuardManifest` (`Services/SecurityGuardPolicyService.cs:8-19`) gồm:

| Trường | Ý nghĩa |
|---|---|
| `Version` | `1.3.0` |
| `SignedAtUnix` | thời điểm ký |
| `ExpectedClientExeSha256` | hash của `LiteLogin.exe` được phép chạy |
| `EncryptedTelegramBotToken` / `EncryptedTelegramChatId` | bí mật mã hoá AES-GCM |
| `LicenseServerUrl` | URL heartbeat (tuỳ chọn) |
| `OnlineBlocklistUrl` | URL blocklist ký số (tuỳ chọn) |
| `RevokedHardwareIds` / `RevokedKeyIds` | danh sách thu hồi tĩnh |

Guard được lưu dạng envelope:

```
LLG1.<base64url(payload JSON)>.<base64url(ECDSA P-256 SHA-256 signature)>
```

Việc xác minh nằm ở `VerifySignedEnvelope` (`Services/SecurityGuardPolicyService.cs:334-363`): tách 3 phần, tái tạo `ECDsa` chỉ từ public key hardcode, gọi `VerifyData(payloadBytes, sigBytes, SHA256)`. **Không có private key trong client** — đúng như comment `Services/LicenseGuardService.cs:42`.

### 2.2. Vị trí file guard

`LocateGuardFilePath` (`Services/SecurityGuardPolicyService.cs:70-81`) tìm theo thứ tự:

1. `<thư mục exe>\litelogin.guard`
2. `%LOCALAPPDATA%\LiteLogin\SecurityVault\litelogin.guard`

Nếu không có guard và `allowMissingInDevTest=false` → chặn khởi động (`Services/SecurityGuardPolicyService.cs:92-99`). Trong `Program.Main` luôn truyền `false` (`Program.cs:23`), nên **bản chạy thật bắt buộc phải có guard**.

### 2.3. So khớp SHA-256

`GetCurrentExecutableSha256` đọc chính file đang chạy qua `Environment.ProcessPath` với `FileShare.ReadWrite` (`Services/SecurityGuardPolicyService.cs:55-68`), sau đó so với `ExpectedClientExeSha256` (`:138-148`). Nếu lệch:

- gửi sự kiện `BINARY_MODIFIED` lên server/Telegram (`:144-146`);
- trả `false` → app thoát.

Đây là cơ chế chống patch file mạnh nhất trong hệ thống vì hash được ký gián tiếp bởi owner.

### 2.4. Thu hồi tĩnh

Sau khi xác minh chữ ký, guard còn kiểm tra:

- HWID hiện tại có trong `RevokedHardwareIds` (`:152-157`);
- `KeyId` đang dùng có trong `RevokedKeyIds` (`:159-165`).

## 3. Lớp 2 — Toàn vẹn môi trường thực thi

`EnforceRuntimeIntegrity` (`Services/LicenseGuardService.cs:98-115`) gồm hai kiểm tra:

### 3.1. Pin public key

`VerifyPublicKeyIntegrity` (`:128-146`) ghép `Qx||Qy` (64 byte), băm SHA-256, so với hằng `PinPartA + PinPartB` (`:45-46`). Nếu ai đó patch public key trong bộ nhớ để thay bằng key của họ, hash sẽ lệch → phát hiện.

> Ghi chú: public key và pin hash đều nằm trong binary, nên biện pháp này chống **sửa đổi ngẫu nhiên/hex-patch đơn giản**, không chống được attacker có khả năng patch cả hai chỗ. Đây là giới hạn cố hữu của kiểm tra self-integrity trong cùng process.

### 3.2. Phát hiện debugger

`DetectInspectionAttached` (`:148-165`):

- `Debugger.IsAttached`, `Debugger.IsLogging()`;
- `IsDebuggerPresent()` (kernel32);
- `CheckRemoteDebuggerPresent(GetCurrentProcess())`.

Khi phát hiện: gửi `DEBUGGER_ATTACHED` (timeout 3 giây, `:117-126`), `RevokeLocalAuthorization()` và trả `false`.

## 4. Lớp 3 — HWID

`GetHardwareId` (`Services/LicenseGuardService.cs:64-83`):

```
raw = "LL_HW_V1|" + MachineGuid + "|" + VolumeSerial(X8) + "|" + MachineName.ToUpper() + "|" + ProcessorCount
hash = SHA256(raw)
HWID = "LL-" + hex[0..4] + "-" + hex[4..8] + "-" + hex[8..12]
```

- `MachineGuid` đọc từ `HKLM\SOFTWARE\Microsoft\Cryptography` (`:85-96`), fallback `Environment.UserDomainName`.
- Volume serial lấy từ `GetVolumeInformation` trên ổ hệ thống (`:71-76`).
- Kết quả cache trong `_cachedHwid`.

Hệ quả thiết kế: HWID **ổn định qua reboot**, nhưng **thay đổi** khi: cài lại Windows, đổi ổ hệ thống/format, đổi tên máy, hoặc thay đổi số CPU logic (ví dụ bật/tắt hyper-threading). Đây là trade-off giữa chống share key và phiền hà cho khách.

## 5. Lớp 4 — License token

### 5.1. Định dạng

```
LLK1.<base64url(payload JSON)>.<base64url(signature)>
```

`LicensePayload` (`Services/LicenseGuardService.cs:10-21`):

| Trường | Ý nghĩa |
|---|---|
| `KeyId` | `K-XXXXXXXX` |
| `Customer` | tên khách |
| `HardwareId` | HWID hoặc `*` |
| `MaxProfiles` | 0 = không giới hạn |
| `IssuedUnix` | ngày phát hành |
| `ExpiresUnix` | hạn dùng; `>= 4_000_000_000` = vĩnh viễn (`IsLifetime`, `:19`) |

### 5.2. Xác minh

`VerifyLicenseToken` (`:360-453`) thực hiện đúng thứ tự:

1. Tách 3 phần, prefix phải là `LLK1` (`:371-376`).
2. Decode base64url (`:378-389`).
3. Verify ECDSA P-256/SHA-256 bằng public key owner (`:391-416`).
4. Deserialize payload (`:418-427`).
5. Kiểm tra `HardwareId` khớp máy hoặc `*` (`:435-440`).
6. Kiểm tra hạn dùng theo **thời gian tin cậy** (`:442-448`).

Chỉ khi tất cả pass thì `payload` mới được trả ra.

### 5.3. Vault lưu license

- Thư mục: `%LOCALAPPDATA%\LiteLogin\SecurityVault` (`:58-59`).
- File: `license_auth.bin` (`:61`).
- Mã hoá: `ProtectedData.Protect(token, entropy, CurrentUser)` với entropy `"LL_VAULT|<HWID>"` (`:337-342`).
- Đọc: `ProtectedData.Unprotect` với cùng entropy (`:286-291`).

Nghĩa là **copy file vault sang máy khác sẽ không giải mã được**, vì entropy gắn HWID và DPAPI gắn user profile.

### 5.4. Kích hoạt

`ActivateAndSaveLicense` (`:314-358`):

1. `EnforceRuntimeIntegrity`.
2. `VerifyLicenseToken`.
3. Nếu lỗi chữ ký → báo `INVALID_SIGNATURE`; nếu lỗi HWID → báo `HWID_MISMATCH` (`:326-333`).
4. Mã hoá và ghi vault; báo `LICENSE_ACTIVATED` (`:348-350`).

## 6. Lớp 5 — Chống lùi đồng hồ

Đây là phần thú vị nhất về mặt thuật toán.

### 6.1. Bốn nguồn thời gian

`GetTrustedCurrentUnixTime` (`:186-217`) lấy **max** của:

| Nguồn | Cách lấy | Chống được |
|---|---|---|
| `sysUnix` | `DateTimeOffset.UtcNow` | — |
| `netUnix` | header `Date` từ `HEAD https://www.cloudflare.com` (`:167-184`) | lùi giờ hệ thống |
| `anchorUnix` | file `clock_anchor.bin` mã hoá DPAPI (`:245-258`) | tắt app rồi lùi giờ |
| `monoUnix` | `baseUnix + (TickCount64 - baseTick)/1000` | chỉnh giờ khi app đang chạy |

### 6.2. Cập nhật anchor

- Anchor được ghi lại khi `trusted > anchor` và đã qua 60 giây kể từ lần ghi trước (`:210-214`) → giới hạn I/O.
- `monoUnix` được "neo" lại mỗi khi phát hiện nhảy thời gian (`:204-208`).

### 6.3. Hệ quả

Muốn kéo dài hạn dùng, attacker phải đồng thời: chặn Cloudflare, xoá `clock_anchor.bin`, và lùi đồng hồ — nhưng xoá anchor làm mất luôn khả năng chứng minh thời gian, và lần chạy sau khi có mạng sẽ lấy lại thời gian thật. Đây là mức bảo vệ hợp lý cho ứng dụng desktop không có TPM.

## 7. Lớp 6 — Thu hồi từ xa

### 7.1. Heartbeat

`CheckRemoteAuthorizationAsync` (`Services/SecurityGuardPolicyService.cs:174-266`):

1. Nếu `LicenseServerUrl` có cấu hình → `POST /api/v1/heartbeat` với HWID/KeyId/Customer/ExeSha256/MachineName/ExpiresUnix.
2. Server trả `Allowed=false` → chặn ngay.
3. Nếu mạng lỗi → **fall through** sang blocklist (không chặn oan khi offline).

### 7.2. Blocklist ký số

Nếu `OnlineBlocklistUrl` có cấu hình:

- tải URL kèm cache-buster `_t=<unix>` (`:225-227`);
- chấp nhận hai định dạng: envelope `LLB1.` (bắt buộc verify chữ ký) hoặc JSON thô (`:229-243`);
- so `BlockedHwids`, `BlockedKeys`, và `AllowedExeSha256` (`:245-259`).

### 7.3. Tần suất

Trong `MainForm`, timer 1 giây tăng `_clockSyncCounter` (`Forms/MainForm.cs:315-317`). Khi `counter % 20 == 10` thì gọi `PollRemoteRevocationAsync` (`Forms/MainForm.cs:2056-2060`) → **khoảng 20 giây/lần**. Đồng bộ lại network clock mỗi 180 giây (`Forms/MainForm.cs:2050-2054`).

### 7.4. Hành vi khi bị thu hồi giữa chừng

`PollRemoteRevocationAsync` (`Forms/MainForm.cs:2122-2188`):

1. Dừng toàn bộ browser (`StopAllProfilesAsync`).
2. Xoá vault license.
3. Ẩn form + tray.
4. Hiện dialog khoá, tự đóng sau 5 giây.
5. `Close()`.

### 7.5. Hành vi khi hết hạn

`UpdateFooterTelemetry` phát hiện `CheckLiveExpiration == false` và gọi `TriggerLicenseExpiredAutoShutdownAsync` (`Forms/MainForm.cs:2062-2069`):

1. Đóng toàn bộ browser.
2. Xoá vault.
3. Hiện thông báo 8 giây, có nút “Nhập Key mới”.
4. Nếu không gia hạn → `Close()`.

## 8. Giới hạn bảo vệ license

1. **Không có server-side license issuance trong repo** — token do admin tool ký offline; server chỉ heartbeat/blocklist.
2. **Client có thể chạy offline** nếu guard không cấu hình URL → mọi kiểm tra dựa trên local, có thể bị patch nếu attacker đủ kiên nhẫn.
3. **Không có ràng buộc phần cứng mạnh** (TPM, secure enclave); HWID là tổ hợp thông tin đọc được.
4. **Private key owner nằm trong repo** (`AdminKeyTool/owner_ecdsa_keypair.json`) — xem cảnh báo ở `12-rui-ro-va-gioi-han.md`. Đây là rủi ro vận hành nghiêm trọng nếu repo bị lộ; không phải lỗi kỹ thuật của client.
5. **Không có cơ chế chống rollback phiên bản** (chạy lại bản cũ đã từng hợp lệ) ngoài `AllowedExeSha256` trong guard.
