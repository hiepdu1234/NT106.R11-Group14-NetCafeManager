using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Client.Controllers;

internal sealed partial class ClientController
{
    private string? _maintenanceStatus;
    private string? _maintenanceReason;

    // Giữ nguyên khi mất kết nối: khách không thể thoát màn hình khóa bằng cách rút mạng.
    internal bool IsMaintenanceLocked => _maintenanceStatus is not null;

    private async Task ApplyMaintenanceStatusAsync(
        IServerGateway source,
        string status,
        string? reason)
    {
        // Không khóa máy quản trị, nếu không sẽ không còn chỗ để gỡ trạng thái bảo trì.
        bool blocked = status is ComputerStatuses.Maintenance or ComputerStatuses.Incident &&
                       SelectedMode() == WorkstationMode.Client;

        if (!blocked)
        {
            if (!IsMaintenanceLocked) return;

            _maintenanceStatus = null;
            _maintenanceReason = null;
            ShowPage("login");
            SetStatus(
                _remoteLocked
                    ? "Máy đang bị khóa. Hãy liên hệ quản trị viên."
                    : "Máy trạm đã hoạt động trở lại.",
                error: _remoteLocked,
                success: !_remoteLocked);
            return;
        }

        if (_maintenanceStatus != status || _maintenanceReason != reason)
        {
            _maintenanceStatus = status;
            _maintenanceReason = reason;
            _view.MaintenancePage.ShowReason(status == ComputerStatuses.Incident, reason);
            ShowPage("maintenance");
            SetStatus(_view.MaintenancePage.Title, error: true);
        }

        if (!_authenticated || _closingSession) return;

        ClearSessionDisplay();
        await CloseSessionOrReconnectAsync(source, "BaoTri");
    }
}
