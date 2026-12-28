# P1: log có cấu trúc ghi ra tệp

Phần cuối của P1, tiếp theo `p1-sao-luu-suc-khoe-canh-bao.md`, theo tệp `De_xuat_hoan_thien_quan_tri_may_tram_NetCafeManager.docx`.

## Đối chiếu với bản đề xuất

| Yêu cầu | Đã làm | Nơi xem |
|---|---|---|
| Structured log | Mỗi sự kiện là một dòng JSON, mỗi ngày một tệp. | `ServerLog`, `LogEntry`, `LogFile` |
| Correlation ID | Mỗi kết nối có số riêng (`connection`), mỗi yêu cầu có mã (`request`). Dòng nào ghi trong lúc xử lý yêu cầu cũng tự mang hai mã này. | `LogScope` |
| Metric | 5 phút một dòng `ACTIVITY`: số máy, số yêu cầu, thời gian xử lý, bộ nhớ. | `HealthMonitor` |
| Log đúng giao thức và cipher suite | Dòng `TLS` ghi giá trị đã thương lượng của từng kết nối. | `TcpServer` |
| Log không có bí mật | Xem mục "Những gì không được ghi". | `RequestLog`, `NetworkLogMetadata` |

Cửa sổ Server vẫn in như trước.

## Cấu hình

| Biến | Mặc định | Ý nghĩa |
|---|---|---|
| `NETCAFE_LOG_DIRECTORY` | không đặt: không ghi ra tệp | Đường dẫn đầy đủ tới thư mục log |
| `NETCAFE_LOG_KEEP_DAYS` | 30 | Số ngày giữ, từ 1 đến 3650 |

- Tên tệp là `server-yyyyMMdd.jsonl`. Tệp đầy 20 MB thì ghi tiếp vào `server-yyyyMMdd-2.jsonl`, rồi `-3`. Hai Server lỡ dùng chung một thư mục thì mỗi Server ghi một tệp riêng (trên Linux có thêm tệp `.lock` bên cạnh để giữ chỗ).
- Tất cả tệp log cộng lại tối đa khoảng 500 MB; vượt thì xóa tệp cũ nhất. Server chỉ xóa tệp có đúng kiểu tên trên.
- Mỗi phút ghi tối đa 6000 dòng, quá mức đó chỉ còn ghi lỗi. Nhờ vậy một chương trình gửi rác liên tục không đẩy hết log cũ đi.
- Log có địa chỉ IP và tên máy trạm, nên chỉ cho người quản trị đọc thư mục này. `Start-Server.ps1` của gói chạy tự đặt quyền như vậy.

## Xem log

`scripts/Show-ServerLog.ps1` chỉ đọc, dùng được cả khi Server đang chạy:

```powershell
.\Show-ServerLog.ps1 -Problems                        # cảnh báo và lỗi hôm nay
.\Show-ServerLog.ps1 -Machine MAY-05 -Last 200        # chuyện của một máy
.\Show-ServerLog.ps1 -Connection 12 -Day 2026-12-26   # một kết nối, từ lúc mở tới lúc đóng
.\Show-ServerLog.ps1 -Request <mã yêu cầu>            # mọi dòng của một yêu cầu
```

Script tìm trong `-Directory`, không có thì `NETCAFE_LOG_DIRECTORY`, không có nữa thì thư mục `Logs` cạnh nó.

## Một dòng log

```json
{"time":"2026-12-26T09:00:01.123+07:00","level":"WARNING","event":"REQUEST","connection":12,"machine":"MAY-05","request":"f31bb02b769e45be8e292e1da893e335","type":"AUTH_LOGIN","success":false,"error":"INVALID_CREDENTIALS","code":"AUTH_INVALID_CREDENTIALS","elapsedMs":122}
```

- `level`: `INFO`, `WARNING` hoặc `ERROR`.
- `machine`: chỉ có khi máy đã chứng minh khóa. Tên máy mà thông điệp tự khai không được ghi.
- `role`: vai trò của người đang đăng nhập. Ai làm gì thì xem nhật ký quản trị trong CSDL.
- Lỗi ngoài dự kiến có thêm `exception` (loại lỗi), `sqlError` (số lỗi SQL Server), `socketError` (lỗi mạng) và `stack` (vị trí trong mã).

