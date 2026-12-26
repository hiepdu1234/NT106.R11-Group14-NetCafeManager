namespace NetCafeManager.Client.Dialogs;

internal static class ViolationWarningDialog
{
    internal static void Show(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "Cảnh báo vi phạm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
