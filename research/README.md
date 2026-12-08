# Hồ sơ nghiên cứu LiteLogin

Bộ tài liệu phân tích chuyên sâu thư mục `/home/vietlv/tools_thue/LiteLogin` — ứng dụng quản lý đa profile trình duyệt viết bằng C# WinForms trên .NET 9.

## Đọc theo thứ tự

| # | Tài liệu | Nội dung |
|---|---|---|
| 00 | [Phương pháp & kiểm kê](00-phuong-phap-va-kiem-ke.md) | Công cụ, phạm vi, bằng chứng REA, bảng file |
| 01 | [Kiến trúc tổng thể](01-kien-truc-tong-the.md) | 4 project, sơ đồ thành phần, phân lớp |
| 02 | [Khởi động, bảo mật & bản quyền](02-khoi-dong-bao-mat-va-ban-quyen.md) | Guard, ECDSA, HWID, clock anchor, heartbeat |
| 03 | [Lưu trữ & quản lý profile](03-luu-tru-va-quan-ly-profile.md) | Schema JSON, atomic write, clone, cache, ZIP |
| 04 | [Quản lý tiến trình trình duyệt](04-quan-ly-tien-trinh-trinh-duyet.md) | Lifecycle, launch args, patch profile, health timer |
| 05 | [Proxy engine](05-proxy-engine.md) | Parser, bridge, warm pool, SOCKS5, rotation |
| 06 | [CDP & chống dấu vân tay](06-cdp-va-chong-dau-van-tay.md) | Auto-attach, timezone/locale, JS spoof |
| 07 | [Automation API & cookie](07-automation-api-va-cookie.md) | Route GenLogin, cookie 4 định dạng |
| 08 | [Giao diện người dùng](08-giao-dien-nguoi-dung.md) | Sidebar, grid, painting, form, tray |
| 09 | [Server, Telegram & Admin](09-server-telegram-va-admin.md) | Heartbeat server, blocklist, keygen |
| 10 | [Cài đặt & phát hành](10-cai-dat-va-phat-hanh.md) | Installer, migration, quy trình build |
| 11 | [Self-test](11-self-test.md) | 13 nhóm kiểm chứng tích hợp |
| 12 | [Hiệu năng & tối ưu](12-hieu-nang-va-toi-uu.md) | RAM, CPU, latency, throughput, I/O |
| 13 | [Migration từ GenLogin](13-migration-tu-genlogin.md) | Import profile + chuyển cookie nóng |
| 14 | [Rủi ro & giới hạn](14-rui-ro-va-gioi-han.md) | Lỗ hổng, giới hạn phân tích, khuyến nghị |
| — | [PROGRESS](PROGRESS.md) | Trạng thái, số liệu xác minh, việc còn lại |

## Tóm tắt nhanh

- **Stack:** .NET 9 (`net9.0-windows`), WinForms, PerMonitorV2; server `net9.0` minimal API.
- **Kiến trúc:** 4 project độc lập — client, license server, installer, admin keygen.
- **Cơ chế lõi:** mỗi profile = một `--user-data-dir` riêng; điều khiển qua Chromium CDP; proxy relay loopback có warm pool; fingerprint qua CDP + cờ native.
- **Bảo vệ:** guard ký ECDSA + SHA-256 EXE, HWID, DPAPI vault, clock anchor chống lùi giờ, heartbeat + blocklist từ xa.
- **Không có trong artifact:** EXE/DLL/PDB → không phân tích nhị phân được; không có `dotnet` SDK → không build/chạy self-test.

## Quy ước

- `path:line` = bằng chứng trực tiếp trong source.
- “Suy luận” = kết luận từ đọc code, chưa quan sát runtime.
- “Không xác minh được” = cần binary/runtime mà môi trường không có.

## Giới hạn

Xem chi tiết ở [14-rui-ro-va-gioi-han.md](14-rui-ro-va-gioi-han.md). Tóm tắt: không có binary để decompile; không có toolchain để build; không thực thi file nào; không in bí mật (private key, token).
