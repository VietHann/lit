# 00 — Phương pháp nghiên cứu và kiểm kê artifact

## 1. Mục tiêu và phạm vi

Tài liệu này mở đầu bộ hồ sơ nghiên cứu chuyên sâu thư mục `/home/vietlv/tools_thue/LiteLogin`.

Mục tiêu:

1. Xác định chính xác **loại artifact** đang có (source code, binary, installer, tài nguyên).
2. Mô tả **kiến trúc, công nghệ, chức năng, thuật toán, giao diện, quản lý profile, quản lý tiến trình, cấu hình, lưu trữ và tối ưu hiệu năng**.
3. Ghi lại **bằng chứng kỹ thuật** dạng `đường-dẫn: dòng` để mọi kết luận có thể kiểm chứng lại.
4. Nêu rõ **giới hạn phân tích** — đặc biệt phần không thể thực hiện vì thiếu binary và thiếu toolchain.

Phạm vi: toàn bộ `LiteLogin/` và các thư mục con (`Forms/`, `Services/`, `Models/`, `UI/`, `Testing/`, `Server/`, `Setup/`, `AdminKeyTool/`, `Assets/`). Không mở rộng sang các project khác nằm cùng thư mục cha.

Nguyên tắc thực hiện:

- Không thực thi bất kỳ file nào chưa xác minh.
- Không sửa file gốc.
- Không trích xuất thông tin đăng nhập, không giải mã/không in bí mật (private key, token Telegram).
- Không tìm cách vượt license hay cơ chế bảo vệ; chỉ mô tả cơ chế ở mức kiến trúc.

## 2. Phương pháp và công cụ

### 2.1. Nhận diện định dạng

Đã kiểm tra từng file bằng `file`, kích thước, phần mở rộng, và đọc trực tiếp nội dung. Kết quả: **toàn bộ 33 file là source/config/asset văn bản hoặc icon; không có PE, DLL, PDB, ZIP hay installer đã build.**

### 2.2. REA MCP

Đã gọi REA trực tiếp trên thư mục:

| Lệnh REA | Kết quả | Ý nghĩa |
|---|---|---|
| `inspect_desktop_application(path=LiteLogin, detail=summary)` | `examined=43/43`, `files_probed=0`, `bytes_read=0`, `candidates=[]`, `components=[]` | REA không tìm thấy runtime candidate nào (không có EXE/DLL/Electron/Unity…) |
| `inspect_artifact(path=LiteLogin, detail=summary)` | `node_count=44`, `occurrence_count=44`, `edges=43`; `file=33`, `directory=11`, `symlink=0`; `integrity_contradictions=0` | Cây thư mục đầy đủ 33 file + 11 thư mục, không có symlink, không mâu thuẫn toàn vẹn |

Evidence ID do REA trả về (dùng để đối chiếu lại trong phiên):

- Desktop-application view: `ev_3447a406ea061a83abafaf9ab1f77f800386c9ff1822af9a3b3c9f382d63af15`
- Directory inventory view: `ev_1e3a4e7ad47dc678773b742115c49d2e6458c9f1fdf5e04ad83c6b27e6ae130b`

Hệ quả trực tiếp: **Ghidra 12.2, Hopper 6.6.4 và các công cụ decompile nhị phân không có đối tượng để phân tích.** Đây là kết luận có bằng chứng từ REA, không phải giả định. Toàn bộ phân tích chuyển sang đọc source trực tiếp — phương pháp cho độ chính xác cao hơn decompile nhưng không thể xác minh hành vi runtime thực tế.

Ngoài ra, `dotnet` SDK không có trên máy phân tích (lệnh `dotnet` trả mã 127), nên cũng không thể build ra binary để phân tích tiếp. Giới hạn này được ghi lại trong `12-rui-ro-va-gioi-han.md`.

### 2.3. Đọc source

Đã đọc toàn bộ 25 file `.cs` (13.663 dòng) cùng 4 file `.csproj`, 2 file `.bat`. Các file lớn được đọc theo từng lát cắt và đối chiếu chéo giữa nơi định nghĩa và nơi gọi.

## 3. Kiểm kê artifact

### 3.1. Bảng file

