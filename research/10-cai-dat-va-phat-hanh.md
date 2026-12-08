# 10 — Cài đặt, đóng gói và phát hành

## 1. Mô hình phân phối

LiteLogin không có Chromium đi kèm. Bộ phát hành gồm:

```
LiteLogin-Setup.exe        # installer WinForms, nhúng payload
  ├── LiteLogin.exe        # EmbeddedResource "LiteLogin.Payload.exe"
  └── litelogin.guard      # EmbeddedResource "LiteLogin.Payload.guard"
```

Installer **tự copy chính nó** thành `Uninstall-LiteLogin.exe` trong thư mục cài (`Setup/SetupProgram.cs:102-112`), rồi dùng cờ `--uninstall` để gỡ.

## 2. Luồng cài đặt

`InstallEngine.ExecuteInstall` (`Setup/SetupProgram.cs:68-144`):

```mermaid
flowchart TD
    A[Đóng LiteLogin đang chạy] --> B[Tạo thư mục cài]
    B --> C[Giải nén LiteLogin.Payload.exe]
    C --> D[Giải nén LiteLogin.Payload.guard]
    D --> E[Copy Setup → Uninstall-LiteLogin.exe]
    E --> F{migrateExistingData?}
    F -->|có| G[TryMigrateDataIfEmpty]
    F -->|không| H
    G --> H{createDesktopShortcut?}
    H -->|có| I[Tạo .lnk Desktop]
    H --> J{createStartMenuShortcut?}
    I --> J
    J -->|có| K[Tạo .lnk Start Menu]
    J --> L[Đăng ký Uninstall registry]
    K --> L
    L --> M{launchAfter?}
    M -->|có| N[Process.Start LiteLogin.exe]
```

### 2.1. Đóng instance cũ

`:76-79`:

```csharp
foreach (var p in Process.GetProcessesByName("LiteLogin"))
{
    p.CloseMainWindow(); p.WaitForExit(1500);
    if (!p.HasExited) p.Kill();
}
```

Đây là **kill cứng** — không graceful qua CDP. Với installer thì chấp nhận được (không có helper), nhưng nếu người dùng đang nuôi nhiều profile, cookie mới có thể mất.

### 2.2. Shortcut

`CreateWindowsShortcut` (`:197-208`) dùng `WScript.Shell` COM qua late binding. Không cần thư viện ngoài, nhưng phụ thuộc Windows Script Host — nếu WSH bị tắt (do policy), shortcut im lặng không được tạo (`shellType == null → return`).

### 2.3. Registry

`RegisterWindowsAppEntry` (`:210-225`) ghi vào `HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\LiteLogin`:

- `DisplayName`, `DisplayVersion 1.2.0`, `Publisher`, `DisplayIcon`
- `InstallLocation`, `UninstallString`
- `NoModify=1`, `NoRepair=1`

Dùng `HKCU` nên **không cần quyền admin** — phù hợp mô hình portable.

## 3. Migration dữ liệu

`TryMigrateDataIfEmpty` (`:146-179`) tìm DB theo thứ tự:

1. `<setupDir>\Portable\Data`
2. `<setupDir>\Data`
3. `C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\bin\Release\net9.0-windows\Data`

> **Vấn đề rõ ràng:** đường dẫn thứ 3 là **đường dẫn máy cá nhân của tác giả**, hardcode trong source. Trên máy khác nó không tồn tại nên không gây hại, nhưng đây là dấu hiệu code chưa được làm sạch trước khi phát hành. Cần xoá.

Sau khi copy, installer reset `Settings.DataDirectory = ""` (`:168-173`) để bản cài dùng chế độ portable tương đối.

`CopyDirRecursive` (`:181-195`) bỏ qua file `LOCK`/`.lock` — tránh copy lock file của Chromium.

## 4. Gỡ cài đặt

`--uninstall` (`Setup/SetupProgram.cs:13-63`) xoá shortcut, registry entry và thư mục cài. Không xoá `%LOCALAPPDATA%\LiteLogin\SecurityVault` (license/clock anchor) — có thể là chủ ý để giữ license khi cài lại, nhưng cũng có nghĩa dữ liệu nhạy cảm tồn tại sau khi gỡ.

## 5. Build và đóng gói

### 5.1. Script có sẵn

`CAP_NHAT_VA_MO_LITELOGIN.bat` (1.145 byte) và `Run-LiteLogin.bat` (504 byte):

- `CAP_NHAT...` build client rồi chạy — dùng trong quá trình phát triển.
- `Run-LiteLogin.bat` chạy bản đã build sẵn.

### 5.2. Quy trình phát hành đầy đủ (suy ra từ code)

```
1. dotnet publish LiteLogin.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
2. Copy LiteLogin.exe → ReleaseApp/Portable/LiteLogin.exe
3. Admin tool: --sign-guard <exe> <litelogin.guard>   (tạo guard khớp hash)
4. Copy guard → ReleaseApp/Portable/litelogin.guard
5. dotnet publish Setup/LiteLogin.Setup.csproj -c Release -r win-x64 ...
6. Phát hành LiteLogin-Setup.exe
```

Bước 3 là **bắt buộc**: nếu guard không khớp hash EXE, client sẽ từ chối khởi động (`Services/SecurityGuardPolicyService.cs:138-148`). Đây là điểm dễ sai nhất trong quy trình.

### 5.3. Thiếu `ReleaseApp/`

Repo hiện tại **không có** `ReleaseApp/Portable/LiteLogin.exe` lẫn `litelogin.guard`. Hệ quả:

- `LiteLogin.Setup.csproj` tham chiếu file không tồn tại → build setup thất bại.
- Không thể tái tạo bản phát hành chỉ từ repo này.

Đây là giới hạn của artifact được cung cấp, không phải lỗi logic.

## 6. Đánh giá

**Mạnh:** installer nhẹ, không cần admin, nhúng payload + guard, migration tự động, đăng ký uninstall chuẩn.

**Yếu:**

- Đường dẫn cá nhân hardcode (`Setup/SetupProgram.cs:157`).
- Kill cứng process khi update.
- Không kiểm tra phiên bản trước khi cài (có thể downgrade).
- Không ký số installer (Authenticode) → SmartScreen sẽ cảnh báo.
- Không có bước verify guard sau khi giải nén.
