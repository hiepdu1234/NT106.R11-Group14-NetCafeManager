# P0: bảo mật nền tảng và loại máy

Làm theo tệp `De_xuat_hoan_thien_quan_tri_may_tram_NetCafeManager.docx` (21/11/2026). Tài liệu đó yêu cầu xong nhóm P0 và một lát cắt P1 chạy từ giao diện quản trị đến Server và máy khách; phần còn lại ghi là lộ trình.

## Đối chiếu với bản đề xuất

| Yêu cầu | Đã làm | Nơi xem |
|---|---|---|
| Loại máy do Server quyết định | Lưu ở `MAY_TINH.LoaiMay`, trả về khi bắt tay. Sửa `desktop-settings.json` không đổi được loại máy. | `MachineDeviceTypeService`, migration 009 |
| Máy quản trị và máy khách tách nhau | Khách không đăng nhập được trên máy quản trị; quản trị viên không đăng nhập được trên máy khách. | `AuthTcpHandler`, `UsageSessionService` |
| Một cổng phân quyền, mặc định từ chối | Mọi thông điệp qua `AuthorizationGate`. Loại thông điệp chưa có quy tắc thì bị từ chối. | `Authorization/AuthorizationGate.cs` |
| MachineId khác máy đã bắt tay | Từ chối với mã `MACHINE_ID_MISMATCH`. | `AuthorizationGate` |
| Giới hạn đăng nhập | 5 lần sai cho một tài khoản tại một địa chỉ, 20 lần cho một địa chỉ, trong 15 phút. Mỗi lần sai chờ lâu hơn, tối đa 2 giây. | `LoginThrottle` |
| Giới hạn bắt tay, OTP, đặt lại mật khẩu | Đếm theo địa chỉ, và theo tên máy trong từng địa chỉ. | `RequestRateLimits` |
| Giới hạn số kết nối | Theo địa chỉ và toàn Server. | `ConnectionLimits` |
| Timeout trước khi xác thực | TLS 10 giây; kết nối chưa chứng minh khóa máy: im lặng 15 giây hoặc sống quá 60 giây thì đóng. | `TcpServer` |
| Thu hồi phiên | Khóa tài khoản, đổi mật khẩu hoặc đóng tài khoản thì phiên và đăng nhập kết thúc ngay. Máy vẫn giữ kết nối. | `AccessRevoker` |
| Chính sách TLS | `Compatible` theo Windows, không dưới TLS 1.2; `Strict13` chỉ nhận TLS 1.3. Nhật ký Server ghi phiên bản và cipher. | `TlsPolicy` |
| Khóa riêng của PFX | Không còn cho xuất ra. | `Program.cs` |
| Một khóa máy, một danh tính | Hai máy khai chung một khóa thì Server không khởi động. | `DictionaryMachineKeyProvider` |
| Nhật ký | Đăng nhập quản trị (đúng và sai), khách hàng, gói giờ, kho, hóa đơn, chính sách, lệnh từ xa; có máy nguồn. | `AdministrativeAuditService` |
| Lệnh từ xa có thời hạn | Sau 2 phút không có kết quả thì hết hạn và không bao giờ được gửi lại. | `RemoteCommandService` |
| Id, type, machineId quá dài | Hơn 64 ký tự thì đóng kết nối. Server chỉ nhận thông điệp tối đa 64 KB như cũ. | `FrameProtocol` |
| Danh sách dài | Server được trả lời tới 4 MB. Dài hơn thì báo lỗi `RESPONSE_TOO_LARGE`, không ngắt kết nối. | `FrameProtocol`, `TcpServer` |
| .NET 10 | Dự án và các workflow CI. | `.github/workflows` |

## Khác với bản đề xuất

