# 11 — Self-test tích hợp

## 1. Vì sao self-test nằm trong app

LiteLogin không có test project riêng. Thay vào đó `--self-test` chạy **13 nhóm kiểm chứng** ngay trong binary, dùng chính các service thật:

```
LiteLogin.exe --self-test
```

`Program.Main` chặn sớm (`Program.cs:17-20`) — trước cả guard/license, nên có thể test trên máy dev chưa có guard. Kết quả trả về mã thoát 0/khác 0, log ra console.

### 1.1. Harness

`SelfTestRunner.RunAllAsync` (`Testing/SelfTestRunner.cs:17-48`):

- tạo thư mục tạm `LiteLogin_Test_<8hex>`;
- mỗi test bọc `CheckAsync(name, func)`, đo thời gian, đếm `passed/failed`;
- in `[PASS] ... (N ms)` hoặc `[FAIL] name: message`;
- `Assert(condition, message)` (`:797`) ném exception nếu sai.

Thiết kế này cho phép chạy như smoke test trong CI (nếu có Windows runner).

## 2. Danh sách kiểm chứng

| # | Tên | Kiểm chứng điều gì | Dòng |
|---|---|---|---|
| 1 | Proxy parser | 4 định dạng, password chứa `:`, scheme override | `:54-63` |
| 2 | Storage CRUD + clone + cache | atomic save, clone giữ cookie, dọn cache không mất cookie | `:65-99` |
| 3 | HTTP proxy auth injection | bridge chèn `Proxy-Authorization: Basic` đúng | `:101-144` |
| 4 | SOCKS5 RFC1928/1929 | greeting, auth, CONNECT, tunnel dữ liệu | `:145-213` |
| 5 | Cookie CDP roundtrip | parse 4 format + import/export qua Chromium headless thật | `:214-233` |
| 6 | V8 timezone/locale | `Asia/Seoul` + `ko-KR` áp dụng đúng trong JS | `:234-363` |
| 7 | RAM footprint | khởi tạo `MainForm` offscreen, đo WorkingSet | `:364-387` |
| 8 | ECDSA license | verify token đúng, từ chối token bị sửa | `:388-406` |
| 9 | Guard hash | `litelogin.guard` + SHA-256 exe | `:407-417` |
| 10 | Automation API | gọi `LocalAutomationApiServer` route GenLogin | `:418-446` |
| 11 | Fingerprint hybrid | Fingerprint-Chromium 150 + CDP v2 stealth | `:447-513` |
| 12 | CONNECT abort | đóng socket upstream < 600 ms khi client abort | `:514-579` |
| 13 | Direct MV3 + warm pool | direct proxy auth zero-hop + SOCKS5 warm 0-RTT | `:580-796` |

## 3. Những test đáng chú ý

### 3.1. Test 2 — bảo vệ cookie

Đây là test có giá trị cao nhất về mặt nghiệp vụ:

```csharp
File.WriteAllBytes(cacheDir/dummy_cache.bin, 65536 bytes);
File.WriteAllText(netDir/Cookies, "KEEP_ME");

storage.CleanProfileCache(profile.Id);

Assert(freed >= 65536);
Assert(!Directory.Exists(cacheDir));
Assert(File.Exists(netDir/Cookies));   // MUST remain
```

Nó chứng minh dọn cache **không** xoá phiên đăng nhập — đúng yêu cầu sống còn của tool nuôi account.

### 3.2. Test 5 — CDP roundtrip thật

Test này yêu cầu có Chromium/Chrome trên máy. Nếu không, nó sẽ fail hoặc skip tuỳ môi trường. Đây là điểm **không chạy được trong môi trường phân tích hiện tại** (Linux, không có Chrome Windows).

### 3.3. Test 6 — timezone trong V8

Test mở Chromium headless, điều hướng tới trang, đọc `Intl.DateTimeFormat().resolvedOptions().timeZone` và `navigator.language` để xác nhận override. Đây là kiểm chứng end-to-end cho `CdpEnvironmentController`.

### 3.4. Test 12 — teardown < 600 ms

Đo thời gian từ lúc client đóng kết nối tới lúc socket upstream được giải phóng. Mục tiêu: tránh rò rỉ socket khi tool automation huỷ request liên tục. Ngưỡng 600 ms là hợp lý cho loopback.

### 3.5. Test 13 — warm pool 0-RTT

Kiểm tra socket SOCKS5 đã auth sẵn trong pool được checkout mà không cần round-trip mới. Đây là tối ưu quan trọng khi proxy ở xa (JP/KR/US).

## 4. Hạn chế của self-test

1. **Không chạy được nếu thiếu Chrome/Chromium** — test 5, 6, 11, 13 phụ thuộc browser thật.
2. **Không kiểm tra UI interaction** — chỉ đo RAM của `MainForm`, không mô phỏng click.
3. **Không kiểm tra license server** — không có test HTTP server.
4. **Không kiểm tra guard signature thật** — test 9 có thể dùng chế độ dev bỏ qua hash.
5. **Không có test fingerprint detection** — không đánh giá site có phát hiện spoof hay không.
6. **Không có test đa luồng** cho `StorageService.Save` (hai thread ghi đồng thời).
7. **Kết quả không được lưu tự động** — chỉ in console; người chạy phải copy log.

## 5. Đánh giá

Việc nhúng self-test vào binary là quyết định tốt cho sản phẩm desktop không có CI:

- người dùng có thể tự kiểm tra sau khi cài;
- hỗ trợ debug từ xa (“chạy `--self-test` rồi gửi log”);
- buộc code phải giữ API test được (static service, constructor injection).

Đổi lại: binary lớn hơn, và một số test có thể fail trên máy thiếu Chrome gây hiểu nhầm. Nên có cờ `--self-test=basic` để bỏ các test phụ thuộc browser.
