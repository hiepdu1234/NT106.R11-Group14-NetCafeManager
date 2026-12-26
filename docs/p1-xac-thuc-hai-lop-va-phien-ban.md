# P1: xác thực hai lớp cho quản trị và phiên bản giao thức

Phần tiếp theo của `p0-bao-mat-va-loai-may.md`, theo tệp `De_xuat_hoan_thien_quan_tri_may_tram_NetCafeManager.docx`.

## Đối chiếu với bản đề xuất

| Yêu cầu | Đã làm | Nơi xem |
|---|---|---|
| Quản trị viên dùng TOTP khi đăng nhập | Bật trong giao diện quản trị, quét mã QR bằng ứng dụng xác thực (RFC 6238: 6 số, 30 giây, SHA-1). Một mã chỉ dùng được một lần. | `TwoFactorService`, `Totp`, `TwoFactorDialog` |
| Mất điện thoại | 10 mã khôi phục, mỗi mã dùng một lần. CSDL chỉ giữ bản băm. | `TwoFactorService` |
| Xác thực lại trước thao tác nguy hiểm | Tắt máy, khởi động lại, lưu hoặc bật/tắt chính sách chặn, đổi xác thực hai lớp. Hỏi một lần rồi có hiệu lực 5 phút trên kết nối đó. | `StepUpPolicy`, `AuthorizationGate` |
| Ghi nhật ký | Đăng nhập hai lớp, mã sai, đúng mật khẩu nhưng không có mã, xác thực lại, bật/tắt. Không ghi mã, khóa bí mật hay mã khôi phục. | `AuthTcpHandler`, `TwoFactorTcpHandler` |
| Đàm phán phiên bản và khả năng | Thông điệp đầu tiên của kết nối là `PROTOCOL_HELLO`. | `ProtocolGuard`, `ProtocolContracts` |
| Từ chối sai phiên bản | Mã `PROTOCOL_VERSION_UNSUPPORTED`. Máy khách hiện lý do và không tự thử lại. | `ProtocolGuard` |
| Hiện phiên bản máy khách | Cột **Phiên bản** ở tab Máy trạm, chỉ có khi máy đang kết nối. | `MachineConnectionRegistry` |

Khóa máy, mở khóa, đăng xuất máy và bật máy qua mạng (WoL) không hỏi lại, vì quầy dùng thường xuyên và không gây mất dữ liệu.

## Bật xác thực hai lớp

1. Đăng nhập quản trị, bấm **Xác thực hai lớp**.
2. Nhập lại mật khẩu.
3. Quét mã QR bằng Google Authenticator, Microsoft Authenticator hoặc ứng dụng tương tự.
4. Nhập 6 số đang hiện. Từ lúc này đăng nhập mới cần thêm mã.
5. Cất 10 mã khôi phục ở nơi khác với máy quản trị. Chúng chỉ hiện một lần.

Giờ của điện thoại và máy chủ không được lệch quá khoảng 30 giây. Bật chế độ đặt giờ tự động trên cả hai.

Mất cả điện thoại lẫn mã khôi phục thì chạy trên máy chủ, với `NETCAFE_DB_CONNECTION` trỏ tới CSDL đang dùng:

```powershell
.\NetCafeManager.Server.exe --disable-two-factor ten-quan-tri
```

Lệnh này được ghi vào nhật ký quản trị.

## Khóa mã hóa

Khóa bí mật của từng tài khoản được mã hóa AES-256-GCM bằng khóa dẫn xuất từ `NETCAFE_OTP_HASH_SECRET_BASE64`. Đổi biến này thì mọi mã xác thực và mã khôi phục hết dùng được; phải tắt bằng lệnh trên rồi bật lại. Khi sao lưu CSDL, phải giữ cả giá trị của biến này.

## Phiên bản giao thức

- Phiên bản hiện tại là **2**. Phiên bản 1 là mọi phần mềm có trước khi thông điệp ghi phiên bản.
- Sau `PROTOCOL_HELLO`, mọi thông điệp gửi lên phải mang đúng phiên bản đã chọn.
- Tăng `ProtocolVersions.Current` khi đổi một thông điệp tới mức bên kia sẽ hiểu sai. Tăng `Minimum` khi bỏ hẳn dạng cũ. Thêm chức năng mà máy cũ không biết thì thêm tên vào `ProtocolCapabilities`.
- Phiên bản phần mềm nằm ở `Directory.Build.props`.

| Máy khách | Server | Kết quả |
|---|---|---|
| Mới | Mới | Đủ chức năng |
| Cũ | Mới | Dùng bình thường. Tài khoản đã bật hai lớp không đăng nhập được và thao tác nguy hiểm bị từ chối, kèm lời nhắc cài bản mới. |
| Mới | Cũ | Dùng như trước, không có hai lớp |

## Nâng cấp CSDL

Migration `010_two_factor_login.sql` tự chạy khi Server khởi động. Nó chỉ thêm hai bảng `XAC_THUC_HAI_LOP` và `MA_KHOI_PHUC_HAI_LOP`. Nên sao lưu trước bằng `--backup-db <tệp.bak>`.

## Bài thử

- `tests/NetCafeManager.SecurityPolicySmoke`: có thêm nhóm giao thức và hai lớp. Tham số `policy`, `second-factor` hoặc `operations` chạy riêng một phần.
- `tests/NetCafeManager.ClientProtocolSmoke`: phía máy khách, không cần SQL Server.

```powershell
dotnet run --project tests/NetCafeManager.ClientProtocolSmoke
```

## Chưa làm

- Bắt buộc mọi quản trị viên phải bật hai lớp. Hiện giao diện chỉ nhắc khi chưa bật.
- WebAuthn (khóa bảo mật, vân tay).

Health check, cảnh báo và lịch sao lưu tự động có ở `p1-sao-luu-suc-khoe-canh-bao.md`; log ghi ra tệp có ở `p1-log-co-cau-truc.md`.
