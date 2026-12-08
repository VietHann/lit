# 01 — Kiến trúc tổng thể

## 1. Bốn project, bốn vai trò

| Project | SDK / TFM | Output | Assembly | Version | Vai trò |
|---|---|---|---|---|---|
| `LiteLogin.csproj` | `Microsoft.NET.Sdk`, `net9.0-windows`, `UseWindowsForms` | `WinExe` | `LiteLogin` | 1.2.0 | Ứng dụng quản lý profile |
| `Server/LiteLogin.Server.csproj` | `Microsoft.NET.Sdk.Web`, `net9.0` | Web app | `LiteLogin-Server` | 1.3.0 | License server, heartbeat, blocklist, Telegram |
| `Setup/LiteLogin.Setup.csproj` | `net9.0-windows`, WinForms | `WinExe` | `LiteLogin-Setup` | 1.2.0 | Installer, nhúng payload |
| `AdminKeyTool/LiteLogin.Admin.csproj` | `net9.0-windows`, WinForms | `WinExe` | `LiteLogin-Admin` | 1.2.0 | Keygen + ký guard + điều khiển server |

Project chính loại trừ ba project còn lại khỏi biên dịch (`LiteLogin.csproj:22-26`):

```xml
<Compile Remove="Setup\**;ReleaseApp\**;AdminKeyTool\**;Server\**" />
```

Nghĩa là **mỗi project build độc lập**, không có project reference chéo. Việc “chia sẻ” code license được thực hiện bằng **copy logic** (ví dụ `SignLicenseToken` ở Admin và `VerifyLicenseToken` ở client là hai cài đặt đối xứng của cùng format). Đây là chủ ý để admin tool không kéo theo UI client.

## 2. Sơ đồ thành phần

```mermaid
flowchart TB
    subgraph Client["LiteLogin.exe (WinForms, net9.0-windows)"]
        P[Program.Main]
        SG[SecurityGuardPolicyService<br/>guard + heartbeat + blocklist]
        LG[LicenseGuardService<br/>HWID + ECDSA + DPAPI + clock]
        ST[StorageService<br/>JSON DB + profile dirs]
        BR[BrowserRunnerService<br/>process lifecycle]
        PX[LocalProxyBridge / ProxyChecker]
        CDP[CdpEnvironmentController]
        CK[CdpCookieService]
        API[LocalAutomationApiServer<br/>127.0.0.1:55555 / 55550]
        UI[MainForm + 5 Forms]
        WA[WindowArrangerService]
    end

    Chrome[(Chrome / Edge /<br/>Fingerprint-Chromium)]
    FS[(Data/litelogin_db.json<br/>Data/Profiles/&lt;id&gt;)]
    Vault[(%LOCALAPPDATA%\\LiteLogin\\SecurityVault)]
    Srv[LiteLogin-Server<br/>:5188]
    Tg[Telegram Bot API]

    P --> SG --> Srv
    SG --> Tg
    P --> LG --> Vault
    P --> ST --> FS
    P --> UI
    UI --> BR
    UI --> WA
    BR --> ST
    BR --> PX
    BR --> CDP
    BR --> Chrome
    BR --> CK
    API --> BR
    API --> ST
    UI --> API
    LG -.verify.-> SG
    ST -. quota .-> LG
```

## 3. Phân lớp trách nhiệm

### 3.1. Lớp khởi động và chính sách (`Program.cs`)

`Program.Main` là **policy pipeline** tuần tự, không phải nơi chứa nghiệp vụ:

1. `ApplicationConfiguration.Initialize()` — DPI PerMonitorV2.
2. `--self-test` → chạy `SelfTestRunner` và thoát (`Program.cs:17-20`).
3. `SecurityGuardPolicyService.VerifyBinaryAndGuardIntegrity` — kiểm tra `litelogin.guard` + SHA-256 exe (`Program.cs:23`).
4. `LicenseGuardService.EnforceRuntimeIntegrity` — chống debugger + pin public key (`Program.cs:35`).
5. Mutex + event IPC một-instance (`Program.cs:40-52`).
6. `SyncNetworkClockAsync` bất đồng bộ (`Program.cs:64`).
7. `TryLoadSavedLicense`; nếu fail mở `ActivationForm` (`Program.cs:66-73`).
8. `CheckRemoteAuthorizationAsync` — heartbeat + blocklist (`Program.cs:76`).
9. `EnsureAuthorizedForOperation` (`Program.cs:90`).
10. Khởi tạo `StorageService`, `BrowserRunnerService`, `MainForm`, chạy message loop (`Program.cs:97-119`).

### 3.2. Lớp dịch vụ hạ tầng

