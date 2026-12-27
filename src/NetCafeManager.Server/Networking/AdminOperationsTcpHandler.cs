using System.Globalization;
using System.Text.Json;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Customers;
using NetCafeManager.Server.Inventory;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Monitoring;
using NetCafeManager.Server.Statistics;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Statistics;

namespace NetCafeManager.Server.Networking;

public sealed class AdminOperationsTcpHandler
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan AccountAuditTimeout = TimeSpan.FromSeconds(4);

    private static readonly HashSet<string> SupportedTypes =
    [
        NetworkMessageTypes.AdminCustomerList,
        NetworkMessageTypes.AdminCustomerCreate,
        NetworkMessageTypes.AdminCustomerUpdate,
        NetworkMessageTypes.AdminHourPackageList,
        NetworkMessageTypes.AdminHourPackageSave,
        NetworkMessageTypes.AdminTopUp,
        NetworkMessageTypes.AdminTopUpHistory,
        NetworkMessageTypes.AdminInventoryList,
        NetworkMessageTypes.AdminInventorySave,
        NetworkMessageTypes.AdminInventoryAdjust,
        NetworkMessageTypes.AdminInventoryDelete,
        NetworkMessageTypes.AdminInvoiceList,
        NetworkMessageTypes.AdminInvoiceSessionList,
        NetworkMessageTypes.AdminInvoiceCreate,
        NetworkMessageTypes.AdminInvoiceSetStatus,
        NetworkMessageTypes.AdminRefundCreate,
        NetworkMessageTypes.AdminRefundHistory,
        NetworkMessageTypes.AdminMachineList,
        NetworkMessageTypes.AdminMachineSetStatus,
        NetworkMessageTypes.AdminMachineHistoryList,
        NetworkMessageTypes.AdminMachineCreateEnrollment,
        NetworkMessageTypes.AdminMachineRevokeKey,
        NetworkMessageTypes.AdminRemoteCommandQueue,
        NetworkMessageTypes.AdminRemoteCommandHistory,
        NetworkMessageTypes.AdminWakeOnLan,
        NetworkMessageTypes.AdminHostLanInfo,
        NetworkMessageTypes.AdminProcessSnapshotList,
        NetworkMessageTypes.AdminBlockPolicyList,
        NetworkMessageTypes.AdminBlockPolicySave,
        NetworkMessageTypes.AdminBlockPolicyToggle,
        NetworkMessageTypes.AdminViolationList,
        NetworkMessageTypes.AdminStatisticsOverview,
        NetworkMessageTypes.AdminAuditList,
        NetworkMessageTypes.AdminCloudSyncStatus
    ];

    private readonly CustomerManagementService _customers;
    private readonly HourPackageService _hourPackages;
    private readonly TopUpService _topUps;
    private readonly ProductInventoryService _inventory;
    private readonly InvoiceService _invoices;
    private readonly BalanceRefundService _refunds;
    private readonly AuthenticationService _authentication;
    private readonly MachineAdministrationService? _machines;
    private readonly RemoteCommandService? _remoteCommands;
    private readonly AdministrativeAuditService? _audit;
    private readonly MachineEnrollmentService? _enrollments;
    private readonly Func<CancellationToken, Task<CloudSyncStatusSummary>>? _cloudSyncStatus;
    private readonly ProcessMonitoringService? _processMonitoring;
    private readonly WakeOnLanService? _wakeOnLan;
    private readonly UsageStatisticsService? _statistics;
    private readonly HostLanInfoService? _hostLanInfo;
    private readonly AccessRevoker? _access;
    private readonly Func<int, string?>? _programVersionOf;

    public AdminOperationsTcpHandler(
        CustomerManagementService customers,
        HourPackageService hourPackages,
        TopUpService topUps,
        ProductInventoryService inventory,
        InvoiceService invoices,
        BalanceRefundService refunds,
        AuthenticationService authentication,
        MachineAdministrationService? machines = null,
        RemoteCommandService? remoteCommands = null,
        AdministrativeAuditService? audit = null,
        MachineEnrollmentService? enrollments = null,
        Func<CancellationToken, Task<CloudSyncStatusSummary>>? cloudSyncStatus = null,
        ProcessMonitoringService? processMonitoring = null,
        WakeOnLanService? wakeOnLan = null,
        UsageStatisticsService? statistics = null,
        HostLanInfoService? hostLanInfo = null,
        AccessRevoker? access = null,
        Func<int, string?>? programVersionOf = null)
    {
        _customers = customers ?? throw new ArgumentNullException(nameof(customers));
        _hourPackages = hourPackages ?? throw new ArgumentNullException(nameof(hourPackages));
        _topUps = topUps ?? throw new ArgumentNullException(nameof(topUps));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _invoices = invoices ?? throw new ArgumentNullException(nameof(invoices));
        _refunds = refunds ?? throw new ArgumentNullException(nameof(refunds));
        _authentication = authentication
            ?? throw new ArgumentNullException(nameof(authentication));
        _machines = machines;
        _remoteCommands = remoteCommands;
        _audit = audit;
        _enrollments = enrollments;
        _cloudSyncStatus = cloudSyncStatus;
        _processMonitoring = processMonitoring;
        _wakeOnLan = wakeOnLan;
        _statistics = statistics;
        _hostLanInfo = hostLanInfo;
        _access = access;
        _programVersionOf = programVersionOf;
    }

    public async Task<NetworkMessage?> HandleAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (!SupportedTypes.Contains(request.Type))
        {
            return null;
        }

        if (!TryValidateAdministrator(context))
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_AUTHORIZATION_REQUIRED",
                "Cần đăng nhập bằng tài khoản quản trị viên để thực hiện thao tác này.");
        }

        if (IsMachineAdministrationMessage(request.Type) &&
            (_machines is null || _remoteCommands is null || _audit is null))
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MACHINE_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng quản trị máy trạm.");
        }

        try
        {
            return request.Type switch
            {
                NetworkMessageTypes.AdminCustomerList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _customers.ListAsync(context.User!, cancellationToken)),
                NetworkMessageTypes.AdminCustomerCreate =>
                    await CreateCustomerAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminCustomerUpdate =>
                    await UpdateCustomerAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminHourPackageList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _hourPackages.ListForAdministrationAsync(
                            context.User!,
                            cancellationToken)),
                NetworkMessageTypes.AdminHourPackageSave =>
                    await SaveHourPackageAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminTopUp =>
                    await TopUpAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminTopUpHistory =>
                    NetworkResponseFactory.Result(
                        request,
                        await _topUps.GetHistoryAsync(
                            context.User!,
                            Deserialize<CustomerIdRequest>(request).CustomerId,
                            cancellationToken)),
                NetworkMessageTypes.AdminInventoryList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _inventory.ListAsync(context.User!, cancellationToken)),
                NetworkMessageTypes.AdminInventorySave =>
                    await SaveInventoryItemAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminInventoryAdjust =>
                    await AdjustStockAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminInventoryDelete =>
                    await DeleteInventoryItemAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminInvoiceList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _invoices.ListAsync(context.User!, cancellationToken: cancellationToken)),
                NetworkMessageTypes.AdminInvoiceSessionList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _invoices.ListUninvoicedSessionsAsync(
                            context.User!,
                            cancellationToken: cancellationToken)),
                NetworkMessageTypes.AdminInvoiceCreate =>
                    await CreateInvoiceAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminInvoiceSetStatus =>
                    await SetInvoiceStatusAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminRefundCreate =>
                    await RefundAsync(request, context, cancellationToken),
                NetworkMessageTypes.AdminRefundHistory =>
                    NetworkResponseFactory.Result(
                        request,
                        await _refunds.GetHistoryAsync(
                            context.User!,
                            Deserialize<CustomerIdRequest>(request).CustomerId,
                            cancellationToken)),
                NetworkMessageTypes.AdminMachineList =>
                    NetworkResponseFactory.Result(
                        request,
                        await ListMachinesAsync(context.User!, cancellationToken)),
                NetworkMessageTypes.AdminMachineSetStatus =>
                    await SetMachineStatusAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminMachineHistoryList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _machines!.ListHistoryAsync(
                            context.User!,
                            Deserialize<MachineStatusHistoryRequest>(request).ComputerId,
                            cancellationToken)),
                NetworkMessageTypes.AdminMachineCreateEnrollment =>
                    await CreateMachineEnrollmentAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminMachineRevokeKey =>
                    await RevokeMachineKeyAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminRemoteCommandQueue =>
                    await QueueRemoteCommandAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminRemoteCommandHistory =>
                    NetworkResponseFactory.Result(
                        request,
                        await _remoteCommands!.ListAsync(
                            context.User!,
                            Deserialize<RemoteCommandHistoryRequest>(request).ComputerId,
                            cancellationToken)),
                NetworkMessageTypes.AdminWakeOnLan =>
                    await SendWakeOnLanAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminHostLanInfo =>
                    await GetHostLanInfoAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminProcessSnapshotList =>
                    await ListProcessSnapshotsAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminBlockPolicyList =>
                    await ListBlockPoliciesAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminBlockPolicySave =>
                    await SaveBlockPolicyAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminBlockPolicyToggle =>
                    await ToggleBlockPolicyAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminViolationList =>
                    await ListViolationsAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminStatisticsOverview =>
                    await GetStatisticsOverviewAsync(
                        request,
                        context,
                        cancellationToken),
                NetworkMessageTypes.AdminAuditList =>
                    NetworkResponseFactory.Result(
                        request,
                        await _audit!.ListRecentAsync(
                            context.User!,
                            cancellationToken)),
                NetworkMessageTypes.AdminCloudSyncStatus =>
                    NetworkResponseFactory.Result(
                        request,
                        _cloudSyncStatus is null
                            ? new CloudSyncStatusSummary(
                                false,
                                false,
                                0,
                                0,
                                null,
                                "Chưa cấu hình đồng bộ Cloud (chế độ LAN cục bộ).")
                            : await _cloudSyncStatus(cancellationToken)),
                _ => null
            };
        }
        catch (JsonException)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_INVALID_REQUEST",
                "Dữ liệu thao tác quản trị không hợp lệ.");
        }
        catch (UnauthorizedAccessException)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_FORBIDDEN",
                "Tài khoản hiện tại không có quyền quản trị.");
        }
    }

    private async Task<NetworkMessage> SendWakeOnLanAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_wakeOnLan is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_WOL_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng Wake-on-LAN.");
        }

        WakeOnLanRequest payload = Deserialize<WakeOnLanRequest>(request);
        AdminResult<WakeOnLanResponse> result =
            await _wakeOnLan.SendWakeOnLanAsync(
                context.User!,
                payload,
                cancellationToken);
        if (_audit is not null)
        {
            await _audit.TryRecordAsync(
                context.User!,
                request.Type,
                "Computer",
                payload.ComputerId.ToString(),
                result.IsSuccess,
                result.Message,
                cancellationToken,
                context.VerifiedMachine?.MachineName);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> GetHostLanInfoAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_hostLanInfo is null)
        {
            return NetworkResponseFactory.Result(
                request,
                new HostLanInfoSummary(
                    Environment.MachineName,
                    "127.0.0.1",
                    5050,
                    HostLanInfoService.DiscoverLanIpv4Addresses(),
                    false,
                    null,
                    10_000m,
                    DateTimeOffset.UtcNow));
        }

        return NetworkResponseFactory.Result(
            request,
            await _hostLanInfo.GetSummaryAsync(
                context.User!,
                cancellationToken: cancellationToken));
    }

    private async Task<NetworkMessage> ListProcessSnapshotsAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MONITORING_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng theo dõi tiến trình.");
        }

        AdminProcessSnapshotRequest payload = request.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new AdminProcessSnapshotRequest()
            : Deserialize<AdminProcessSnapshotRequest>(request);
        return NetworkResponseFactory.Result(
            request,
            await _processMonitoring.ListSnapshotsAsync(
                context.User!,
                payload.ComputerId,
                cancellationToken));
    }

    private async Task<NetworkMessage> ListBlockPoliciesAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MONITORING_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng theo dõi tiến trình.");
        }

        return NetworkResponseFactory.Result(
            request,
            await _processMonitoring.ListPoliciesAsync(
                context.User!,
                cancellationToken));
    }

    private async Task<NetworkMessage> SaveBlockPolicyAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MONITORING_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng theo dõi tiến trình.");
        }

        SaveBlockPolicyRequest payload = Deserialize<SaveBlockPolicyRequest>(request);
        AdminResult<BlockPolicySummary> result =
            await _processMonitoring.SavePolicyAsync(
                context.User!,
                payload,
                cancellationToken);
        if (_audit is not null)
        {
            await _audit.TryRecordAsync(
                context.User!,
                request.Type,
                "BlockPolicy",
                payload.ProcessName?.Trim(),
                result.IsSuccess,
                result.Message,
                cancellationToken,
                context.VerifiedMachine?.MachineName);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> ToggleBlockPolicyAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MONITORING_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng theo dõi tiến trình.");
        }

        ToggleBlockPolicyRequest payload = Deserialize<ToggleBlockPolicyRequest>(request);
        AdminResult<BlockPolicySummary> result =
            await _processMonitoring.TogglePolicyAsync(
                context.User!,
                payload,
                cancellationToken);
        if (_audit is not null)
        {
            await _audit.TryRecordAsync(
                context.User!,
                request.Type,
                "BlockPolicy",
                result.Value?.Value ?? payload.ProcessName?.Trim(),
                result.IsSuccess,
                result.Message,
                cancellationToken,
                context.VerifiedMachine?.MachineName);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> ListViolationsAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_processMonitoring is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_MONITORING_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng theo dõi tiến trình.");
        }

        PolicyViolationFilterRequest payload = request.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new PolicyViolationFilterRequest()
            : Deserialize<PolicyViolationFilterRequest>(request);
        return NetworkResponseFactory.Result(
            request,
            await _processMonitoring.ListViolationsAsync(
                context.User!,
                payload,
                cancellationToken));
    }

    private async Task<NetworkMessage> GetStatisticsOverviewAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_statistics is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_STATISTICS_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng thống kê.");
        }

        StatisticsQueryRequest payload = request.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? new StatisticsQueryRequest()
            : Deserialize<StatisticsQueryRequest>(request);
        return NetworkResponseFactory.Result(
            request,
            await _statistics.GetOverviewAsync(
                context.User!,
                payload,
                cancellationToken));
    }

    private async Task<NetworkMessage> SetMachineStatusAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        SetMachineStatusRequest payload =
            Deserialize<SetMachineStatusRequest>(request);
        AdminResult<MachineAdminSummary> result =
            await _machines!.SetStatusAsync(
                context.User!,
                payload,
                cancellationToken);
        await _audit!.TryRecordAsync(
            context.User!,
            request.Type,
            "Computer",
            payload.ComputerId.ToString(),
            result.IsSuccess,
            result.Message,
            cancellationToken,
            context.VerifiedMachine?.MachineName);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> CreateMachineEnrollmentAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_enrollments is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_ENROLLMENT_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng cấp mã ghép máy.");
        }

        CreateMachineEnrollmentRequest payload =
            Deserialize<CreateMachineEnrollmentRequest>(request);
        AdminResult<MachineEnrollmentIssuedDto> result =
            await _enrollments.IssueEnrollmentAsync(
                context.User!,
                payload,
                cancellationToken);
        if (_audit is not null)
        {
            await _audit.TryRecordAsync(
                context.User!,
                request.Type,
                "Computer",
                payload.ComputerName?.Trim(),
                result.IsSuccess,
                result.Message,
                cancellationToken,
                context.VerifiedMachine?.MachineName);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> RevokeMachineKeyAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        if (_enrollments is null)
        {
            return NetworkResponseFactory.Error(
                request,
                "ADMIN_ENROLLMENT_NOT_CONFIGURED",
                "Server chưa cấu hình chức năng thu hồi khóa máy.");
        }

        RevokeMachineKeyRequest payload =
            Deserialize<RevokeMachineKeyRequest>(request);
        AdminResult<MachineKeyRevokedDto> result =
            await _enrollments.RevokeKeyAsync(
                context.User!,
                payload,
                cancellationToken);
        if (_audit is not null)
        {
            await _audit.TryRecordAsync(
                context.User!,
                request.Type,
                "Computer",
                payload.ComputerId.ToString(),
                result.IsSuccess,
                result.Message,
                cancellationToken,
                context.VerifiedMachine?.MachineName);
        }

        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> QueueRemoteCommandAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        QueueRemoteCommandRequest payload =
            Deserialize<QueueRemoteCommandRequest>(request);
        AdminResult<RemoteCommandSummary> result =
            await _remoteCommands!.QueueAsync(
                context.User!,
                payload,
                cancellationToken);
        await _audit!.TryRecordAsync(
            context.User!,
            request.Type,
            "Computer",
            payload.ComputerId.ToString(),
            result.IsSuccess,
            result.Message,
            cancellationToken,
            context.VerifiedMachine?.MachineName);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> CreateCustomerAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        CreateCustomerRequest payload = Deserialize<CreateCustomerRequest>(request);
        CustomerResult<CustomerSummary> result = await _customers.CreateAsync(
            context.User!,
            payload,
            cancellationToken);
        await RecordAccountActionAsync(
            context,
            request.Type,
            result.Value?.Username ?? payload.Username,
            result.IsSuccess,
            result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> UpdateCustomerAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        UpdateCustomerRequest payload = Deserialize<UpdateCustomerRequest>(request);
        CustomerSummary? before = await FindAuditedCustomerAsync(
            context.User!,
            payload.CustomerId,
            cancellationToken);
        CustomerResult<CustomerSummary> result = await _customers.UpdateAsync(
            context.User!,
            payload,
            cancellationToken);
        int endedSessions = result.Value is { IsActive: false } locked && _access is not null
            ? await _access.RevokeAsync(locked.Id, AccessRevocation.AccountLocked)
            : 0;
        await RecordAccountActionAsync(
            context,
            request.Type,
            before?.Username ?? payload.CustomerId.ToString(),
            result.IsSuccess,
            (before is not null && result is { IsSuccess: true, Value: { } after }
                ? DescribeCustomerChange(before, after)
                : result.Message) +
            (endedSessions > 0 ? " Đã kết thúc phiên đang chơi." : string.Empty));
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> TopUpAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        TopUpRequest payload = Deserialize<TopUpRequest>(request);
        CustomerSummary? customer = await FindAuditedCustomerAsync(
            context.User!,
            payload.CustomerId,
            cancellationToken);
        BillingResult<TopUpReceipt> result = await _topUps.TopUpAsync(
            context.User!,
            payload,
            cancellationToken);
        // Number and amount first: the log screen cuts long lines. The service message tells
        // a repeated command, which adds no money, from a new one.
        await RecordAccountActionAsync(
            context,
            request.Type,
            customer?.Username ?? payload.CustomerId.ToString(),
            result.IsSuccess,
            result.Value is { } receipt
                ? $"GD #{receipt.TransactionId}: {Money(receipt.Amount)}, số dư {Money(receipt.NewBalance)}. " +
                  $"{result.Message} Gói: {receipt.PackageName}."
                : result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> RefundAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        BalanceRefundRequest payload = Deserialize<BalanceRefundRequest>(request);
        CustomerSummary? customer = await FindAuditedCustomerAsync(
            context.User!,
            payload.CustomerId,
            cancellationToken);
        BillingResult<BalanceRefundReceipt> result = await _refunds.RefundAllAndCloseAsync(
            context.User!,
            payload,
            cancellationToken);
        if (result.IsSuccess && _access is not null)
        {
            await _access.RevokeAsync(payload.CustomerId, AccessRevocation.AccountLocked);
        }

        await RecordAccountActionAsync(
            context,
            request.Type,
            customer?.Username ?? payload.CustomerId.ToString(),
            result.IsSuccess,
            result.Value is { } receipt
                ? $"GD #{receipt.TransactionId}: hoàn {Money(receipt.Amount)}. {result.Message}"
                : result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    // Runs before the change, so that a failure here cannot hide a change already stored.
    private async Task<CustomerSummary?> FindAuditedCustomerAsync(
        AuthenticatedUser actor,
        Guid customerId,
        CancellationToken cancellationToken) =>
        _audit is null
            ? null
            : (await _customers.FindAsync(actor, customerId, cancellationToken)).Value;

    private async Task<NetworkMessage> SaveHourPackageAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        SaveHourPackageRequest payload = Deserialize<SaveHourPackageRequest>(request);
        BillingResult<HourPackageSummary> result = await _hourPackages.SaveAsync(
            context.User!,
            payload,
            cancellationToken);
        await RecordActionAsync(
            context,
            request.Type,
            "HourPackage",
            result.Value?.Id.ToString() ?? payload.PackageId?.ToString(),
            result.IsSuccess,
            result.Value is { } package
                ? $"{result.Message} {package.Name}: {package.Hours} giờ, {Money(package.Price)}" +
                  $"{(package.IsActive ? "" : ", ngừng bán")}."
                : result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> SaveInventoryItemAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        SaveServiceItemRequest payload = Deserialize<SaveServiceItemRequest>(request);
        InventoryResult<ServiceItemSummary> result = await _inventory.SaveAsync(
            context.User!,
            payload,
            cancellationToken);
        await RecordActionAsync(
            context,
            request.Type,
            "ServiceItem",
            result.Value?.Id.ToString() ?? payload.ItemId?.ToString(),
            result.IsSuccess,
            result.Value is { } item
                ? $"{result.Message} {item.Name}: {Money(item.UnitPrice)}."
                : result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> AdjustStockAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        AdjustStockRequest payload = Deserialize<AdjustStockRequest>(request);
        InventoryResult<ServiceItemSummary> result = await _inventory.AdjustStockAsync(
            context.User!,
            payload,
            cancellationToken);
        await RecordActionAsync(
            context,
            request.Type,
            "ServiceItem",
            payload.ItemId.ToString(),
            result.IsSuccess,
            result.Value is { } item
                ? $"{result.Message} {item.Name}: {payload.QuantityDelta:+0;-0;0}, còn {item.StockQuantity}."
                : result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> DeleteInventoryItemAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        int itemId = Deserialize<ServiceItemIdRequest>(request).ItemId;
        InventoryResult<bool> result = await _inventory.DeleteAsync(
            context.User!,
            itemId,
            cancellationToken);
        await RecordActionAsync(
            context,
            request.Type,
            "ServiceItem",
            itemId.ToString(),
            result.IsSuccess,
            result.Message);
        return NetworkResponseFactory.Result(request, result);
    }

    private async Task<NetworkMessage> CreateInvoiceAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        CreateInvoiceRequest payload = Deserialize<CreateInvoiceRequest>(request);
        InvoiceResult<InvoiceSummary> result = await _invoices.CreateAsync(
            context.User!,
            payload,
            cancellationToken);
        await RecordInvoiceActionAsync(context, request.Type, result, $"phiên #{payload.UsageSessionId}");
        return NetworkResponseFactory.Result(request, result);
    }

    private Task RecordInvoiceActionAsync(
        TcpConnectionContext context,
        string action,
        InvoiceResult<InvoiceSummary> result,
        string? fallbackTarget) =>
        RecordActionAsync(
            context,
            action,
            "Invoice",
            result.Value?.Id.ToString() ?? fallbackTarget,
            result.IsSuccess,
            result.Value is { } invoice
                ? $"{result.Message} Phiên #{invoice.UsageSessionId}, tổng {Money(invoice.TotalAmount)}."
                : result.Message);

    // The version is known only while a machine is connected, so it is not in the database.
    private async Task<IReadOnlyList<MachineAdminSummary>> ListMachinesAsync(
        AuthenticatedUser administrator,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MachineAdminSummary> machines =
            await _machines!.ListAsync(administrator, cancellationToken);
        return _programVersionOf is null
            ? machines
            : [.. machines.Select(machine =>
                machine with { ProgramVersion = _programVersionOf(machine.Id) })];
    }

    private Task RecordAccountActionAsync(
        TcpConnectionContext context,
        string action,
        string? username,
        bool succeeded,
        string description) =>
        RecordActionAsync(context, action, "Account", username, succeeded, description);

    private async Task RecordActionAsync(
        TcpConnectionContext context,
        string action,
        string targetType,
        string? targetId,
        bool succeeded,
        string description)
    {
        if (_audit is null)
        {
            return;
        }

        // Not the token of the connection: the change is stored by now and must be logged
        // even if the administrator has just gone offline.
        using var timeout = new CancellationTokenSource(AccountAuditTimeout);
        if (!await _audit.TryRecordAsync(
                context.User!,
                action,
                targetType,
                targetId,
                succeeded,
                description,
                timeout.Token,
                context.VerifiedMachine?.MachineName))
        {
            ServerLog.Warning("AUDIT_NOT_WRITTEN", $"Khong ghi duoc nhat ky quan tri: {action}", ("action", action));
        }
    }

    private static string DescribeCustomerChange(
        CustomerSummary before,
        CustomerSummary after)
    {
        var changes = new List<string>();
        if (before.IsActive != after.IsActive)
        {
            changes.Add(after.IsActive ? "mở khóa tài khoản" : "khóa tài khoản");
        }

        if (before.Email != after.Email)
        {
            changes.Add("đổi email");
        }

        if (before.FullName != after.FullName)
        {
            changes.Add("đổi họ tên");
        }

        return changes.Count == 0
            ? "Đã lưu tài khoản, không có thay đổi."
            : $"Đã {string.Join(", ", changes)}.";
    }

    private static string Money(decimal amount) =>
        amount.ToString("#,##0.##", CultureInfo.GetCultureInfo("vi-VN")) + " đ";

    private async Task<NetworkMessage> SetInvoiceStatusAsync(
        NetworkMessage request,
        TcpConnectionContext context,
        CancellationToken cancellationToken)
    {
        InvoiceStatusRequest payload = Deserialize<InvoiceStatusRequest>(request);
        InvoiceResult<InvoiceSummary> result = await _invoices.SetStatusAsync(
            context.User!,
            payload.InvoiceId,
            payload.Status?.Trim() ?? string.Empty,
            cancellationToken);
        await RecordInvoiceActionAsync(context, request.Type, result, payload.InvoiceId.ToString());
        return NetworkResponseFactory.Result(request, result);
    }

    private bool TryValidateAdministrator(TcpConnectionContext context)
    {
        return context.User?.Role == UserRole.Administrator &&
               !string.IsNullOrWhiteSpace(context.SessionToken) &&
               _authentication.TryValidateSession(
                   context.SessionToken,
                   out UserSession? session) &&
               session?.UserId == context.User.Id;
    }

    private static T Deserialize<T>(NetworkMessage request)
    {
        return request.Data.Deserialize<T>(JsonOptions)
            ?? throw new JsonException(
                $"Không đọc được dữ liệu {typeof(T).Name}.");
    }

    private static bool IsMachineAdministrationMessage(string type) => type is
        NetworkMessageTypes.AdminMachineList or
        NetworkMessageTypes.AdminMachineSetStatus or
        NetworkMessageTypes.AdminMachineHistoryList or
        NetworkMessageTypes.AdminRemoteCommandQueue or
        NetworkMessageTypes.AdminRemoteCommandHistory or
        NetworkMessageTypes.AdminAuditList;
}
