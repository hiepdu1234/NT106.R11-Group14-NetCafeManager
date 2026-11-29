namespace NetCafeManager.Client.Dialogs;

// Optional dialog for future UX; existing automatic reconnect still uses the status bar.
internal static class ConnectionErrorDialog
{
    internal static void Show(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "Lỗi kết nối", MessageBoxButtons.OK, MessageBoxIcon.Error);
}
