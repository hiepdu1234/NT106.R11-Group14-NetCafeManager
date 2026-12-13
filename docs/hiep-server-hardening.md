# Phần Hiệp: registration, login và kênh điều khiển Server

Nền: main `9005319b53587c5f9eaa5680fa8b15ec140fab5e`, ngày 09/12/2026.

Bổ sung 13/12: [hiep-auth-production-setup.md](hiep-auth-production-setup.md)
ghi cấu hình Production, điểm ghép SQL trong Program, SMTP TLS và kiểm tra ACK hết hạn.

## Thay đổi

- Đưa Registration Core đã bàn giao trước đây vào repository: DTO, OTP HMAC,
  verification token dùng một lần, PBKDF2 và SMTP adapter yêu cầu TLS.
- Bổ sung RegistrationTcpHandler và điểm ghép tùy chọn trong TcpServer. Handler
  yêu cầu máy đã handshake còn hiệu lực, không có phiên đăng nhập đang hoạt động,
  kiểm tra JSON chặt và từ chối trường lạ như Role/Balance.
- Một handler dùng chung cho host giới hạn 30 request đăng ký/phút/máy, tối đa
  3 request gửi email/phút/máy. ID nguồn lấy từ handshake, không lấy từ envelope.
- LoginAttemptLimiter: 5 lần xác minh mật khẩu thất bại trong 5 phút thì chặn
  thêm 5 phút. Phản hồi vẫn là AUTH_INVALID_CREDENTIALS. Đăng nhập thành công
  xóa bộ đếm. Request bị chặn không kéo dài thời gian chặn.
- Giới hạn đăng nhập dùng ID tài khoản sau khi repository tra cứu, để các alias
  mà collation database coi là cùng tài khoản dùng chung ngân sách. Tài khoản
  không tồn tại dùng khóa username; kiểm tra tối đa 50 ký tự trước truy vấn.
- Mỗi định danh chỉ có một lượt xác minh đang thực hiện. Hủy yêu cầu/lỗi dịch vụ
  giải phóng lượt, không tính thành một lần nhập sai. Bộ nhớ giới hạn 10.000 mục,
  dọn mục hết hạn và từ chối khi đầy thay vì xóa bộ đếm đang khóa/đang sử dụng.
- Server nhận MACHINE_REMOTE_COMMAND_POLL đã có trong PR #48. Máy phải handshake
  hợp lệ; trạng thái timeout/hết hạn bị từ chối. Danh tính lấy từ context.
- PollAsync đọc trạng thái máy và lấy lệnh qua hàng đợi hiện tại; tiếp tục dùng
  cùng CommandId đến khi ACK. Polling không cập nhật LastHeartbeatAtUtc và không
  hồi sinh kết nối. Heartbeat vẫn nhận lệnh như trước để tương thích.
- Heartbeat: interval 30 giây, mốc nghi ngờ 45 giây, timeout 60 giây, grace 5 giây.
  Server mặc định đóng socket khi quá 65 giây kể từ lần nhận heartbeat hợp lệ.
  Chu kỳ kiểm tra mặc định là 1 giây nên việc đóng có thể muộn thêm tối đa khoảng
  một chu kỳ kiểm tra và độ trễ lập lịch. Override heartbeatTimeout trong tests
  giữ nguyên ý nghĩa, không tự cộng grace.
- HeartbeatTimeoutPolicy.GetHealth cung cấp Unknown/Healthy/AwaitingHeartbeat/
  Disconnected. Đây là tình trạng kết nối, không thay các giá trị nghiệp vụ
  Trong/DangSuDung/Khoa/BaoTri/SuCo. Phần UI hiển thị thuộc Vin.

## Tích hợp với Quân và Vin

### Quân

Implement IRegistrationRepository và IRegistrationTransaction theo
[registration-core-handoff.md](registration-core-handoff.md): cùng transaction
cho tạo tài khoản/tiêu thụ proof, khóa giữa các process, ràng buộc unique, rollback.
Migration, NetCafeDbContext, initializer, EmailVerified và Outbox vẫn thuộc phần
database. Bản này không sửa schema, entity hoặc dữ liệu thật.

### Hiệp tại composition root

Khi adapter SQL sẵn sàng, tạo một RegistrationService với repository Production,
MailKitRegistrationCodeSender, hasher và secret OTP ổn định ít nhất 32 byte.
Tạo một RegistrationTcpHandler dùng chung và truyền qua named argument
registrationHandler của TcpServer. Hiện Program chưa bật đăng ký thật vì không
cài adapter giả trong Production. Các endpoint vẫn yêu cầu TLS theo cấu hình LAN.

### Vin

- Nối UI/Gateway với ba DTO đăng ký, bỏ OTP demo; thời hạn OTP 5 phút, 5 lần sai,
  resend 30 giây; password 8–64 ký tự, nhập ở bước Complete.
- ClientController.RemoteCommands hiện chỉ bật polling với Mock. Sau kiểm thử
  tích hợp, bật cho TCP thật; giữ vòng đời cancellation/reconnect và retry ACK.
- Dùng mốc Shared cho UI chờ heartbeat; không báo mất kết nối máy khi chỉ mất
  Internet tới cloud. TCP thật và polling vẫn là request/response, chưa phải push.

## Giới hạn có chủ đích

- Registration SQL/UI/SMTP thật chưa tích hợp. Core tests dùng repository/email
  giả chỉ trong project tests; TCP smoke dùng frame/socket thật trên loopback.
- Giới hạn login/nguồn đăng ký lưu trong một process, mất khi restart và không
  chia sẻ giữa nhiều Server. Nếu triển khai nhiều instance cần adapter dùng chung.
- Lookup tài khoản vẫn diễn ra trước limiter; limiter bảo vệ bước xác minh hash,
  không thay thế giới hạn kết nối/request tổng ở biên mạng.
- Admin bootstrap, enrollment/revoke/rotate/protect khóa máy chưa có trong bản này.
- Supabase/Outbox chưa tích hợp. Database tại tiệm vẫn là nguồn chính theo thiết
  kế đã chốt; cloud giai đoạn đầu chỉ xem trạng thái. Cần Outbox của Quân trước
  khi ghép worker đồng bộ, retry, idempotency và phiên bản dữ liệu.

## Kiểm thử

```powershell
dotnet build NetCafeManager.sln --configuration Release
dotnet run --project tests/NetCafeManager.RegistrationSmoke --configuration Release
dotnet run --project tests/NetCafeManager.HiepServerSmoke --configuration Release
dotnet run --project tests/NetCafeManager.NetworkResilienceSmoke --configuration Release
```

SQL smoke cho command polling được bổ sung trong RemoteMachineControlSmoke,
chạy qua check-admin-operations.yml với database CI riêng. Các test không có SQL
không chứng minh repository Production hoặc SMTP thật đã hoạt động.
