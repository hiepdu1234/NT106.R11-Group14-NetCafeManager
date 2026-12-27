# Nền tảng cơ sở dữ liệu cục bộ

## Kiến trúc đã chốt

- SQL Server Express tại máy Server là nguồn dữ liệu chính cho nghiệp vụ trong tiệm.
- EF Core 8 dùng cho Entity, ánh xạ và truy vấn; không dùng EF Core migrations để tạo lại schema hiện tại.
- `SqlServerDatabaseInitializer` chạy tuần tự các file SQL migration trong `database/migrations`.
- Supabase là cloud phụ trợ ở giai đoạn sau; không nằm trong luồng khởi tạo database cục bộ.
- Không chạy seed hoặc DemoSetup trong quá trình cài đặt chính thức.

## Migration hiện có

1. `001_initial_schema.sql` – schema nghiệp vụ ban đầu.
2. `002_business_data_hardening.sql` – hardening dữ liệu nghiệp vụ.
3. `003_prepaid_invoice_policy.sql` – chính sách hóa đơn trả trước.
4. `004_balance_refund.sql` – giao dịch hoàn tiền.
5. `005_product_purchase_idempotency.sql` – chống xử lý trùng giao dịch mua.
6. `006_admin_audit_machine_history.sql` – audit và lịch sử trạng thái máy.
7. `007_local_setup_registration_and_outbox.sql` – cấu hình hệ thống, OTP đăng ký, trạng thái kết nối và Outbox.
8. `008_account_created_at_utc.sql` – thời điểm tạo tài khoản UTC.

Không sửa nội dung migration đã phát hành. Mọi thay đổi schema tiếp theo phải thêm file migration mới.

## DatabaseInitializer

`IDatabaseInitializer.InitializeAsync` nhận `DatabaseSetupOptions` và trả `DatabaseInitializationResult` để giao diện Setup Wizard hiển thị bước hiện tại, migration đã áp dụng và lỗi.

Initializer thực hiện:

- Kết nối SQL Server qua `master`, kiểm tra database và tạo nếu chưa tồn tại.
- Dùng `sp_getapplock` với session lock để tuần tự hóa hai tiến trình khởi tạo.
- Tạo `dbo.SCHEMA_MIGRATIONS` nếu chưa có.
- Chạy migration theo tên file, tách batch theo dòng `GO`.
- Tính SHA-256 checksum; từ chối migration đã áp dụng nhưng nội dung bị sửa.
- Chỉ ghi lịch sử hoàn thành trong cùng transaction với migration.
- Kiểm tra các bảng bắt buộc sau khi chạy.

### Database cũ chưa có lịch sử migration

Nếu database đã có bảng nghiệp vụ nhưng không có lịch sử migration đáng tin cậy, initializer dừng với `MIGRATION_HISTORY_MISSING`. Không tự động chạy lại migration 001. Cần kiểm tra schema thực tế và thiết lập baseline có kiểm soát trước khi cho phép cập nhật.

## Các bảng bổ sung

- `SYSTEM_SETTINGS`: cấu hình hệ thống; không lưu mật khẩu SMTP dạng rõ.
- `REGISTRATION_OTP`: chỉ lưu hash OTP.
- `SYNC_OUTBOX`: lưu các thay đổi chờ đồng bộ cloud.
- `TAI_KHOAN`: bổ sung `EmailVerified`, `CreatedAtUtc`.
- `MAY_TINH`: bổ sung `ConnectionStatus`, `StatusVersion`, `UpdatedAtUtc`, `CloudSyncedAtUtc`.

Chưa triển khai tác vụ gửi Outbox lên Supabase hoặc logic heartbeat mới trong giai đoạn này.

## Không tạo dữ liệu demo

Initializer chỉ tạo schema và không gọi `database/seed/001_seed_core.sql` hoặc `tools/NetCafeManager.DemoSetup`. Tài khoản Administrator đầu tiên, máy tính, sản phẩm và gói giờ sẽ được tạo qua giao diện nghiệp vụ.

## Kiểm thử

Trên máy phát triển, cần có .NET 10 SDK và SQL Server Express/SQL Server. Dùng một database kiểm thử có tên chứa `test`, tuyệt đối không trỏ smoke test vào database đang vận hành:

```powershell
$env:NETCAFE_TEST_DB_CONNECTION = "Server=localhost;Database=NetCafeManager_test;Trusted_Connection=True;TrustServerCertificate=True"
dotnet restore NetCafeManager.sln
dotnet build NetCafeManager.sln --configuration Release
dotnet run --project tests/NetCafeManager.DatabaseInitializationSmoke/NetCafeManager.DatabaseInitializationSmoke.csproj --configuration Release
```

Smoke test kiểm tra khởi tạo đồng thời, đủ 8 migration, không có dữ liệu demo, chạy lại không áp dụng migration cũ, checksum bị sửa bị từ chối và migration lỗi được rollback/không ghi lịch sử hoàn thành.
