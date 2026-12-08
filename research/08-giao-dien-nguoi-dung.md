# 08 — Giao diện người dùng

## 1. Triết lý thiết kế

UI mô phỏng dashboard kiểu GenLogin/Chromium profile manager: sidebar tối, workspace sáng, card trắng, pill trạng thái màu. Mục tiêu là **thao tác nhanh trên nhiều profile** chứ không phải dashboard phân tích.

Palette lấy từ `UI/UiTheme.cs:8-39` — phong cách Tailwind Slate/Blue:

| Vai trò | Màu |
|---|---|
| Sidebar | `#0F172A` |
| Sidebar hover / active | `#1E293B` / `#2563EB` |
| Workspace | `#F1F5F9` |
| Card | `#FFFFFF` |
| Border | `#E2E8F0` |
| Primary | `#2563EB` |
| Success | `#10B981` |
| Danger | `#EF4444` |
| Text | `#0F172A` / `#64748B` |

Font: Segoe UI 9.5 (regular/bold), 8.5 (small), 13/14.5 (title/brand), Consolas 9.2 (mono).

## 2. Bố cục `MainForm`

```
┌──────────────────────────────────────────────────────────────┐
│  ⚡ LiteLogin          │  Workspace (5 view)                │
│  Native C# • Ultra-... │                                    │
│                        │                                    │
│  🗂 Quản lý Profile    │  ┌─ Card ───────────────────────┐  │
│  📁 Nhóm / Thư mục     │  │ Toolbar + DataGridView      │  │
│  🌐 Kho Proxy          │  │                              │  │
│  🧩 Tiện ích           │  │                              │  │
│  ⚙ Cài đặt            │  └──────────────────────────────┘  │
├──────────────────────────────────────────────────────────────┤
│ Tổng: 42 | Chạy: 3 | API: 55555+55550 | 🔐 ...  RAM: 78 MB │
└──────────────────────────────────────────────────────────────┘
```

`InitializeWindow` (`Forms/MainForm.cs:98-120`): 1340×780, min 1060×620, `DoubleBuffered = true`, icon lấy từ chính EXE.

### 2.1. Sidebar

`BuildLayout` (`:154-319`):

- Nút nav dựng bằng `FlowLayoutPanel` (`:220-227`), mỗi nút có emoji + text.
- `SwitchNav(index)` (`:320-344`) đổi `Visible` của các panel — **không dùng `TabControl`**, nên giữ được style phẳng.
- Footer có 2 label: trái là thống kê, phải là RAM + HWID.

### 2.2. Footer telemetry

`UpdateFooterTelemetry` (`:2046-2087`) chạy mỗi giây:

- đồng bộ network clock mỗi **180 giây**;
- heartbeat/blocklist mỗi **20 giây** (`counter % 20 == 10`);
- phát hiện hết hạn → auto shutdown;
- cập nhật `Tổng / Chạy / API / License`;
- cập nhật RAM + HWID mỗi **3 giây** (tránh `Process.GetCurrentProcess()` quá thường xuyên).

Dòng license chuyển màu đỏ khi còn dưới 1 giờ (`:2076-2079`).

## 3. View Quản lý Profile

### 3.1. Cột grid

`SetupProfileGridColumns` (`:480-601`):

| Cột | Width | Ghi chú |
|---|---|---|
| `ColCheck` | 40 | checkbox chọn hàng loạt, header toggle all |
| `ColOrder` | 78 | `ApiId` |
| `ColName` | Fill 180 | tên profile |
| `ColGroup` | 115 | nhóm |
| `ColTags` | 115 | tags |
| `ColProxy` | 250 | proxy + quốc gia, có nút check nhanh |
| `ColStatus` | 122 | pill trạng thái |
| `ColNotes` | Fill 140 | **sửa trực tiếp trên grid** |
| `ColLastOpen` | 115 | thời điểm mở gần nhất |
| `ColAction` | 138 | nút mở/đóng + menu |

Điểm đáng chú ý:

- Sửa `Notes` trực tiếp: `CellEndEdit` gọi `_storage.Save()` (`:589-598`) — không cần mở form.
- Click vùng phải `ColProxy` (32 px cuối) → check proxy nhanh (`:548-556`).
- Click vùng phải `ColAction` (38 px cuối) → mở context menu; vùng còn lại → toggle start/stop (`:558-572`).
- Double-click (trừ checkbox/notes/action) → mở form sửa (`:575-587`).

### 3.2. Vẽ cell tùy biến

`OnProfileGridCellPainting` (`:603+`) vẽ:

- **pill trạng thái** màu theo `ProfileRunStatus`;
- **badge proxy** kèm cờ quốc gia và màu theo latency;
- **nút hành động** dạng icon.

Đây là lý do UI trông “hiện đại” dù là WinForms thuần: mọi thứ được `Graphics.FillPath`/`DrawString` thủ công thay vì control con.

