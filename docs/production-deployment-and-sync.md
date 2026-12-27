# Hướng dẫn Triển khai Bản Vận hành Thực tế, TLS LAN & Đồng bộ Supabase

Tài liệu này hướng dẫn triển khai và nghiệm thu toàn bộ hệ thống **NetCafeManager** (Mức 1 → Mức 4) trên một máy chủ Server và nhiều máy trạm Client/Admin trong mạng LAN mà **không cần sửa mã nguồn** để cấu hình.

---

## 1. Kiến trúc & Nguyên tắc vận hành

- **SQL Server tại tiệm là nguồn dữ liệu gốc duy nhất (*Source of Truth*):** Toàn bộ xác thực, tính giờ, số dư, tồn kho, hóa đơn và khóa máy được xử lý bằng transaction trên `NetCafeManager.Server`.
- **Tự động khởi tạo Database:** Khi `NetCafeManager.Server` khởi động, `SqlServerDatabaseInitializer` tự tạo database (nếu chưa có) và áp dụng tuần tự các migration `001` → `008` kèm kiểm tra checksum `SCHEMA_MIGRATIONS` và khóa `sp_getapplock`.
- **Không phụ thuộc `DemoSetup`:** Tài khoản Quản trị viên đầu tiên và khóa máy quản trị được tạo một lần duy nhất qua **Setup Wizard** với mã thiết lập `NETCAFE_BOOTSTRAP_SETUP_CODE`. Các máy khách mới được ghép nối bằng **mã ghép một lần** (*One-Time Enrollment Code*) do Admin cấp trên giao diện; khóa máy ở Server được bọc **AES-256-GCM** gắn tên máy (AAD), còn ở Client được mã hóa bằng **Windows DPAPI**.
- **Đồng bộ Cloud (Supabase) tách rời qua Outbox:** Mọi thay đổi trạng thái máy được ghi cùng transaction vào bảng `dbo.SYNC_OUTBOX`. `SupabaseOutboxSyncWorker` đẩy nền lên Supabase qua hàm RPC có kiểm tra `status_version` (dữ liệu cũ không bao giờ ghi đè trạng thái mới). Mất Internet không ảnh hưởng bất kỳ thao tác nào trong mạng LAN.

---

## 2. Cấu hình Biến môi trường cho `NetCafeManager.Server`

### Biến bắt buộc
| Biến môi trường | Ý nghĩa |
| :--- | :--- |
| `NETCAFE_DB_CONNECTION` | Chuỗi kết nối SQL Server (có `Database=...`). Tài khoản SQL cần quyền tạo DB ở lần chạy đầu. |
| `NETCAFE_OTP_HASH_SECRET_BASE64` | Chuỗi Base64 chứa ít nhất 32 byte ngẫu nhiên (bảo vệ HMAC OTP và dẫn xuất HKDF bọc khóa máy). |
| `NETCAFE_SMTP_HOST` | Địa chỉ máy chủ SMTP gửi OTP (ví dụ `smtp.gmail.com`). |
| `NETCAFE_SMTP_PORT` | Cổng SMTP (ví dụ `587` cho `StartTls` hoặc `465` cho `SslOnConnect`). |
| `NETCAFE_SMTP_SECURITY` | `StartTls` *(mặc định)* hoặc `SslOnConnect` *(không cho phép plaintext)*. |
| `NETCAFE_SMTP_USERNAME` / `NETCAFE_SMTP_PASSWORD` | Tài khoản & App Password SMTP. |
| `NETCAFE_SMTP_FROM` | Địa chỉ email người gửi (ví dụ `no-reply@tenmien.com`). |

### Biến tùy chọn cho LAN, Đăng ký, Thiết lập lần đầu & Supabase
| Biến môi trường | Mặc định / Ý nghĩa |
| :--- | :--- |
| `NETCAFE_REGISTRATION_ENABLED` | Đặt `true` để bật luồng khách hàng tự đăng ký tài khoản + xác minh OTP email. |
| `NETCAFE_LISTEN_ADDRESS` | `127.0.0.1` (đặt IP LAN của máy chủ, ví dụ `0.0.0.0` hoặc `192.168.1.10`, khi mở ra LAN). |
| `NETCAFE_TCP_PORT` | `5050`. |
| `NETCAFE_TLS_CERTIFICATE_PATH` | Đường dẫn tệp `.pfx` chứa chứng thư TLS + private key (**bắt buộc** khi `NETCAFE_LISTEN_ADDRESS` không phải loopback). |
| `NETCAFE_TLS_CERTIFICATE_PASSWORD` | Mật khẩu mở tệp `.pfx` TLS. |
| `NETCAFE_BOOTSTRAP_SETUP_CODE` | Mã thiết lập một lần để tạo Admin đầu tiên (tối thiểu 8 ký tự; nếu để trống khi DB chưa có Admin, Server tự sinh mã 16 ký tự và in trên cửa sổ Console máy chủ). |
| `NETCAFE_HOURLY_RATE` | `10000` (VNĐ/giờ; sau khi chạy Setup Wizard, đơn giá trong `dbo.SYSTEM_SETTINGS` được ưu tiên áp dụng). |
| `NETCAFE_SUPABASE_URL` | URL dự án Supabase (`https://<project-ref>.supabase.co`). |
| `NETCAFE_SUPABASE_SERVICE_KEY` | `service_role` key của dự án Supabase (chỉ đặt ở Server, không bao giờ đặt ở Client). |