| Service | Trách nhiệm | Không làm |
|---|---|---|
| `StorageService` | DB JSON, thư mục profile, clone/cache/zip | Không quản lý tiến trình |
| `BrowserDetector` | Tìm executable | Không launch |
| `GeoLocaleHelper` | Map country → locale/timezone | Không gọi mạng |
| `WindowArrangerService` | Xếp cửa sổ theo PID | Không quản lý vòng đời |
| `LicenseGuardService` | HWID, token, vault, clock | Không gọi server (trừ báo cáo gián tiếp) |
| `SecurityGuardPolicyService` | Guard, heartbeat, blocklist, Telegram | Không lưu license |
| `CdpCookieService` | Cookie qua CDP, cấp port | Không giữ session |
| `CdpEnvironmentController` | Override + inject script | Không launch browser |
| `ProxyRelayService` | Relay HTTP/SOCKS5, check IP | Không cấu hình UI |
| `LocalAutomationApiServer` | HTTP API nội bộ | Không tự mở browser ngoài `StartProfileAsync` |
| `GenLoginMigrationService` | Import từ GenLogin | Không sửa GenLogin |

### 3.3. Lớp UI

`MainForm` giữ **toàn bộ state UI** và gọi service. Không có MVVM, không có DI container; service được khởi tạo thủ công trong `Program.Main` và truyền qua constructor (`Forms/MainForm.cs:73`). Đây là kiến trúc “code-behind thuần” điển hình của WinForms, đổi lại là ít trừu tượng và dễ debug.

## 4. Luồng dữ liệu chính

### 4.1. Tạo profile

```
ProfileEditForm.OnSaveClicked (Forms/ProfileEditForm.cs:782)
  → StorageService.AddProfile (Services/StorageService.cs:224)
      → kiểm tra quota MaxProfiles (Services/StorageService.cs:228-233)
      → gán DisplayOrder, tạo Data/Profiles/<safeId>
      → Save() atomic (.tmp + Move) (Services/StorageService.cs:210-222)
  → MainForm.RefreshProfilesGrid
```

### 4.2. Mở profile

```
MainForm.ToggleSingleProfileRunAsync (Forms/MainForm.cs:1467)
  → BrowserRunnerService.StartProfileAsync (Services/BrowserRunnerService.cs:88)
      → EnsureAuthorizedForOperation (Services/LicenseGuardService.cs:459)
      → rotation pool (nếu có) → chọn proxy
      → BrowserDetector.ResolveExecutable
      → PatchProfileIdentityAndCleanExit
      → GeoIP check nếu cache > 30 phút
      → dựng proxyArg (direct / bridge / raw)
      → BuildLaunchArguments
      → Process.Start
      → chờ CDP port, attach CdpEnvironmentController
```

### 4.3. Dừng profile

`StopProfileAsync` (`Services/BrowserRunnerService.cs:730`) đóng qua CDP graceful trước, fallback kill process tree; health timer 2 giây dọn session chết (`Services/BrowserRunnerService.cs:39`, `778`).

## 5. Mô hình triển khai

```mermaid
flowchart LR
    subgraph MayKhach["Máy khách (Windows)"]
        Setup[LiteLogin-Setup.exe]
        App[LiteLogin.exe]
        Guard[litelogin.guard]
        Vault[(SecurityVault)]
        Data[(Data/)]
        Setup -->|giải nén EmbeddedResource| App
        Setup -->|giải nén| Guard
        App --> Vault
        App --> Data
    end

    subgraph HaTang["Hạ tầng chủ phần mềm"]
        Admin[LiteLogin-Admin]
        Server[LiteLogin-Server]
        Blob[(Blocklist JSON/<br/>Gist ký LLB1)]
        Admin -->|ký LLK1 / LLG1 / LLB1| App
        Admin -->|admin API| Server
        Server -->|heartbeat| App
        Blob -->|blocklist| App
    end
```

Điểm đáng chú ý: **client có thể chạy hoàn toàn offline** nếu `litelogin.guard` không cấu hình `LicenseServerUrl`/`OnlineBlocklistUrl`; khi đó chỉ còn kiểm tra local (chữ ký + HWID + hạn dùng + clock anchor).

## 6. Đánh giá kiến trúc

**Điểm mạnh**

- Tách project rõ: client / server / installer / admin không phụ thuộc build.
- Service tĩnh, ít state toàn cục ngoài license; dễ test bằng `SelfTestRunner`.
- Không kèm Chromium → dung lượng nhỏ, tận dụng browser có sẵn (tuyên bố trong UI: “0 MB trình duyệt rác đi kèm”, `Forms/MainForm.cs:1094`).

**Điểm yếu**

- Không có interface/abstraction giữa UI và service → khó unit-test UI, khó thay thế engine.
- Logic license bị lặp giữa client và admin (hai nguồn format).
- `MainForm` 2.468 dòng kiêm quá nhiều trách nhiệm (layout, grid painting, tray, license polling, bulk action).
- Không có versioning cho `AppDatabase`; thay đổi schema phải “sửa tại chỗ” trong `EnsureDefaults`/`NormalizeOrder`.