| Kích thước | Đường dẫn | Loại | Vai trò |
|---:|---|---|---|
| 1.121 | `LiteLogin.csproj` | MSBuild XML | Project app chính (WinExe, net9.0-windows) |
| 4.065 | `Program.cs` | C# | Entry point, chuỗi kiểm tra bảo mật/license |
| 12.960 | `Models/AppModels.cs` | C# | Toàn bộ schema dữ liệu: profile, proxy, group, settings, cookie |
| 20.429 | `Services/StorageService.cs` | C# | Load/save DB, CRUD profile, clone, dọn cache, ZIP import/export |
| 3.586 | `Services/BrowserDetector.cs` | C# | Dò Chrome/Edge/Fingerprint-Chromium qua registry và đường dẫn |
| 4.567 | `Services/GeoLocaleHelper.cs` | C# | Ánh xạ quốc gia → locale/múi giờ, tên quốc gia hiển thị |
| 3.045 | `Services/WindowArrangerService.cs` | C# | Win32 `EnumWindows`/`SetWindowPos` để xếp cửa sổ trình duyệt |
| 34.637 | `Services/BrowserRunnerService.cs` | C# | Vòng đời tiến trình trình duyệt, launch args, patch profile, health timer |
| 16.398 | `Services/CdpCookieService.cs` | C# | CDP cookie import/export, parse 4 định dạng cookie, cấp port trống |
| 32.889 | `Services/CdpEnvironmentController.cs` | C# | Auto-attach CDP, override timezone/locale, inject script chống dấu vân tay |
| 14.528 | `Services/GenLoginMigrationService.cs` | C# | Migration profile/cookie từ GenLogin |
| 18.677 | `Services/LicenseGuardService.cs` | C# | HWID, ECDSA verify, vault DPAPI, clock anchor, debugger check |
| 15.475 | `Services/SecurityGuardPolicyService.cs` | C# | `litelogin.guard`, heartbeat, blocklist ký số, báo cáo Telegram |
| 39.983 | `Services/ProxyRelayService.cs` | C# | `LocalProxyBridge` (HTTP CONNECT/SOCKS5), warm pool, `ProxyChecker` |
| 24.205 | `Services/LocalAutomationApiServer.cs` | C# | HTTP loopback API tương thích GenLogin (port 55555/55550) |
| 42.762 | `Testing/SelfTestRunner.cs` | C# | 13 nhóm self-test tích hợp (proxy, CDP, license, API…) |
| 7.091 | `UI/UiTheme.cs` | C# | Palette, font, button factory, style DataGridView |
| 102.077 | `Forms/MainForm.cs` | C# | UI chính, 5 view, tray, footer telemetry, auto-shutdown |
| 41.172 | `Forms/ProfileEditForm.cs` | C# | Form tạo/sửa profile 4 tab |
| 21.996 | `Forms/BulkProxyUpdateForm.cs` | C# | Gán proxy hàng loạt 4 chế độ |
| 6.827 | `Forms/BulkCreateForm.cs` | C# | Tạo nhanh nhiều profile |
| 7.517 | `Forms/CookieManagerForm.cs` | C# | Import/export cookie qua CDP |
| 5.843 | `Forms/ActivationForm.cs` | C# | Nhập HWID + license key |
| 15.640 | `Server/ServerProgram.cs` | C# | ASP.NET minimal API license/heartbeat/blocklist/Telegram |
| 405 | `Server/LiteLogin.Server.csproj` | MSBuild XML | Project server (net9.0) |
| 14.883 | `Setup/SetupProgram.cs` | C# | Installer WinForms, giải nén payload nhúng |
| 987 | `Setup/LiteLogin.Setup.csproj` | MSBuild XML | Project installer, nhúng EXE + guard |
| 55.603 | `AdminKeyTool/AdminProgram.cs` | C# | Keygen ECDSA, ký guard/blocklist, điều khiển server |
| 788 | `AdminKeyTool/LiteLogin.Admin.csproj` | MSBuild XML | Project admin |
| 270 | `AdminKeyTool/owner_ecdsa_keypair.json` | JSON | Keypair owner (có private key — xem cảnh báo) |
| 504 | `Run-LiteLogin.bat` | Batch | Chạy nhanh bản build |
| 1.145 | `CAP_NHAT_VA_MO_LITELOGIN.bat` | Batch | Build + chạy bản cập nhật |
| 20.681 | `Assets/LiteLogin.ico` | ICON | Icon ứng dụng |

Tổng: **13.663 dòng C#** trên 25 file, 4 project độc lập.

### 3.2. Cây thư mục

```
LiteLogin/
├── LiteLogin.csproj                  # project chính
├── Program.cs
├── Models/                           # 1 file
├── Services/                         # 12 file
├── Forms/                            # 5 file
├── UI/                               # 1 file
├── Testing/                          # 1 file
├── Server/                           # 1 project ASP.NET
├── Setup/                            # 1 project installer
├── AdminKeyTool/                     # 1 project keygen + keypair
├── Assets/                           # icon
└── *.bat                            # script build/chạy
```

### 3.3. Những gì KHÔNG có trong artifact

- Không có `ReleaseApp/Portable/LiteLogin.exe` dù `Setup/LiteLogin.Setup.csproj:20-21` tham chiếu tới nó. Hệ quả: project Setup **không build được** nếu không có bước đóng gói trước.
- Không có `bin/`, `obj/`, `.sln`, `global.json`, `NuGet.config`.
- Không có file test project riêng; self-test nằm trong app chính và kích hoạt bằng `--self-test`.
- Không có tài liệu thiết kế, không có migration DB có version, không có schema validation.

## 4. Quy ước trích dẫn trong bộ hồ sơ

- `path:line` — bằng chứng trực tiếp trong source.
- “Suy luận” — kết luận từ đọc code nhưng chưa quan sát runtime.
- “Không xác minh được” — cần binary/runtime mà môi trường không có.

## 5. Tóm tắt phát hiện cấp cao

1. Đây là ứng dụng **quản lý đa profile trình duyệt** theo mô hình “mỗi profile = một thư mục `--user-data-dir` riêng”, dùng Chrome/Edge/Fingerprint-Chromium có sẵn trên máy — không kèm Chromium riêng.
2. Kiến trúc **4 project**: client WinForms, license server ASP.NET, installer, admin keygen.
3. Trọng tâm kỹ thuật không nằm ở UI mà ở **3 hệ thống con**: điều khiển tiến trình trình duyệt, proxy relay không hop thừa, và CDP chống dấu vân tay.
4. Có **cơ chế license nhiều lớp**: chữ ký ECDSA P-256, HWID, vault DPAPI, clock anchor chống lùi giờ, heartbeat + blocklist từ xa, và kiểm tra SHA-256 file EXE qua `litelogin.guard`.
5. Chất lượng code ở mức cao so với công cụ nội bộ: có atomic write, clone chọn lọc, warm pool, self-test tích hợp. Điểm yếu chính là **phụ thuộc Windows/registry/Win32**, **hardcode đường dẫn cá nhân trong installer**, và **private key nằm cùng repo**.

Các phần tiếp theo đi sâu từng hệ thống con.