### 3.3. Context menu

`BuildProfileContextMenu` (`:772-890`) gồm: mở/đóng, sửa, nhân bản, xoá, export ZIP, check proxy, dọn cache, reset site data, copy HWID…

## 4. Các view còn lại

| View | Builder | Chức năng chính |
|---|---|---|
| Groups | `BuildGroupsView` (`:891-971`) | CRUD nhóm, đếm profile |
| Proxies | `BuildProxiesView` (`:972-1032`) | kho proxy dùng chung, check all, auto-assign |
| Extensions | `BuildExtensionsView` (`:1033-1090`) | thư mục extension dùng chung |
| Settings | `BuildSettingsView` (`:1091-1249`) | đường dẫn Chrome/Edge, browser mặc định, URL, ngôn ngữ, kích thước cửa sổ, số cột tile, thông tin dung lượng |

### 4.1. Settings

Các trường (`:1104-1249`):

- `chrome.exe`, `msedge.exe` path + nút browse;
- browser mặc định;
- URL khởi động mặc định;
- ngôn ngữ (`--lang`);
- kích thước cửa sổ mặc định;
- số cột khi tile cửa sổ;
- thông tin dung lượng database/profiles, nút dọn cache toàn bộ.

`RefreshSettingsDiskInfo` (`:1393-1406`) tính dung lượng trên background thread để không treo UI.

## 5. Các form phụ

### 5.1. `ProfileEditForm` (986 dòng)

4 tab (`Forms/ProfileEditForm.cs:141-151`):

1. **Thông tin cơ bản** (`:181`): tên, nhóm, tags, notes, engine, kích thước, URL, hành vi.
2. **Proxy & Kết nối** (`:270`): protocol, host, port, user/pass, rotation pool, auto-geo, test button.
3. **Môi trường & Tiện ích** (`:382`): UA, language, timezone, WebRTC leak, mute, extension paths, custom args.
4. **Fingerprint & Bảo mật** (`:832`): spoof toggle, seed, WebGL vendor/renderer, hardware concurrency, device memory, screen size.

Form dùng `AutoScroll` và layout thủ công theo toạ độ — không dùng `TableLayoutPanel`, nên thêm trường phải sửa `y +=` thủ công. Đây là nợ kỹ thuật rõ ràng.

### 5.2. `BulkProxyUpdateForm` (601 dòng)

4 chế độ gán (`:116-122`), preview grid, test song song 8 luồng, áp dụng hàng loạt. Chi tiết ở `05-proxy-engine.md`.

### 5.3. `CookieManagerForm` (203 dòng)

- Hiển thị cookie hiện tại của profile qua CDP.
- Import từ text (4 định dạng), export JSON.
- Xoá cookie theo domain.

### 5.4. `BulkCreateForm` (197 dòng)

Tạo N profile với tên theo pattern `{prefix} {i}`, chọn nhóm, engine, proxy mặc định.

### 5.5. `ActivationForm` (161 dòng)

- Hiển thị HWID (read-only, có nút copy).
- Nhập license key.
- Gọi `ActivateAndSaveLicense`, hiển thị lỗi cụ thể.

## 6. Tray và vòng đời cửa sổ

`InitializeSystemTray` (`:122-142`):

- Menu: mở dashboard, sắp xếp cửa sổ, thoát hẳn.
- Double-click → `RestoreFromTrayOrActivate`.

`OnFormClosing` (`Forms/MainForm.cs:2319-2383`):

- Nếu còn browser đang chạy và người dùng chưa xác nhận → hỏi lại.
- Đóng tất cả browser (graceful) rồi mới thoát.
- `_explicitQuitAllConfirmed` phân biệt “thu nhỏ xuống tray” và “thoát hẳn”.

Đây là chi tiết quan trọng: người dùng bấm X thường chỉ muốn ẩn, không muốn kill 20 profile đang nuôi.

## 7. Điểm mạnh / yếu của UI

**Mạnh**

- Mật độ thông tin cao, thao tác nhanh, không cần mở form cho việc thường gặp.
- Vẽ pill/badge thủ công cho cảm giác hiện đại.
- Tray + auto-shutdown license hoạt động nhất quán.
- Không phụ thuộc thư viện UI bên thứ ba → dung lượng nhỏ.

**Yếu**

- `MainForm` 2.468 dòng, trộn layout + logic + license polling + grid painting.
- Không có accessibility (screen reader), không hỗ trợ high-contrast theme.
- Layout toạ độ tuyệt đối → khó bảo trì, dễ lệch khi đổi font/DPI.
- Không có undo cho thao tác xoá hàng loạt.
- Không có tìm kiếm/lọc theo text trong grid profile (chỉ lọc theo group) — hạn chế khi có hàng trăm profile.
