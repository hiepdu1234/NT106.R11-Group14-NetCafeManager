# TCP Protocol Contract – NetCafeManager

Phiên bản 1.1 – Giai đoạn 6. Phương án được người dùng xác nhận Hiệp đã đồng ý.

## Wire contract

Giữ `id` (MessageId), `type` (MessageType), `replyTo` (CorrelationId), `machineId`, `data`.
Bổ sung `sentAtUtc` (ISO 8601 UTC), `isSuccess`, `errorCode`, `message`.
Mỗi thông điệp mới có ID GUID; response có ID riêng, `replyTo` khớp ID request.
Không đổi tên JSON cũ, không xóa DTO kết quả cũ. Trong chuyển đổi, trường mới có thể thiếu.
Khi có cả kết quả trong envelope và DTO, hai kết quả phải nhất quán. `isSuccess` là kết quả nghiệp vụ;
thành công có mã lỗi null (có thể bỏ trường null trên wire); thất bại có mã lỗi và thông báo an toàn.
Không tự suy luận thành công từ việc TCP gửi/nhận thành công. `data` giữ DTO hiện hành, có thể null nếu contract lỗi cho phép.

Từ bản 1.1.0 có thêm `protocolVersion`: thông điệp đầu tiên của kết nối là `PROTOCOL_HELLO`, sau đó mọi request phải mang
phiên bản đã thống nhất. Request không có trường này được hiểu là phiên bản 1. Xem `p1-xac-thuc-hai-lop-va-phien-ban.md`.

## Framing và timeout

Length-prefix 4 byte big-endian, JSON UTF-8, tối đa 65.536 byte payload.
Kiểm tra giới hạn trước cấp phát, đọc đủ, đóng stream khi mất đồng bộ.
Giai đoạn 6: một request đang chờ response trên một kết nối; correlation sai là lỗi giao thức.
Connect 10s, xác thực máy 20s, request 10s từ khi bắt đầu gửi; giới hạn thời gian hàng đợi hoặc cancellation.
Mỗi tab Admin có deadline riêng. Không tự gửi lại thao tác ghi dữ liệu có kết quả chưa rõ.
Giữ chu kỳ Heartbeat hiện tại đến giai đoạn 7.

## DTO, lỗi và an toàn

Dùng NetworkMessageTypes và DTO chung; giữ các loại hiện tại. Server kiểm tra quyền từng request;
MachineId không chứng minh danh tính. Chỉ cho phép request trước xác thực theo danh sách Server đã thống nhất.
Giữ TLS và xác minh chứng thư, xác thực lại máy khi reconnect, yêu cầu đăng nhập lại.
Không ghi password, OTP, session token, Machine Key hoặc payload nhạy cảm; log metadata an toàn.
Mã lỗi mục tiêu (ánh xạ tương thích mã hiện có ở 6.3): INVALID_REQUEST, INVALID_MESSAGE_TYPE,
MACHINE_NOT_VERIFIED, INVALID_CREDENTIALS, UNAUTHORIZED, FORBIDDEN, OTP_INVALID, OTP_EXPIRED,
SESSION_EXPIRED, INSUFFICIENT_BALANCE, OUT_OF_STOCK, INTERNAL_ERROR.
Không gửi stack trace hoặc chi tiết nội bộ cho Client.

## Server Push

Chỉ chuẩn bị contract ở giai đoạn 6; không đưa push bất đồng bộ vào kết nối tuần tự hiện tại.
Push có ID riêng, không cần replyTo; CommandId và ACK, chống trùng, lưu lệnh và fallback được triển khai ở giai đoạn 7.

## Phân công và nghiệm thu

Client: Gateway, Agent, timeout, UI, client smoke. Hiệp: TcpServer, ResponseFactory, Handler,
authorization, lỗi nghiệp vụ, server smoke. Shared và kiểm thử tích hợp: phối hợp review.
Nghiệm thu: Build, smoke test, framing/correlation/timeout/cancellation, logging, auth,
Admin lazy loading, Mock và TCP thật; không thay đổi Heartbeat ở giai đoạn 6.
