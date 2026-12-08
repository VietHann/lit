# PROGRESS — Nghiên cứu LiteLogin

## Trạng thái tổng

| Hạng mục | Trạng thái |
|---|---|
| Kiểm kê artifact | ✅ Hoàn tất (33 file, 11 thư mục) |
| Xác minh bằng REA | ✅ Hoàn tất — không có binary |
| Đọc source | ✅ Hoàn tất (25 file `.cs`, 13.663 dòng) |
| Tài liệu hóa | ✅ Hoàn tất 15 file |
| Phân tích binary (Ghidra/Hopper) | ⛔ Không thực hiện được — không có PE/DLL |
| Build & chạy self-test | ⛔ Không thực hiện được — thiếu `dotnet` SDK |
| Kiểm chứng runtime | ⛔ Không thực hiện — môi trường Linux, không chạy file Windows |

## Tiến độ theo module

| # | Module | File nguồn | Tài liệu | Trạng thái |
|---|---|---|---|---|
| 01 | Phương pháp & kiểm kê | — | `00-phuong-phap-va-kiem-ke.md` | ✅ |
| 02 | Kiến trúc tổng thể | 4 `.csproj` | `01-kien-truc-tong-the.md` | ✅ |
| 03 | Khởi động / bảo mật / license | `Program.cs`, `LicenseGuardService`, `SecurityGuardPolicyService` | `02-khoi-dong-bao-mat-va-ban-quyen.md` | ✅ |
| 04 | Lưu trữ & profile | `StorageService`, `Models/AppModels.cs` | `03-luu-tru-va-quan-ly-profile.md` | ✅ |
| 05 | Vòng đời trình duyệt | `BrowserRunnerService`, `WindowArrangerService`, `BrowserDetector` | `04-quan-ly-tien-trinh-trinh-duyet.md` | ✅ |
| 06 | Proxy engine | `ProxyRelayService` | `05-proxy-engine.md` | ✅ |
| 07 | CDP & fingerprint | `CdpEnvironmentController` | `06-cdp-va-chong-dau-van-tay.md` | ✅ |
| 08 | Automation API & cookie | `LocalAutomationApiServer`, `CdpCookieService` | `07-automation-api-va-cookie.md` | ✅ |
| 09 | Giao diện | `MainForm`, 5 Forms, `UiTheme` | `08-giao-dien-nguoi-dung.md` | ✅ |
| 10 | Server / Telegram / Admin | `ServerProgram`, `AdminProgram` | `09-server-telegram-va-admin.md` | ✅ |
| 11 | Cài đặt & phát hành | `SetupProgram`, `.bat`, csproj | `10-cai-dat-va-phat-hanh.md` | ✅ |
| 12 | Self-test | `SelfTestRunner` | `11-self-test.md` | ✅ |
| 13 | Hiệu năng | toàn bộ service | `12-hieu-nang-va-toi-uu.md` | ✅ |
| 14 | Migration GenLogin | `GenLoginMigrationService` | `13-migration-tu-genlogin.md` | ✅ |
| 15 | Rủi ro & giới hạn | toàn bộ | `14-rui-ro-va-gioi-han.md` | ✅ |

## Bằng chứng REA

| Evidence ID | Nội dung |
|---|---|
| `ev_3447a406ea061a83abafaf9ab1f77f800386c9ff1822af9a3b3c9f382d63af15` | `inspect_desktop_application` — 0 runtime candidate, 0 component |
| `ev_1e3a4e7ad47dc678773b742115c49d2e6458c9f1fdf5e04ad83c6b27e6ae130b` | `inspect_artifact` — 44 node, 33 file, 11 thư mục, 0 symlink |

## Số liệu đã xác minh

| Số liệu | Giá trị | Cách xác minh |
|---|---|---|
| Tổng số file | 33 | `find -type f` (trước khi tạo `research/`) |
| Tổng thư mục | 11 | `find -type d` (gồm root, trước `research/`) |
| File C# | 25 | `find -name '*.cs'` |
| Dòng C# | 13.663 | `cat *.cs | wc -l` |
| Project | 4 | 4 `.csproj` |
| Endpoint automation | 7 nhóm route | đọc `LocalAutomationApiServer.RouteRequestAsync` |
| Endpoint server | 8 route | đọc `ServerProgram.cs` |
| Self-test | 13 nhóm | đọc `SelfTestRunner.RunAllAsync` |

## Giới hạn đã ghi nhận

1. **Không có EXE/DLL/PDB/ZIP** trong artifact → Ghidra 12.2 và Hopper 6.6.4 không có đối tượng phân tích. Đây là kết luận có bằng chứng REA.
2. **Không có `dotnet` SDK** → không build, không chạy `--self-test`, không tái tạo bản phát hành.
3. **Không có `ReleaseApp/Portable/LiteLogin.exe`** dù `Setup/LiteLogin.Setup.csproj` tham chiếu → setup không build được từ repo trần.
4. **Không kiểm chứng runtime** — mọi kết luận về hành vi là suy luận từ source.
5. **Không phân tích binary phát hành thật** — source có thể khác bản build mà người dùng chạy.
6. **Không in bí mật** — private key owner và token Telegram không xuất hiện trong tài liệu.

## Việc còn lại (nếu muốn mở rộng)

- [ ] Lấy binary phát hành thật, xác minh SHA-256 với guard, chạy REA/Ghidra đối chiếu source.
- [ ] Chạy `LiteLogin.exe --self-test` trên Windows có Chrome để lấy log thực tế.
- [ ] Benchmark “click → tab ready” với 1/10/50 profile.
- [ ] Đo throughput proxy thực tế với proxy JP/KR/US để xác nhận tối ưu buffer.
- [ ] Kiểm tra fingerprint bằng creepjs/bot.sannysoft trên profile có spoof.
- [ ] Review luồng cấp phát license end-to-end với server thật.

## Ghi chú phương pháp

- Mọi trích dẫn dạng `path:line` đã được đối chiếu lại với file nguồn tại thời điểm viết.
- Các kết luận suy luận được đánh dấu rõ trong từng tài liệu.
- Không có file gốc nào bị sửa; chỉ tạo mới trong `research/`.