| Sự kiện | Khi nào |
|---|---|
| `STARTED`, `STOPPED`, `SERVER_FAILED`, `DATABASE_READY`, `DATABASE_FAILED` | Server mở, đóng, dừng vì lỗi |
| `CONNECTION_OPENED`, `TLS`, `PROTOCOL`, `CONNECTION_CLOSED` | Vòng đời một kết nối; dòng đóng có số giây và số yêu cầu |
| `CONNECTION_LOST`, `HEARTBEAT_TIMEOUT`, `TLS_FAILED`, `BAD_MESSAGE`, `CONNECTION_REFUSED`, `MACHINE_NOT_PROVED` | Kết nối hỏng hoặc bị từ chối |
| `REQUEST` | Mỗi yêu cầu cùng câu trả lời. Bị từ chối hoặc mất từ 1 giây thì là `WARNING` |
| `REQUEST_FAILED`, `DATABASE_WRITE_FAILED`, `SQL_RETRY`, `SQL_LOCK_CONFLICT`, `SESSION_NOT_CLOSED`, `CLEANUP_FAILED` | Lỗi khi xử lý |
| `HEALTH_CHANGED`, `ACTIVITY`, `BACKUP_DONE`, `BACKUP_FAILED`, `ALERT_MAIL_SENT`, `ALERT_MAIL_FAILED` | Sức khỏe Server và sao lưu |
| `LOG_LINES_DROPPED` | Số dòng đã phải bỏ |

Bốn yêu cầu lặp lại suốt ngày (`MACHINE_HEARTBEAT`, `MACHINE_REMOTE_COMMAND_POLL`, `MACHINE_PROCESS_REPORT`, `ADMIN_HEALTH_GET`) chỉ được ghi khi hỏng hoặc chậm. Phần còn lại đã nằm trong `ACTIVITY`.

## Những gì không được ghi

- Mật khẩu, OTP, mã xác thực hai lớp, mã khôi phục, khóa máy, token, chuỗi kết nối và mã thiết lập lần đầu. Mã thiết lập chỉ hiện ở cửa sổ Server.
- Nội dung thông điệp, tên đăng nhập, email.
- Câu chữ của exception, vì nó có thể chứa dữ liệu khách nhập hoặc chuỗi kết nối.
- Loại thông điệp hoặc mã yêu cầu lạ do máy khách tự đặt; chúng được thay bằng `UNKNOWN` và `REDACTED`.

Ký tự xuống dòng luôn được mã hóa trong JSON, nên dữ liệu từ bên ngoài không tạo được dòng log giả.

## Khi ổ đĩa hỏng hoặc đầy

- Việc ghi log chạy riêng, không yêu cầu nào phải chờ ổ đĩa.
- Không ghi được thì Server vẫn chạy, giữ tối đa 10.000 dòng trong bộ nhớ và thử lại sau mỗi 5 giây. Dòng không còn chỗ thì bỏ và được đếm.
- Tab **Sức khỏe Server** có mục **Log của Server**: báo thư mục, dung lượng, và cảnh báo khi không ghi được hoặc vừa phải bỏ dòng.
- Mỗi dòng được giao ngay cho Windows, nên đóng cửa sổ đột ngột vẫn còn log. Mất điện thì có thể mất vài giây cuối; dòng dở dang không làm hỏng dòng sau.

Không có migration mới. Phiên bản giao thức vẫn là 2, phiên bản phần mềm là 1.3.0.

## Bài thử

`tests/NetCafeManager.SecurityPolicySmoke` có thêm nhóm `log`:

```powershell
$env:NETCAFE_SECURITY_TEST_DB_CONNECTION = "Server=(localdb)\MSSQLLocalDB;Database=NetCafeManager_Security_Test;Integrated Security=True;TrustServerCertificate=True"
dotnet run --project tests/NetCafeManager.SecurityPolicySmoke -- log
```

Chạy cả bộ thì kịch bản cuối còn tìm mọi bí mật đã dùng trong cả cửa sổ Server lẫn tệp log.

## Chưa làm

- Log của phần mềm máy khách.
- Gom log của nhiều Server về một nơi.
