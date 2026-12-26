using NetCafeManager.Shared.Administration;

namespace NetCafeManager.Client.Dialogs;

internal sealed class HostLanInfoDialog : Form
{
    public HostLanInfoDialog(HostLanInfoSummary info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Text = "Thông số Host LAN";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(680, 470);
        MinimumSize = new Size(520, 350);
        MinimizeBox = false;
        var details = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both,
            WordWrap = false, Font = new Font("Segoe UI", 10), BackColor = SystemColors.Window,
            Text = $"Máy chủ: {info.MachineName}\r\nĐịa chỉ lắng nghe: {info.ListenAddress}\r\nCổng TCP: {info.Port}\r\n\r\n" +
                "IPv4 LAN của máy chủ:\r\n" +
                (info.LanIpv4Addresses.Count == 0 ? "  Không phát hiện IPv4 LAN.\r\n" : string.Join("\r\n", info.LanIpv4Addresses.Select(ip => "  " + ip)) + "\r\n") +
                $"\r\nTLS: {(info.TlsEnabled ? "Đang bật" : "Đang tắt")}\r\nSHA-256 chứng thư: {info.CertificateSha256 ?? "Không có"}\r\n" +
                $"Đơn giá mặc định: {info.DefaultHourlyRate:N0} đ/giờ\r\nGiờ máy chủ: {info.ServerTimeUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}\r\n\r\n" +
                "Chọn một IPv4 LAN mà máy trạm truy cập được; không dùng địa chỉ lắng nghe 0.0.0.0 hoặc :: để kết nối."
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var close = new Button { Text = "Đóng", DialogResult = DialogResult.OK, AutoSize = true };
        var copy = new Button { Text = "Sao chép thông số kết nối", AutoSize = true };
        copy.Click += (_, _) =>
        {
            string addresses = info.LanIpv4Addresses.Count > 0 ? string.Join(", ", info.LanIpv4Addresses) : "Chưa phát hiện IPv4 LAN";
            string text = $"Máy chủ: {info.MachineName}\r\nIPv4 LAN: {addresses}\r\nCổng TCP: {info.Port}\r\n" +
                $"TLS: {(info.TlsEnabled ? "Bật" : "Tắt")}\r\nSHA-256 chứng thư: {info.CertificateSha256 ?? "Không có"}";
            try
            {
                Clipboard.SetText(text);
                MessageBox.Show(this, "Đã sao chép thông số kết nối.", "Host LAN", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch
            {
                MessageBox.Show(this, "Không truy cập được Clipboard. Hãy chọn và sao chép nội dung trong khung thông số.", "Không sao chép được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        buttons.Controls.Add(close);
        buttons.Controls.Add(copy);
        var content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
        content.Controls.Add(details);
        Controls.Add(content);
        Controls.Add(buttons);
        AcceptButton = close;
        CancelButton = close;
    }
}
