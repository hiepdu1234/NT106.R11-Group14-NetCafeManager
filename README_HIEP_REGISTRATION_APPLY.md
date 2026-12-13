# Phần Hiệp: đăng ký Client và gia cố Server

Ngày 09/12/2026. Nền main: `9005319b53587c5f9eaa5680fa8b15ec140fab5e`.

Code trong nhánh này gồm Registration Core, TCP handler đăng ký, giới hạn
đăng nhập sai/nguồn gửi OTP, Server command polling và chính sách heartbeat
30/45/60 + 5 giây. Không sửa database schema hoặc giao diện của thành viên khác.

Bổ sung 13/12: [khởi tạo xác thực Production và kiểm thử SMTP](docs/hiep-auth-production-setup.md).
Program đã dùng factory chung; đăng ký cần cờ bật và SQL adapter Production.

Đọc [docs/hiep-server-hardening.md](docs/hiep-server-hardening.md) để xem phạm vi,
cách ghép và giới hạn. Hợp đồng SQL cho Quân và luồng UI cho Vin nằm trong
[docs/registration-core-handoff.md](docs/registration-core-handoff.md).

```powershell
dotnet build NetCafeManager.sln --configuration Release
dotnet run --project tests/NetCafeManager.RegistrationSmoke --configuration Release
dotnet run --project tests/NetCafeManager.HiepServerSmoke --configuration Release
dotnet run --project tests/NetCafeManager.AuthSetupSmoke --configuration Release
dotnet run --project tests/NetCafeManager.NetworkResilienceSmoke --configuration Release
```

RegistrationTcpHandler có điểm ghép tùy chọn ở TcpServer nhưng chưa bật trong
Program theo mặc định. Cần repository SQL Production của Quân trước khi bật đăng ký thật;
UI của Vin hiện vẫn mô phỏng. Adapter giả chỉ nằm trong tests.

Client polling của Vin hiện vẫn có chốt chỉ bật Mock; Server đã có endpoint
thật để hai bên kiểm thử tích hợp trước khi bỏ chốt. Supabase/Outbox, Admin
bootstrap và vòng đời enrollment/khóa máy chưa được triển khai trong bản này.

Kết quả kiểm tra: [VERIFICATION_HIEP_REGISTRATION.md](VERIFICATION_HIEP_REGISTRATION.md).
