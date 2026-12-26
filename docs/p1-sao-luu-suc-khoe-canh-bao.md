# P1: sao lưu tự động, kiểm tra sức khỏe Server và cảnh báo

Phần tiếp theo của `p1-xac-thuc-hai-lop-va-phien-ban.md`, theo tệp `De_xuat_hoan_thien_quan_tri_may_tram_NetCafeManager.docx`.

## Đối chiếu với bản đề xuất

| Yêu cầu | Đã làm | Nơi xem |
|---|---|---|
| Lịch sao lưu SQL | Tự chạy khi bản mới nhất cũ hơn chu kỳ (mặc định 24 giờ). Máy tắt qua đêm thì chạy bù sau khi mở Server khoảng 15 giây. | `DatabaseBackupJob` |
| Thời gian giữ | Mặc định 14 ngày. Luôn giữ 3 bản mới nhất. Chỉ xóa sau khi đã có bản mới đạt. | `BackupStore` |
| Kiểm tra phục hồi | Mỗi bản được phục hồi vào CSDL tạm, kiểm tra từng bảng (`DBCC CHECKTABLE`) và danh mục (`CHECKCATALOG`), rồi xóa CSDL tạm. Chỉ bản đạt mới có tên chính thức. | `SqlServerBackupRestoreService.TestRestoreAsync` |
| Runbook sự cố | Mục "Phục hồi" bên dưới, đã diễn tập. | |
| Health check, metric | Tab **Sức khỏe Server**: 9 mục kiểm tra trở lên, số máy đang nối, số yêu cầu, thời gian xử lý. | `HealthChecks`, `ServerMetrics` |
| Cảnh báo | Dải màu trên mọi tab quản trị, lịch sử cảnh báo, cửa sổ Server, và email nếu bật. | `HealthMonitor`, `AlertMailer` |
| Máy mất kết nối, máy trạm bản cũ, tồn kho thấp, sự kiện bất thường | Có mục riêng cho từng loại. | `HealthChecks` |

## Cấu hình

Đặt trên máy chủ trước khi mở Server. Giá trị sai thì Server dừng ngay và ghi rõ tên biến.

| Biến | Mặc định | Ý nghĩa |
|---|---|---|
| `NETCAFE_BACKUP_DIRECTORY` | không đặt: tắt sao lưu tự động | Đường dẫn đầy đủ tới thư mục sao lưu |
| `NETCAFE_BACKUP_INTERVAL_HOURS` | 24 | Chu kỳ, từ 1 đến 168 giờ |
| `NETCAFE_BACKUP_KEEP_DAYS` | 14 | Số ngày giữ, từ 1 đến 3650 |
| `NETCAFE_ALERT_EMAIL` | không đặt: không gửi mail | Một địa chỉ nhận mail khi có lỗi nghiêm trọng |

- SQL Server ghi tệp sao lưu, nên phải chạy cùng máy với Server, và tài khoản dịch vụ của nó phải có quyền ghi vào thư mục.
- Phục hồi thử cần quyền tạo CSDL (`dbcreator`). Thiếu quyền này thì bản sao vẫn được giữ sau khi kiểm tra checksum, và tab Sức khỏe báo cảnh báo.
- CSDL tạm tên là `<tên CSDL>_KiemTraBanSao`. Không dùng tên đó cho việc khác, vì nó bị xóa sau mỗi lần thử.
- Lệnh sao lưu dùng `COPY_ONLY`, không ảnh hưởng chuỗi sao lưu của công cụ khác.

## Giữ bản sao an toàn

- Tệp `.bak` **không được mã hóa**. Nó có thông tin khách, bản băm mật khẩu và khóa máy đã mã hóa. Chỉ cho người quản trị đọc thư mục này.
- Ổ đĩa hỏng thì mất cả CSDL lẫn bản sao nằm cùng ổ. Định kỳ chép một bản sang ổ khác hoặc nơi khác.
- Cất riêng giá trị `NETCAFE_OTP_HASH_SECRET_BASE64`, không để cùng chỗ với tệp `.bak`. Thiếu nó thì vẫn đăng nhập được, nhưng phải ghép lại mọi máy và tắt rồi bật lại xác thực hai lớp.

## Phục hồi

Luôn phục hồi vào một **tên CSDL mới**. CSDL cũ được giữ nguyên cho tới khi chắc chắn bản phục hồi dùng tốt.

1. Đóng Server. Máy trạm sẽ tự nối lại khi Server mở lại.
2. Nếu CSDL hiện tại còn đọc được, sao lưu nó thêm một lần:

   ```powershell
   $env:NETCAFE_DB_CONNECTION = "Server=(localdb)\MSSQLLocalDB;Database=NetCafeManager_NET10;Trusted_Connection=True;TrustServerCertificate=True"
   .\Server\NetCafeManager.Server.exe --backup-db "D:\SuCo\truoc-khi-phuc-hoi.bak"
   ```

