# Verification: phần Hiệp, 09/12/2026

Nền GitHub main: `9005319b53587c5f9eaa5680fa8b15ec140fab5e`.
Môi trường local: Windows x64, SDK .NET 11.0.100, target .NET 8,
runtime Microsoft.NETCore.App/WindowsDesktop.App 8.0.34.

## Kết quả local

| Kiểm tra | Kết quả |
|---|---|
| Solution Release, cả 5 project | PASS, 0 warnings / 0 errors |
| RegistrationSmoke, PBKDF2 thật, repository/email giả | 41/41 PASS |
| HiepServerSmoke: login limiter, source limiter, timeout, polling, registration TCP | 21/21 PASS |
| NetworkResilienceSmoke | PASS: 24 clients, 96 requests, abrupt close, malformed frames, restart, timeout |
| FrameProtocolSmoke | PASS |
| ProtocolEnvelopeSmoke | PASS |
| ResponseMetadataSmoke | PASS |
| RequestTimeoutSmoke | PASS |
| NetworkLogSmoke | PASS |
| ClientReconnectSmoke | PASS, gồm xác minh TLS fingerprint |
| MockGatewaySmoke | PASS |
| AuthenticationSmoke, NetworkIntegrationSmoke, RemoteMachineControlSmoke | Build PASS, chưa chạy SQL local |

10 project kiểm thử không phụ thuộc SQL đã chạy thành công. Sau khi thêm source
limiter cuối cùng, build lại solution và chạy lại HiepServerSmoke: 21/21 PASS.
Các test registration TCP dùng socket/frame thật trên loopback, nhưng context
handshake và SQL/email adapter là test-only; đây không phải kiểm thử đăng ký
Production end-to-end hoặc chứng minh SMTP đã gửi được email thật.

Local restore dùng package cache đã có và `NuGetAudit=false` vì nguồn package
bị giới hạn trong môi trường làm việc. Kết quả này không bao gồm kiểm tra lỗ hổng
NuGet; workflow GitHub giữ NuGet audit mặc định.

## CI và tích hợp cần chạy tiếp

- check-registration-core.yml chạy core, server security và TCP resilience trên
  Windows/Ubuntu. Trạng thái GitHub Actions cần xem trên PR của nhánh này.
- check-admin-operations.yml chạy RemoteMachineControlSmoke với SQL Server CI;
  test bổ sung kiểm tra polling trả lại cùng CommandId, không sửa heartbeat,
  từ chối tên máy sai và xác thực máy hết hạn. Local mới xác nhận build.
- Cần adapter SQL đăng ký của Quân và UI/Gateway của Vin trước khi kiểm thử
  đăng ký thật, SMTP thật, rollback và cạnh tranh giữa nhiều process Server.

Kiểm tra toàn vẹn trước khi push: đối chiếu blob SHA với 223 file trên main.
Chỉ có 9 file có sẵn được sửa, tất cả thuộc Server/Shared và SQL smoke cho Server;
20 file mới thuộc core, tests, workflow và docs. Không sửa Client hoặc database/.
