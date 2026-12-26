using System.Drawing;
using System.Windows.Forms;

namespace NetCafeManager.Client.Pages;

// Màn hình khóa cố định khi máy bảo trì, gặp sự cố hoặc đang đổi phiên bản. Không có nút thoát
// hay đăng nhập: chỉ trạng thái mới từ Server hoặc bản mới mở xong mới thay màn hình này.
internal sealed class MaintenanceLockControl : UserControl
{
    private readonly Label _title = NewLabel(24, FontStyle.Bold, Theme.Surface);
    private readonly Label _reason = NewLabel(14, FontStyle.Regular, Theme.Navy);
    private readonly Label _note = NewLabel(10, FontStyle.Regular, Color.FromArgb(203, 213, 225));

    public MaintenanceLockControl()
    {
        Dock = DockStyle.Fill;
        BackColor = Theme.Navy;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(60, 40, 60, 40)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 20));

        _title.AccessibleName = "Trạng thái khóa máy";
        _reason.AccessibleName = "Lý do khóa máy";
        _reason.BackColor = Theme.Surface;
        _reason.Padding = new Padding(20);

        _note.Text = "Màn hình này tự đóng khi quản trị viên mở lại máy.";

        layout.Controls.Add(_title, 0, 0);
        layout.Controls.Add(_reason, 0, 1);
        layout.Controls.Add(_note, 0, 2);
        Controls.Add(layout);
    }

    internal string Title => _title.Text;

    internal void ShowReason(bool incident, string? reason)
    {
        _title.Text = incident
            ? "MÁY ĐANG GẶP SỰ CỐ — VUI LÒNG LIÊN HỆ QUẢN TRỊ VIÊN"
            : "MÁY ĐANG BẢO TRÌ";
        _reason.Text = string.IsNullOrWhiteSpace(reason)
            ? "Đang kiểm tra kỹ thuật"
            : reason.Trim();
    }

    internal void ShowUpdate(string version)
    {
        _title.Text = "ĐANG CẬP NHẬT PHẦN MỀM";
        _reason.Text = $"Đang mở phiên bản {version} và chờ kết nối tới Server.";
        _note.Text = "Nếu phiên bản mới không chạy được, máy tự quay lại phiên bản đang dùng.";
    }

    private static Label NewLabel(float size, FontStyle style, Color color) => new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Font = new Font("Segoe UI", size, style),
        ForeColor = color,
        UseMnemonic = false
    };
}