3. Phục hồi bản đã chọn vào tên mới:

   ```powershell
   $env:NETCAFE_DB_CONNECTION = "Server=(localdb)\MSSQLLocalDB;Database=NetCafeManager_PhucHoi;Trusted_Connection=True;TrustServerCertificate=True"
   .\Server\NetCafeManager.Server.exe --restore-db "E:\NetCafeManager-NET10\Backups\<tên tệp>.bak"
   ```

4. Mở Server với CSDL mới, ví dụ `.\Start-Server.ps1 -Database NetCafeManager_PhucHoi`. Server tự chạy các migration còn thiếu và đóng phiên còn treo.
5. Đăng nhập quản trị, kiểm tra danh sách khách, số dư và máy trạm. Giao dịch sau thời điểm của bản sao phải nhập lại bằng tay.
6. Từ đó Server sao lưu CSDL mới dưới tên mới. Các bản sao tên cũ không tự bị xóa nữa.

`--restore-db` ghi đè CSDL có sẵn cùng tên, nên hãy kiểm tra kỹ tên trong `NETCAFE_DB_CONNECTION`.

## Các mục kiểm tra

Server tự kiểm tra 30 giây một lần. Bấm **Làm mới** để kiểm tra ngay.

| Mục | Cảnh báo | Nghiêm trọng |
|---|---|---|
| SQL Server | Trả lời chậm từ 1 giây | Không kết nối được, hoặc không trả lời trong 5 giây |
| Ổ đĩa (CSDL, thư mục sao lưu, phần mềm) | Còn dưới 5 GB | Còn dưới 1 GB |
| Sao lưu CSDL | Chưa bật; chưa có bản nào; lần gần nhất hỏng; chưa phục hồi thử được | Bản mới nhất cũ hơn hai chu kỳ |
| Chứng thư TLS | Còn dưới 30 ngày | Đã hết hạn |
| Tốc độ xử lý | Trung bình 5 phút từ 1 giây, khi có ít nhất 20 yêu cầu | – |
| Phiên bản trên máy trạm | Có máy đang nối khác bản của Server | – |
| Máy mất kết nối khi có khách | Có trong 15 phút qua | – |
| Đăng nhập quản trị | Từ 5 lần sai trong 15 phút | – |
| Tồn kho | Có mặt hàng dưới 10% mức chuẩn, giống chữ "Sắp hết" ở tab Kho | – |
| Log của Server (khi có bật) | Không ghi được, hoặc vừa phải bỏ bớt dòng | – |

Khi SQL Server không trả lời, các mục cần đọc CSDL bị ẩn đi thay vì báo là tốt. Quản trị viên đã đăng nhập vẫn xem được tab này.

## Cảnh báo

- Giao diện quản trị hỏi Server 30 giây một lần. Có vấn đề thì hiện dải vàng hoặc đỏ trên mọi tab; bấm vào để mở tab Sức khỏe.
- **Lịch sử cảnh báo** ghi mỗi lần một mục đổi mức, tối đa 100 dòng, tính từ khi Server khởi động. Cửa sổ Server cũng in các dòng này.
- Email chỉ gửi khi đặt `NETCAFE_ALERT_EMAIL`, qua SMTP đang dùng cho OTP. Lỗi nghiêm trọng phải kéo dài khoảng một phút mới gửi; gửi một lần, thêm một lần khi hết lỗi, và cách nhau ít nhất 30 phút.
- Cảnh báo không chứa mật khẩu, OTP, khóa máy hay chuỗi kết nối.

## Thông điệp

| Loại | Quyền | Ý nghĩa |
|---|---|---|
| `ADMIN_HEALTH_GET` | Quản trị viên trên máy quản trị | Trả về báo cáo sức khỏe, cảnh báo và danh sách bản sao |
| `ADMIN_BACKUP_NOW` | Quản trị viên trên máy quản trị | Bắt đầu sao lưu rồi trả lời ngay; có ghi nhật ký quản trị |

Phiên bản giao thức vẫn là 2. Máy quản trị mới nối với Server cũ thì tab Sức khỏe báo "Server chưa triển khai lệnh này", các tab khác dùng như trước. Phiên bản phần mềm là 1.2.0. Không có migration mới.

## Bài thử

`tests/NetCafeManager.SecurityPolicySmoke` có thêm nhóm `operations`:

```powershell
$env:NETCAFE_SECURITY_TEST_DB_CONNECTION = "Server=(localdb)\MSSQLLocalDB;Database=NetCafeManager_Security_Test;Integrated Security=True;TrustServerCertificate=True"
dotnet run --project tests/NetCafeManager.SecurityPolicySmoke -- operations
```

Các kịch bản sao lưu cần SQL Server chạy cùng máy, nên trên CI (SQL Server trong container) chúng được bỏ qua và có ghi dòng `SKIP`.

## Chưa làm

- Mã hóa tệp sao lưu và tự chép sang nơi khác.

- Lưu lịch sử cảnh báo qua các lần khởi động lại.