Kiểm tra nhanh cấu hình mà không mở kết nối DB/SMTP:
```powershell
dotnet run --project .\src\NetCafeManager.Server -- --check-auth-config
```

---

## 3. Tạo Chứng thư TLS để chạy qua mạng LAN

Trên máy chủ Server, mở PowerShell tạo chứng thư tự ký cho IP LAN (ví dụ `192.168.1.10`):
```powershell
$cert = New-SelfSignedCertificate `
  -DnsName "netcafe-server", "localhost" `
  -Subject "CN=NetCafeManager-Server" `
  -TextExtension @("2.5.29.17={text}DNS=localhost&IPAddress=127.0.0.1&IPAddress=192.168.1.10") `
  -KeyAlgorithm RSA -KeyLength 2048 `
  -CertStoreLocation "Cert:\CurrentUser\My" `
  -NotAfter (Get-Date).AddYears(2)

$pwd = ConvertTo-SecureString -String "ThayMatKhauPfxManh!2026" -Force -AsPlainText
Export-PfxCertificate -Cert $cert -FilePath ".\server-tls.pfx" -Password $pwd
Write-Host "SHA-256 Fingerprint (nhập vào Client):" $cert.GetCertHashString("SHA256")
```
Mở tường lửa Windows cho cổng TCP `5050` trong mạng Private/LAN:
```powershell
New-NetFirewallRule -DisplayName "NetCafeManager TCP 5050" -Direction Inbound -Protocol TCP -LocalPort 5050 -Profile Private -Action Allow
```

---

## 4. Thiết lập Lần đầu & Ghép nối Máy trạm (Setup Wizard)

1. **Khởi động Server:**
   ```powershell
   dotnet run --project .\src\NetCafeManager.Server
   ```
2. **Trên máy Quản trị viên:**
   - Chạy `dotnet run --project .\src\NetCafeManager.Client`.
   - Nhập Địa chỉ Server, Cổng `5050`, tích **Bật TLS** và dán dấu vân tay SHA-256 (nếu chạy qua LAN).
   - Bấm **"Thiết lập lần đầu / Ghép máy bằng mã một lần"**.
   - Chuyển sang tab **"2. Khởi tạo Admin đầu tiên"**, nhập Mã thiết lập Server, thông tin Admin, đơn giá giờ mặc định và tên máy quản trị (ví dụ `ADMIN-01`) → bấm **Khởi tạo**.
   - Ứng dụng tự lưu khóa máy vào Windows DPAPI, xác thực máy và chuyển tới màn hình đăng nhập.
3. **Ghép nối các Máy khách mới (`MAY-01`, `MAY-02`, ...):**
   - Đăng nhập Admin → mở tab **Máy trạm** → bấm **"Cấp mã ghép máy"** → nhập `MAY-01` → sao chép mã 16 ký tự (`XXXX-XXXX-XXXX-XXXX`).
   - Sang máy khách → mở `NetCafeManager.Client` → ở trang **Thiết lập thiết bị** nhập tên `MAY-01` và mã ghép → bấm **"Tự tạo khóa và ghép máy"**. Loại máy lấy theo lựa chọn của Admin khi cấp mã.
   - Không ai phải gõ khóa Base64: Server tạo khóa ngẫu nhiên 32 byte, gửi về qua TLS, máy khách lưu vào Windows DPAPI rồi tự xác thực. Ô nhập khóa bằng tay vẫn còn, nằm dưới mục **"Tôi đã có khóa máy và muốn nhập tay"**.
   - Nếu một máy trạm cần cài lại hoặc nghi lộ khóa: Admin chọn máy ở tab **Máy trạm** → bấm **"Thu hồi khóa"**, sau đó cấp mã ghép mới.

---

## 5. Cấu hình Đồng bộ Supabase (Tùy chọn)

1. Mở **SQL Editor** trên Supabase Dashboard và chạy toàn bộ tệp:
   `database/supabase/001_supabase_machine_status.sql`
2. Thêm UUID tài khoản được phép xem trạng thái máy từ xa vào bảng `public.netcafe_cloud_viewers`.
3. Đặt `NETCAFE_SUPABASE_URL` và `NETCAFE_SUPABASE_SERVICE_KEY` trên máy chủ `NetCafeManager.Server` rồi khởi động lại Server.

---

## 6. Log của Server

Đặt `NETCAFE_LOG_DIRECTORY` để Server ghi log ra tệp. Cách xem, thời gian giữ và những gì không được ghi: xem `p1-log-co-cau-truc.md`.

---

## 7. Sao lưu & Khôi phục Database

Sao lưu tự động, cách chọn thư mục và các bước phục hồi khi có sự cố: xem `p1-sao-luu-suc-khoe-canh-bao.md`. Hai lệnh dưới đây dùng khi cần làm bằng tay.

- **Sao lưu toàn bộ Database (kèm kiểm tra `CHECKSUM` và `RESTORE VERIFYONLY`):**
  ```powershell
  dotnet run --project .\src\NetCafeManager.Server -- --backup-db "C:\Backups\NetCafeManager_20261223.bak"
  ```
- **Khôi phục vào Database kiểm thử hoặc khôi phục sự cố:**
  ```powershell
  $env:NETCAFE_DB_CONNECTION = "Server=.\SQLEXPRESS;Database=NetCafeManager_RestoreVerify;Trusted_Connection=True;TrustServerCertificate=True"
  dotnet run --project .\src\NetCafeManager.Server -- --restore-db "C:\Backups\NetCafeManager_20261223.bak"
  ```