- **Thời gian chờ đăng nhập.** Bản đề xuất đóng kết nối nếu 30 giây chưa đăng nhập. Ở đây máy đã xác thực được giữ kết nối tại màn hình đăng nhập, vì quản trị viên vẫn cần khóa, mở hoặc bảo trì máy đó. Máy vẫn phải gửi heartbeat trong 65 giây.
- **SecurityVersion.** Không thêm cột này. Server giữ dấu thu hồi trong bộ nhớ và đóng phiên ngay lúc khóa hoặc đổi mật khẩu.
- **Loại máy chưa xác định.** Máy có từ trước mà chưa có khách nào dùng thì loại máy để trống. Thao tác quản trị đầu tiên biến nó thành máy quản trị; phiên khách đầu tiên biến nó thành máy khách.

## Cấu hình Server

Tất cả đều không bắt buộc. Giá trị ngoài khoảng cho phép thì Server không khởi động.

| Biến môi trường | Mặc định | Ý nghĩa |
|---|---|---|
| `NETCAFE_TLS_PROFILE` | `Compatible` | `Compatible` hoặc `Strict13` |
| `NETCAFE_MAX_CONNECTIONS` | 500 | Tổng số kết nối |
| `NETCAFE_MAX_CONNECTIONS_PER_IP` | 100 | Số kết nối từ một địa chỉ |
| `NETCAFE_TLS_HANDSHAKE_SECONDS` | 10 | Thời gian tối đa để xong TLS |
| `NETCAFE_UNVERIFIED_IDLE_SECONDS` | 15 | Im lặng tối đa khi chưa xác thực máy |
| `NETCAFE_UNVERIFIED_TOTAL_SECONDS` | 60 | Tuổi tối đa khi chưa xác thực máy |

Chỉ bật `Strict13` khi mọi máy đều chạy Windows 11 hoặc Windows Server 2022 trở lên.

## Đổi loại máy

- **Trong giao diện:** Máy trạm → Cấp mã ghép máy → chọn **Loại máy**, rồi ghép lại máy đó. Không thể biến máy quản trị cuối cùng thành máy khách.
- **Khi không vào được máy quản trị nào:** chạy trên máy chủ, với `NETCAFE_DB_CONNECTION` trỏ tới CSDL đang dùng:

```powershell
.\NetCafeManager.Server.exe --set-machine-type MAY-QUAY Administration
```

## Nâng cấp CSDL

Migration `009_machine_type_and_audit_source.sql` chạy tự động khi Server khởi động. Nó chỉ thêm ba cột và không xóa dữ liệu. Nên sao lưu trước bằng `--backup-db <tệp.bak>`. Cập nhật Server và máy khách cùng lúc.

## Bài thử

`tests/NetCafeManager.SecurityPolicySmoke` chạy với `TcpServer` thật và SQL Server. Bài thử tự tạo rồi tự xóa CSDL; tên CSDL phải có chữ `test`.

```powershell
$env:NETCAFE_SECURITY_TEST_DB_CONNECTION='Server=(localdb)\MSSQLLocalDB;Database=NetCafeManager_Security_Test;Integrated Security=True;TrustServerCertificate=True'
```

```powershell
dotnet run --project tests/NetCafeManager.SecurityPolicySmoke
```

## Lộ trình, chưa làm

- **P1, đã làm:** MFA cho quản trị viên và xác thực lại trước thao tác nguy hiểm; phiên bản giao thức; hiện phiên bản máy khách. Xem `p1-xac-thuc-hai-lop-va-phien-ban.md`.
- **P1, đã làm:** lịch sao lưu tự động có phục hồi thử; kiểm tra sức khỏe Server và cảnh báo. Xem `p1-sao-luu-suc-khoe-canh-bao.md`.
- **P1, đã làm:** log có cấu trúc ghi ra tệp. Xem `p1-log-co-cau-truc.md`. P1 tới đây là đủ các mục trong bản đề xuất.
- **P2:** cập nhật máy khách có ký số, kiểm tra hash và rollback; chặn tên miền.
- **P3:** phân quyền chi tiết (thu ngân, kỹ thuật, chỉ xem); Windows Service chạy nền; lịch tắt hoặc khởi động lại máy.
- **P4:** hỗ trợ màn hình từ xa.
- **CI:** pin GitHub Actions bằng SHA, Dependabot, quét thư viện và secret.
