# Đăng ký Client và OTP: bàn giao Hiệp / Quân / Vin

## Phạm vi bản đầu

Nền hiện tại: main commit `9005319b53587c5f9eaa5680fa8b15ec140fab5e` (PR #48 đã merge).
Đây là lõi nghiệp vụ phía Server, TCP handler và hợp đồng tích hợp. Handler đã có
điểm ghép tùy chọn trong TcpServer, CHƯA bật trong Program vì chưa có repository SQL.
UI hiện tại vẫn mô phỏng cho đến khi Quân/Vin hoàn tất tích hợp.
Không thay thế đăng nhập, quên mật khẩu, database initializer hoặc giao diện hiện có.

| Thành viên | Bản này cung cấp / việc còn nối |
|---|---|
| Hiệp | DTO, RegistrationService, OTP HMAC, proof một lần, PBKDF2, adapter SMTP, TCP handler, giới hạn nguồn gửi và kiểm thử |
| Quân | Implement IRegistrationRepository bằng SQL; bổ sung bảng/cột và transaction |
| Văn Vin | Nối Gateway với các lệnh của TCP handler, điều hướng đăng ký, cập nhật OTP UI theo phản hồi Server |

## Luồng và dữ liệu

1. `REGISTER_REQUEST_OTP`: RequestRegistrationOtpRequest(FullName, Username, Email).
2. Server kiểm tra dữ liệu; tạo challenge riêng và OTP ngẫu nhiên 6 số.
3. Server lưu HMAC của OTP, không lưu mã rõ, không lưu mật khẩu trong bản ghi chờ.
4. SMTP chạy ngoài transaction. Challenge chỉ có thể xác minh khi đã đánh dấu gửi thành công.
5. `REGISTER_VERIFY_OTP`: VerifyRegistrationOtpRequest(RegistrationId, Otp).
6. OTP đúng chỉ được đổi thành VerificationToken một lần. Token ngẫu nhiên 32 byte
   được mã hóa hex thành 64 ký tự; database chỉ lưu HMAC của token.
7. `REGISTER_COMPLETE`: CompleteRegistrationRequest(RegistrationId, VerificationToken,
   Password, ConfirmPassword).
8. Trong một transaction: kiểm tra lại token/hạn/username/email, băm mật khẩu bằng
   hasher hiện có, tạo Client số dư 0, đánh dấu challenge đã dùng rồi commit.
9. Hoàn tất không tự cấp session đăng nhập. UI chuyển về màn hình đăng nhập.

Các tên lệnh nằm trong RegistrationMessageTypes ở Shared/Authentication.
RegistrationTcpHandler xử lý ba lệnh này qua envelope hiện có. TcpServer nhận
registrationHandler tùy chọn ở cuối constructor; Program chỉ bật khi SQL adapter
Production đã sẵn sàng. Không dùng adapter trong tests để bật Production.

## Quy tắc đang áp dụng

- Họ tên: 1–100 ký tự sau khi trim, không có ký tự điều khiển.
- Username: 3–50 ký tự sau khi trim, không chứa khoảng trắng/ký tự điều khiển.
- Email: tối đa 255 ký tự, không chấp nhận chuỗi dạng tên hiển thị kèm địa chỉ.
- Mật khẩu: 8–64 ký tự, không trim, không chỉ gồm khoảng trắng; xác nhận phải trùng chính xác.
- OTP: 6 chữ số ASCII, hạn 5 phút, tối đa 5 lần sai; nhập sai định dạng cũng tính lượt.
- Chờ gửi lại: 30 giây, kiểm tra ở Server theo cả username và email, không chỉ dựa vào nút UI.
- Sau 5 lần sai, không thể xin ID mới để bỏ qua khóa trong thời hạn challenge ban đầu.
- Kiểm tra TẤT CẢ challenge gần đây khớp một trong hai định danh, kể cả đã dùng/đã khóa.
  Không chỉ lấy bản ghi mới nhất: bản ghi mới của định danh khác có thể che một khóa cũ.
- Gửi lại hợp lệ hủy các challenge cũ cùng định danh, bao gồm proof đã xác minh trước đó.
- VerificationToken dùng đúng như Server trả về và chỉ có hiệu lực tới hạn OTP ban đầu;
  việc xác minh không kéo dài thời hạn. Nếu hết hạn, bắt đầu yêu cầu OTP mới.
- Dữ liệu tài khoản chưa được tạo trước khi hoàn tất. IsActive và EmailVerified chỉ
  thuộc tài khoản đã xác minh; Role luôn Client, Balance luôn 0.
- Không nhận quyền Administrator hoặc số dư do Client truyền.
- Secret OTP phải ổn định, ít nhất 32 byte ngẫu nhiên và được bảo vệ ở Server.
  Service clone secret khi khởi tạo; không sinh lại secret tùy tiện khi request/restart.
- Dùng hasher PBKDF2 hiện có (mặc định 600.000 vòng), không thêm thuật toán mới.
- Không log request/response, email, OTP, mật khẩu hay VerificationToken.
  ToString của DTO chứa credential đã được che; JSON là dữ liệu truyền nên vẫn chứa
  credential cần thiết, TUYỆT ĐỐI không log JSON.
- SMTP adapter yêu cầu StartTls hoặc SslOnConnect và xác minh chứng thư mặc định
  của MailKit; không dùng Auto có thể hạ xuống plaintext. Timeout gửi là 30 giây.
- Phản hồi RequestOtpAsync giống nhau khi thông tin đã tồn tại, đang cooldown hoặc
  SMTP lỗi. Không dùng IsSuccess của bước này để khẳng định email đã được gửi.

## Quân: hợp đồng lưu trữ bắt buộc

IRegistrationRepository.ExecuteAsync bao trọn mỗi callback trong transaction
và khóa có hiệu lực giữa nhiều process/Server, không chỉ SemaphoreSlim trong một process.
Bản đầu có thể dùng SQL application lock chung cho luồng đăng ký; không giữ khóa
trong lúc SMTP. Nếu tách khóa theo định danh, phải giữ thứ tự khóa nhất quán,
bao phủ cả việc phát challenge và hoàn tất để tránh race/deadlock.

- Khi callback ném lỗi hoặc bị cancellation, rollback TẤT CẢ thay đổi.
- Không retry callback ngầm. Caller cần biết giao dịch có thành công hay không.
- FindRecentAsync trả mọi bản ghi từ sinceUtc, khớp username HOẶC email, bao gồm
  IsUsed=true. Đặt index theo định danh và thời điểm để không quét toàn bảng.
- So sánh định danh nhất quán, không phân biệt hoa/thường; giữ unique index cho username/email.
- AccountExistsAsync kiểm tra cả tài khoản đang hoạt động và bị khóa.
- SaveAsync lưu challenge bằng khóa Id; phải giữ ràng buộc dữ liệu do Server kiểm tra.
- TryCreateClientAsync kiểm soát unique username/email cùng luồng Admin tạo khách.
  Trả false khi trùng mà không làm transaction ở trạng thái không thể commit.
- Tạo account và đánh dấu IsUsed phải commit/rollback cùng nhau.
- Không ghi đè tài khoản đã có, không reset số dư, không tự tạo dữ liệu mẫu.
- Adapter nhận RegisteredClientAccount: map Role=Client, Balance=0, IsActive=true,
  EmailVerified=true; không nhận các trường này từ payload Client.

Dữ liệu cần lưu được định nghĩa đầy đủ trong RegistrationChallenge, gồm:
Id, FullName, Username, Email, OtpHashBase64, CreatedAtUtc, ExpiresAtUtc,
ResendAvailableAtUtc, FailedAttempts, IsDelivered, IsUsed, VerificationTokenHashBase64.
Các trường hash có thể map sang varbinary(32) trong SQL bằng chuyển đổi Base64.
Cần thêm trạng thái email đã xác minh cho tài khoản theo thiết kế của Quân.
Bản vá này không thêm migration hay sửa NetCafeDbContext.

MemoryRegistrationRepository nằm TRONG project kiểm thử, chỉ để test logic.
Không chuyển lớp đó sang Server hoặc đăng ký làm repository Production.

## Vin: giao diện và TCP cần nối

- Giữ kết nối chung/Gateway và envelope hiện có; dùng RegistrationTcpHandler đã cung cấp.
- Bảo đảm TLS khi chạy LAN, xác thực Server và ngữ cảnh máy theo luồng đã chốt.
- Dùng một RegistrationTcpHandler cho cả host. Giới hạn theo ID máy đã handshake:
  tối đa 30 request đăng ký/phút, trong đó tối đa 3 request gửi email/phút.
  Giới hạn được dùng chung qua reconnect, không phụ thuộc machineId do Client gửi.
  Giới hạn này và cooldown định danh phục vụ mô hình một Server trong LAN; nếu mở
  dịch vụ Internet hoặc chạy nhiều Server cần bổ sung giới hạn nguồn gửi dùng chung.
- Gắn cấu hình SMTP và repository SQL tại composition root cùng Hiệp/Quân;
  chưa cần sửa Program.cs trước khi các adapter Production sẵn sàng.
- UI lấy ExpiresAtUtc và ResendAvailableAtUtc từ Server; bỏ thời hạn demo 2 phút,
  3 lượt sai và OTP cố định 123456.
- Khi bấm gửi lại, gửi lại thông tin profile qua RequestOtpAsync và dùng RegistrationId
  mới. Không dùng lại ID cũ sau một lần gửi lại hợp lệ. Khóa thao tác gửi lại trong cooldown.
- Không gửi Password ở bước xin OTP. UI hiện ClearPasswords() trước trang OTP:
  cách tích hợp gọn nhất là yêu cầu nhập/nhập lại mật khẩu sau khi xác minh, rồi gọi Complete.
  Nếu thay UX khác, vẫn không lưu mật khẩu xuống file hay DB chờ đăng ký.
- Lưu VerificationToken trong bộ nhớ cho tới Complete, không đưa vào cấu hình/clipboard/log.
- OTP được tiêu thụ ngay khi Verify thành công. Nếu mất phản hồi Verify chứa token,
  không tự cho đăng ký thành công; bắt đầu luồng OTP mới sau cooldown.
- Nếu mất response Complete, hướng dẫn thử đăng nhập trước khi bắt đầu đăng ký lại.
- Mã lỗi từ service hiển thị theo Message/ErrorCode; không đưa exception hoặc secret ra UI.

## Kiểm thử và giới hạn

Chạy:
```powershell
dotnet run --project tests/NetCafeManager.RegistrationSmoke --configuration Release
```

Project tham chiếu Server thật, dùng hasher PBKDF2 thật và TimeProvider giả cho
các mốc thời gian. Repository/email sender giả chỉ nằm trong tests.
Kiểm thử bao gồm đồng thời qua hai service dùng chung repository, hủy yêu cầu,
SMTP lỗi/gửi chậm, rollback sau khi tạo account, input biên và không tự cấp Admin.

Kết quả đạt của core không chứng minh SQL adapter đã nguyên tử, SMTP đã gửi được
email thật, hay UI/TCP đã hoạt động. Sau khi ghép, cần test SQL Server và end-to-end
đăng ký trên Desktop, gồm hai process Server nếu hệ thống hỗ trợ nhiều instance.

Giới hạn đăng nhập sai và TCP command polling đã được bổ sung; xem
[hiep-server-hardening.md](hiep-server-hardening.md). Các phần Hiệp còn lại:
Admin khởi tạo lần đầu qua Setup Wizard, ghép nối máy/mã dùng một lần, quản lý
vòng đời khóa máy và hoàn thiện bảo mật lệnh quản trị theo các adapter Production.

