# P2: cập nhật máy khách có ký số và quay lại bản cũ

Theo tệp `De_xuat_hoan_thien_quan_tri_may_tram_NetCafeManager.docx`. Chặn tên miền cũng thuộc P2 nhưng chưa làm.

## Đối chiếu với bản đề xuất

| Yêu cầu | Đã làm | Nơi xem |
|---|---|---|
| Manifest có phiên bản, SHA-256, chữ ký, kích thước, phiên bản tối thiểu | Một tệp `.json` đã ký ECDSA P-256 đi cùng tệp `.zip`. | `UpdateManifest`, `UpdateSignature` |
| Tải qua HTTPS | Tải qua chính kết nối TLS mà máy đã xác thực với Server, không mở thêm cổng nào. Vì vậy manifest không có URL. | `UpdateTcpHandler` |
| Máy khách tải vào thư mục tạm, kiểm tra chữ ký và mã băm trước khi cài | Chữ ký được kiểm trước khi tải byte đầu tiên, mã băm trước khi giải nén. | `UpdateAgent`, `UpdateFolder` |
| Không cập nhật giữa phiên của khách, cho hẹn giờ | Tải trước lúc nào cũng được, chỉ đổi bản khi máy ở màn hình đăng nhập và không ai gõ phím vào đó trong 1 phút. Có thể hẹn tới 30 ngày. | `ClientController.Updates` |
| Giữ bản cũ, tự quay lại khi bản mới không khởi động hoặc không gửi heartbeat đúng hạn | Bản cũ mở bản mới rồi chờ (mặc định 180 giây). Không thấy tín hiệu thì dừng bản mới và nối lại Server. | `StartedProgram`, `UpdateFolder` |
| Admin thấy phiên bản, tiến độ, lỗi của từng máy | Tab **Cập nhật**. | `AdminDashboardControl.Updates` |
| Không tải từ URL do admin gõ | Admin chỉ chọn được gói có sẵn trong thư mục của Server mà chữ ký và mã băm đều đúng. | `ClientReleaseStore` |
| Từ chối bản thấp hơn mức tối thiểu | Máy tự nhớ mức cao nhất từng cài và kiểm tra tại máy. | `UpdateMemory` |
| Xác nhận lại danh tính khi gửi hàng loạt, có audit | Mọi lần gửi đều hỏi lại mật khẩu hoặc mã hai lớp. Gửi, hủy và cả lần bị từ chối đều vào nhật ký. | `StepUpPolicy`, `UpdateTcpHandler` |
| CSDL lưu phiên bản đã triển khai | Migration 011: `DOT_CAP_NHAT`, `CAP_NHAT_MAY`, `MAY_TINH.PhienBanPhanMem`. | `011_client_updates.sql` |

## Ai tin ai

- Khóa bí mật nằm trên máy của người phát hành, trong `%USERPROFILE%\NetCafeManager-KySo\signing-key.dpapi`. Chỉ tài khoản Windows đã tạo ra nó đọc được.
- Khóa công khai `update-signing-key.pub` nằm cạnh `NetCafeManager.Client.exe` trên mỗi máy và trong thư mục gói của Server.
- Server không giữ khóa bí mật. Người chiếm được Server gửi lại được một gói cũ đã ký, nhưng không đưa được chương trình khác xuống máy trạm.
- Mất khóa bí mật thì tạo khóa mới và cài tay lại mỗi máy một lần. Chưa có cách đổi khóa từ xa.

## Lần đầu

1. Tạo khóa, chỉ một lần:

   ```powershell
   .\scripts\New-UpdateKey.ps1
   ```

2. Chép `update-signing-key.pub` vào thư mục `Client` của bản cài tay.
3. Cài tay bản 1.4.0 lên từng máy. Bản 1.3.0 trở về trước không biết tự cập nhật; tab Cập nhật ghi rõ máy nào còn như vậy.

## Phát hành một bản

```powershell
.\scripts\New-ClientUpdate.ps1 -Version 1.4.1 -UpdateDirectory E:\NetCafeManager-NET10\Updates -Notes 'Sửa lỗi in hóa đơn'
```

Script dựng máy khách từ mã nguồn, đóng gói và ký. Mỗi số phiên bản chỉ dùng được một lần. Sau đó trong tab **Cập nhật**:

1. **Gửi bản cập nhật**: chọn phiên bản và máy. Nên gửi một máy trước, thấy **Thành công** rồi mới gửi các máy còn lại.
2. Cột **Tình trạng** đi lần lượt: Chờ máy nhận, Đang tải, Đã tải xong, Đang cài, Thành công.
3. **Quay lại bản cũ**: chọn một gói thấp hơn bản đang chạy của máy đó.
4. **Hủy cập nhật**: được tới trước khi máy bắt đầu cài.

Thêm `-MinimumVersion` khi các bản trước có lỗi nặng: máy đã cài bản này sẽ không nhận bản nào thấp hơn số đó nữa.

## Trên máy trạm

Thư mục `updates` nằm cạnh tệp cấu hình của máy:

| Mục | Nội dung |
|---|---|
| `versions\x.y.z` | Mỗi bản một thư mục riêng. Không bao giờ ghi đè lên bản đang dùng được. |
| `download` | Gói đang tải. Mất mạng thì lần sau tải tiếp từ chỗ dừng. |
| `state.json` | Bản nào là bản chính, bản trước, mức tối thiểu và kết quả lần cài gần nhất. |

- Lối tắt vẫn mở bản cài tay. Bản đó mở bản mới nhất rồi tự đóng. Nếu bản mới hỏng hoặc không hiện cửa sổ trong 2 phút, bản cài tay chạy tiếp để máy vẫn dùng được.
- Chép tay một bản khác vào thư mục `Client` thì máy dùng bản đó và bỏ các bản đã nhận trước đây.
- Mất điện giữa lúc cài: lần mở sau dùng bản cũ và báo Server là việc cài bị ngắt.

## Giới hạn

- Tối đa 5 máy tải cùng lúc; máy khác chờ tới lượt.
- Máy đang bị khóa từ xa tải trước nhưng chờ mở khóa rồi mới cài.
- Máy của quản trị viên cũng tự cập nhật, sau khi quản trị viên đăng xuất.
- Chỉ cập nhật máy khách. Server và CSDL vẫn nâng cấp bằng tay.
- Tệp `.exe` chưa có chữ ký Authenticode, nên SmartScreen có thể cảnh báo ở lần cài tay.

## Biến môi trường

| Biến | Ý nghĩa |
|---|---|
| `NETCAFE_UPDATE_DIRECTORY` | Thư mục gói trên Server. Không đặt thì không có cập nhật từ xa. |

## Mã lỗi

`UPDATE_NO_PUBLIC_KEY`, `UPDATE_BAD_SIGNATURE`, `UPDATE_BAD_MANIFEST`, `UPDATE_BAD_HASH`, `UPDATE_BAD_PACKAGE`, `UPDATE_BELOW_MINIMUM`, `UPDATE_PACKAGE_MISSING`, `UPDATE_DISK_FULL`, `UPDATE_CANNOT_WRITE`, `UPDATE_NOT_STARTED`, `UPDATE_NO_HEARTBEAT`, `UPDATE_INTERRUPTED`. Câu giải thích nằm trong `UpdateErrors.Describe`.

## Bài thử

- `tests/NetCafeManager.SecurityPolicySmoke` phần `update`: phía Server.
- `tests/NetCafeManager.ClientProtocolSmoke`: đóng gói, tải, kiểm tra, chờ lúc trống, quay lại bản cũ.
