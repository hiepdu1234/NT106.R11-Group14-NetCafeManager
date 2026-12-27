using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private string _highestWarnedLevel = BalanceWarningLevels.None;
    private BalanceWarningToast? _balanceToast;

    private void HandleBalanceStatusChanged(
        IServerGateway source,
        SessionBalanceStatus status)
    {
        if (_isClosing || !ReferenceEquals(_client, source) || !_view.IsHandleCreated)
        {
            return;
        }

        try
        {
            _view.BeginInvoke(new Action(() => _ = ApplyBalanceStatusAsync(source, status)));
        }
        catch (InvalidOperationException)
        {
            // Form đang đóng.
        }
    }

    private async Task ApplyBalanceStatusAsync(IServerGateway source, SessionBalanceStatus status)
    {
        if (_isClosing || !ReferenceEquals(_client, source) || !_authenticated || _closingSession)
        {
            return;
        }

        if (status.SessionEnded || status.WarningLevel == BalanceWarningLevels.Exhausted)
        {
            if (status.SessionEnded) _activeSession = null;

            // Khóa giao diện trước khi báo, để khách không dùng tiếp trong lúc hộp thoại mở.
            ClearSessionDisplay();
            ShowPage("login");
            SetStatus(status.Message, error: true);
            if (!await CloseSessionOrReconnectAsync(source, "HetTien")) return;

            SetStatus(status.Message, error: true);
            MessageBox.Show(
                _view,
                status.Message,
                status.WarningLevel == BalanceWarningLevels.Exhausted
                    ? "Phiên đã tự động kết thúc"
                    : "Bạn đã bị đăng xuất",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (!status.HasActiveSession || _activeSession is null) return;

        _clientPage.WelcomeLabel.Text = $"Số dư khả dụng ước tính: {status.RemainingBalance:N0} đồng.";

        // Server bản cũ chỉ gửi ShouldWarn, không gửi mức cảnh báo.
        string level = status.WarningLevel == BalanceWarningLevels.None && status.ShouldWarn
            ? BalanceWarningLevels.Minutes15
            : status.WarningLevel;
        if (WarningRank(level) == 0)
        {
            ResetBalanceWarning();
            return;
        }

        bool urgent = level == BalanceWarningLevels.Minutes5;
        double minutes = Math.Max(0, Math.Ceiling(status.EstimatedRemaining.TotalMinutes));
        _clientPage.ShowBalanceBanner($"Còn khoảng {minutes:N0} phút sử dụng. {status.Message}", urgent);

        bool raised = WarningRank(level) > WarningRank(_highestWarnedLevel);
        // Gán cả khi mức giảm: nạp thêm tiền rồi gần hết lại thì vẫn cảnh báo.
        _highestWarnedLevel = level;
        if (!raised) return;

        SetStatus(status.Message, error: true);
        _balanceToast?.Close();
        _balanceToast = new BalanceWarningToast(status.Message, urgent);
        _balanceToast.ShowNear(_view);
    }

    private void ResetBalanceWarning()
    {
        _highestWarnedLevel = BalanceWarningLevels.None;
        _clientPage.HideBalanceBanner();
        _balanceToast?.Close();
        _balanceToast = null;
    }

    private static int WarningRank(string level) => level switch
    {
        BalanceWarningLevels.Minutes15 => 1,
        BalanceWarningLevels.Minutes5 => 2,
        _ => 0
    };

    // Cửa sổ nổi không lấy focus và không chặn thao tác của khách.
    [DesignerCategory("")]
    private sealed class BalanceWarningToast : Form
    {
        private readonly System.Windows.Forms.Timer _autoClose;

        internal BalanceWarningToast(string message, bool urgent)
        {
            Text = "Cảnh báo số dư";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(380, 110);
            BackColor = Pages.ClientDashboardControl.WarningBackColor(urgent);
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                Text = message,
                AccessibleName = "Nội dung cảnh báo số dư",
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(14),
                Font = new Font("Segoe UI", 11, FontStyle.Bold),
                ForeColor = Pages.ClientDashboardControl.WarningForeColor(urgent)
            });
            _autoClose = new System.Windows.Forms.Timer { Interval = urgent ? 30_000 : 10_000 };
            _autoClose.Tick += (_, _) => Close();
        }

        protected override bool ShowWithoutActivation => true;

        internal void ShowNear(Form owner)
        {
            Rectangle area = Screen.FromControl(owner).WorkingArea;
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
            _autoClose.Start();
            Show(owner);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _autoClose.Dispose();
            base.Dispose(disposing);
        }
    }
}
