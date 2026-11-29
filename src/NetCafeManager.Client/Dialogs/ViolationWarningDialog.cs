namespace NetCafeManager.Client.Dialogs;

// Reserved for an actual violation event from a later feature; not wired to any flow yet.
internal static class ViolationWarningDialog
{
    internal static void Show(IWin32Window owner, string message) =>
        MessageBox.Show(owner, message, "Cảnh báo vi phạm", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
