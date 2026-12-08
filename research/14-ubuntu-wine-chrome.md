# Thử nghiệm Chrome Linux với LiteLogin qua Wine

## Bằng chứng

- LiteLogin dùng `Process.Start` và giữ `Process` để quản lý vòng đời profile. Trỏ trực tiếp đến Chrome Linux qua Wine có thể mở Chrome nhưng trả về `null`, khiến LiteLogin báo lỗi.
- Chrome Linux nhận đường dẫn Linux; các đường dẫn Windows truyền nguyên trạng có thể tạo thư mục sai tại thư mục làm việc.
- Đã thử cầu nối Winelib (`chrome-bridge.exe.so`) trong `~/.local/share/litelogin-bridge/`: chuyển đường dẫn ổ Wine sang Linux, chạy `/opt/google/chrome/chrome`, giữ tiến trình đến khi Chrome thoát. Chỉ các tham số `--user-data-dir` và `--load-extension` được chuyển đường dẫn.
- Thử riêng qua chính `BrowserRunnerService` với profile tạm và Chrome trực tiếp: trạng thái `Running`, cổng CDP phản hồi, đóng về `Ready` sau khi sửa tranh chấp cleanup trong `Services/BrowserRunnerService.cs`. Không dùng profile hay cookie thực.
- Khi không có bản sửa cleanup, thoát profile gặp `InvalidOperationException` do `Process` bị dispose trong khi thao tác đóng vẫn dùng nó.

## Giới hạn và việc còn lại

- Chưa áp dụng vào bản LiteLogin đang chạy; không sửa tệp dữ liệu trong lúc ứng dụng đang giữ dữ liệu trong bộ nhớ.
- Chưa kiểm chứng proxy xác thực, tiện ích, đa profile đồng thời, các đường dẫn trong custom arguments, hoặc khôi phục sau sự cố. Không nên tin tưởng bảo đảm proxy/cách ly cho đến khi kiểm thử.
- Cầu nối hiện là nguyên mẫu phụ thuộc Wine, winegcc, Chrome tại `/opt/google/chrome/chrome` và Wine prefix hiện tại; chưa phải giải pháp phát hành hoặc cài đặt lâu dài.
- Dữ liệu ứng dụng gốc nằm trong `/tmp/litelogin-wine-build/Data` và có thể bị xóa khi khởi động lại; bản sao thời điểm thử nằm tại `~/.local/share/litelogin-backup/Data-20261208`, không tự cập nhật.

## Kết quả triển khai tiếp theo

- Hai profile thử riêng chạy đồng thời, có hai cổng CDP riêng; đóng profile thứ nhất không đóng profile thứ hai. Một proxy HTTP nội bộ thử nghiệm nhận được yêu cầu, và một proxy nội bộ khác xác nhận thông tin Basic thử nghiệm qua cầu nối proxy của LiteLogin. Không kiểm chứng tất cả loại proxy hay tính năng chống lộ IP.
- Sau khi người dùng đóng phiên cũ, sao chép dữ liệu sang `~/.local/share/LiteLogin-Ubuntu/Data`, cấu hình Chrome qua cầu nối, và khởi chạy bản đã sửa. API trả về hai profile và xác nhận profile người dùng đã chọn ở phiên trước đang chạy; cổng CDP của profile phản hồi.
- Lối tắt ứng dụng: `~/.local/share/applications/litelogin-ubuntu.desktop`. Script mở: `~/.local/share/LiteLogin-Ubuntu/mo-litelogin.sh`. Bản gốc trong `/tmp` được giữ lại, không còn là nơi lưu chính của bản mới.
- Hạn chế còn lại: thử nghiệm proxy chỉ là kiểm tra cục bộ có kiểm soát; không xác nhận IP thực tế, WebRTC, SOCKS, mọi tiện ích hoặc mọi tham số tùy chỉnh. Cầu nối phụ thuộc Wine và Chrome Linux ở đường dẫn hiện tại.
