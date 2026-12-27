using System.Runtime.ExceptionServices;

namespace NetCafeManager.Client.Dialogs;

/// <summary>
/// Hộp thoại làm việc với Server trong lúc đang mở. Mất kết nối thì hộp thoại tự đóng, vì câu trả
/// lời của người dùng chỉ có nghĩa với kết nối đã hỏi.
/// </summary>
internal abstract class SecurityDialog : Form
{
    protected SecurityDialog(string title, Size size)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = size;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = Theme.Surface;
        FormClosing += (_, e) => e.Cancel = Running && e.CloseReason == CloseReason.UserClosing;
    }

    /// <summary>Đang chờ Server trả lời; chưa được đóng.</summary>
    protected bool Running { get; set; }

    /// <summary>Lý do hộp thoại phải đóng; được ném lại cho nơi đã mở nó.</summary>
    protected Exception? Failure { get; set; }

    internal DialogResult ShowAbove(IWin32Window owner)
    {
        DialogResult result = ShowDialog(owner);
        if (Failure is not null) ExceptionDispatchInfo.Throw(Failure);
        return result;
    }

    internal void Abandon(string reason)
    {
        Failure ??= new InvalidOperationException(reason);
        if (!Running) Close();
    }
}
