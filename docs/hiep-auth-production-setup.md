# Hiệp: khởi tạo xác thực Production và kiểm thử SMTP

Ngày 13/12/2026, bổ sung trên PR #49, nền `2fbfa7a5ba5beeacd439b7cbfc48f5658cbf00e4`.

## Phạm vi

- ServerAuthenticationConfiguration kiểm tra cấu hình DB/SMTP, số vòng PBKDF2,
  secret OTP và cờ đăng ký trước khi mở cổng TCP. Khi test có thể truyền hàm đọc
  cấu hình, không phải sửa môi trường của process đang chạy.
- ServerAuthenticationHost tạo dịch vụ đăng nhập/quên mật khẩu và handler một
  lần cho host. Đăng ký dùng cùng hasher, secret và clock theo chính sách hiện tại.
- Program dùng host này và truyền RegistrationHandler vào TcpServer.
- Đăng ký mặc định tắt. Bật cờ mà thiếu IRegistrationRepository sẽ từ chối khởi động;
  không tự thay adapter SQL bằng repository giả để chạy Production.
- SmtpOptions.ToString che toàn bộ trường. Lỗi cấu hình không lặp lại secret hoặc
  connection string. Bản sao secret cấu hình được xóa khi Dispose.
- Cả hai SMTP sender yêu cầu StartTls hoặc SslOnConnect và xác minh chứng thư theo
  mặc định MailKit. Auto bị từ chối; deadline gửi 30 giây; OTP đúng 6 chữ số ASCII.
- ACK remote command bị từ chối khi context timeout hoặc xác thực máy hết hạn;
  service cũng kiểm tra hết hạn trước khi đọc/ghi SQL.

## Kiểm tra tại máy Server

Nạp cấu hình riêng của máy như hiện tại, rồi chạy:

```powershell
dotnet run --project src/NetCafeManager.Server -- --check-auth-config
```

Lệnh chỉ kiểm tra cấu hình xác thực: không mở listener, không kết nối SQL/SMTP,
không gửi email và không in secret. Nó không chứng minh DB/SMTP đang truy cập
được, schema đã đúng hoặc chứng thư TCP/machine keys đã được cấu hình.

| Biến | Yêu cầu |
|---|---|
| NETCAFE_DB_CONNECTION | Có SQL Server và tên database; giữ riêng tại Server |
| NETCAFE_OTP_HASH_SECRET_BASE64 | Ít nhất 32 byte ngẫu nhiên, Base64, ổn định qua restart |
| NETCAFE_SMTP_HOST / PORT | Host/IP và port 1–65535 theo nhà cung cấp, không phải URL |
| NETCAFE_SMTP_SECURITY | StartTls mặc định hoặc SslOnConnect; từ chối Auto |
| NETCAFE_SMTP_USERNAME / PASSWORD | Cung cấp cùng nhau; có thể cùng bỏ trống nếu relay TLS cho phép |
| NETCAFE_SMTP_FROM | Một địa chỉ email, không kèm display name/header khác |
| NETCAFE_SMTP_FROM_NAME | Mặc định NetCafeManager |
| NETCAFE_PBKDF2_ITERATIONS | Trong giới hạn hasher, mặc định giữ 600.000 vòng |
| NETCAFE_REGISTRATION_ENABLED | true/false; mặc định false |

scripts/New-DemoSecrets.ps1 đã đồng bộ lựa chọn còn StartTls/SslOnConnect và giữ
BOM/xuống dòng gốc. Cấu hình riêng đã tạo trước đây không tự bị sửa. Nếu đang
dùng Auto, đổi mode theo nhà cung cấp. Không đưa tệp secret vào Git.

## Ghép adapter của Quân

Quân implement IRegistrationRepository/IRegistrationTransaction theo
[registration-core-handoff.md](registration-core-handoff.md), gồm transaction,
uniqueness và rollback. Không phải sửa RegistrationService hoặc SMTP sender.

Sau khi tạo adapter Production tại Program, truyền nó qua tham số
registrationRepository của ServerAuthenticationHost.CreateForSqlServer và đặt
NETCAFE_REGISTRATION_ENABLED=true. Chỉ truyền adapter mà không bật cờ thì handler
vẫn tắt; chỉ bật cờ mà không truyền adapter thì Server từ chối khởi động.

Tạo host một lần để mọi kết nối dùng chung SessionManager và các giới hạn.
API cũ của AuthenticationSetup vẫn gọi được. Overload mới yêu cầu repository
và sender đăng ký đi cùng nhau, giúp test composition với adapter trong tests.

Khi có SQL adapter, cần test SQL/SMTP thật: tạo Client và tiêu thụ proof cùng
transaction, rollback, cạnh tranh, uniqueness và login sau khi Admin nạp tiền.
Vin nối UI theo DTO và phản hồi Server như tài liệu bàn giao.

## Kiểm thử

```powershell
dotnet build NetCafeManager.sln --configuration Release
dotnet run --project tests/NetCafeManager.AuthSetupSmoke --configuration Release
dotnet run --project tests/NetCafeManager.HiepServerSmoke --configuration Release
dotnet run --project tests/NetCafeManager.RegistrationSmoke --configuration Release
dotnet run --project tests/NetCafeManager.NetworkResilienceSmoke --configuration Release
```

AuthSetupSmoke kiểm tra cấu hình, redaction, cờ bật/tắt, điểm ghép, CLI thật và
ACK hết hạn. Test SMTP dùng socket loopback thật: hai sender phải từ chối server
thiếu STARTTLS và chứng thư self-signed không tin cậy. Không thay trust store,
không gửi email ra ngoài, không tắt xác minh chứng thư để test.
Test ghép service dùng repository/email giả trong tests; không thay thế test
adapter SQL và hộp thư thật sau khi Quân bàn giao.

## Phần còn phụ thuộc

- Chưa có SQL repository đăng ký của Quân; chưa chạy đăng ký Desktop Production.
- Schema/initializer/Outbox thuộc Quân; UI/Wizard/polling Client thuộc Vin.
- Admin đầu tiên, enrollment và vòng đời khóa máy là phần tiếp theo của Hiệp,
  cần thống nhất dữ liệu/API với hai bạn trước khi ghép.
- Worker Supabase cần Outbox/phiên bản dữ liệu; chưa đưa cloud vào đường xử lý LAN.
