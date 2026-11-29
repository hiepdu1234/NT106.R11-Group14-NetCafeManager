namespace NetCafeManager.Client.Dialogs;

internal static class ConfirmCommandDialog
{
    internal static bool Show(IWin32Window? owner, string message) =>
        MessageBox.Show(owner, message, "Xác nhận lệnh điều khiển", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
}
