using System.Text.Json;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Statistics;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

static Task<T> Request<T>(IServerGateway gateway, string type, object payload) => gateway.SendAsync<object, T>(type, payload, default);

static async Task VerifyMachine(IServerGateway gateway, MockScenario scenario)
{
    await gateway.ConnectAsync(new ServerConnectionOptions("mock.invalid", 5050, "MOCK-PC"), default);
    bool denied = false;
    try { await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport, new ProcessReportRequest(DateTimeOffset.UtcNow, [])); }
    catch (InvalidOperationException) { denied = true; }
    Check(denied, "Process report requires verified machine");
    var begin = await gateway.SendAsync<MachineHandshakeBeginRequest, SessionResult<MachineHandshakeChallenge>>(
        NetworkMessageTypes.MachineHandshakeBegin, new("MOCK-PC"), default);
    var challenge = begin.Value ?? throw new Exception("Missing mock challenge");
    var completed = await gateway.SendAsync<MachineHandshakeCompleteRequest, SessionResult<VerifiedMachine>>(
        NetworkMessageTypes.MachineHandshakeComplete, new(challenge.ChallengeId, MachineHandshakeProof.ComputeBase64(scenario.Key, challenge)), default);
    Check(completed.IsSuccess, "Machine handshake");
}

var scenario = new MockScenario("inventory");
await using (var gateway = new MockServerGateway(scenario))
{
    await VerifyMachine(gateway, scenario);
    var bad = await gateway.SendAsync<LoginRequest, LoginResponse>(NetworkMessageTypes.AuthLogin, new("mock-admin", "wrong"), default);
    Check(!bad.IsSuccess, "Wrong password rejected");
    var admin = await gateway.SendAsync<LoginRequest, LoginResponse>(NetworkMessageTypes.AuthLogin, new("mock-admin", "MockTest123"), default);
    Check(admin.IsSuccess && admin.User?.Role == UserRole.Administrator, "Admin login role");
    Check((await gateway.SendAsync<object, CustomerSummary[]>(NetworkMessageTypes.AdminCustomerList, new { }, default)).Length > 0, "Customers");
    bool failed = false;
    try { await gateway.SendAsync<object, ServiceItemSummary[]>(NetworkMessageTypes.AdminInventoryList, new { }, default); }
    catch (InvalidOperationException) { failed = true; }
    Check(failed && gateway.State == ConnectionState.Connected, "Inventory fails without disconnecting");
    Check((await gateway.SendAsync<object, HourPackageSummary[]>(NetworkMessageTypes.AdminHourPackageList, new { }, default)).Length > 0, "Other tab still works");
    Check((await gateway.SendAsync<object, ServiceItemSummary[]>(NetworkMessageTypes.AdminInventoryList, new { }, default)).Length > 0, "Inventory retry");
    Check((await gateway.SendAsync<object, InvoiceSummary[]>(NetworkMessageTypes.AdminInvoiceList, new { }, default)).Length > 0, "Invoices");
    Check((await gateway.SendAsync<object, UninvoicedSessionSummary[]>(NetworkMessageTypes.AdminInvoiceSessionList, new { }, default)).Length > 0, "Sessions without invoice");
    Check((await gateway.SendAsync<object, MachineAdminSummary[]>(NetworkMessageTypes.AdminMachineList, new { }, default)).Length > 0, "Machines");
    Check((await gateway.SendAsync<object, AdministrativeAuditSummary[]>(NetworkMessageTypes.AdminAuditList, new { }, default)).Length > 0, "Audit");

    var host = await Request<HostLanInfoSummary>(gateway, NetworkMessageTypes.AdminHostLanInfo, new { });
    Check(host.Port == 5050 && host.LanIpv4Addresses.Count > 0 && !host.TlsEnabled && host.CertificateSha256 is null, "Host LAN direct response");
    var noMac = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(1));
    var badMac = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(1, "not-a-mac"));
    var badPort = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(1, "02:00:00:00:00:01", Port: 0));
    var badBroadcast = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(1, "02:00:00:00:00:01", "invalid"));
    var badComputer = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(999, "02:00:00:00:00:01"));
    Check(!noMac.IsSuccess && !badMac.IsSuccess && !badPort.IsSuccess && !badBroadcast.IsSuccess && !badComputer.IsSuccess, "WoL validation");
    var wol = await Request<AdminResult<WakeOnLanResponse>>(gateway, NetworkMessageTypes.AdminWakeOnLan, new WakeOnLanRequest(1, "02-00-00-aa-bb-01", "192.0.2.255", 7));
    Check(wol.IsSuccess && wol.Value is { PacketBytesSent: 102, NormalizedMacAddress: "02:00:00:AA:BB:01", BroadcastEndpoint: "192.0.2.255:7" }, "WoL simulated response");

    var initial = await Request<ClientRunningProcessView[]>(gateway, NetworkMessageTypes.AdminProcessSnapshotList, new AdminProcessSnapshotRequest());
    Check(initial.Length > 0 && initial.Any(x => x.IsBlocked), "Initial process snapshot and policy matching");
    Check((await Request<ClientRunningProcessView[]>(gateway, NetworkMessageTypes.AdminProcessSnapshotList, new AdminProcessSnapshotRequest(999))).Length == 0, "Process machine filter");
    var policies = await Request<BlockPolicySummary[]>(gateway, NetworkMessageTypes.AdminBlockPolicyList, new { });
    Check(policies.Any(x => x.Mode == BlockPolicyModes.WarnOnly) && policies.Any(x => x.Mode == BlockPolicyModes.BlockAndKill), "Policy list modes");
    var protectedPolicy = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave, new SaveBlockPolicyRequest(null, "explorer.exe"));
    var emptyPolicy = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave, new SaveBlockPolicyRequest(null, ""));
    var badMode = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave, new SaveBlockPolicyRequest(null, "smoke-app.exe", "invalid"));
    var missingPolicy = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave, new SaveBlockPolicyRequest(999, "smoke-app.exe"));
    Check(!protectedPolicy.IsSuccess && !emptyPolicy.IsSuccess && !badMode.IsSuccess && !missingPolicy.IsSuccess, "Policy save rejection branches");
    var saved = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave,
        new SaveBlockPolicyRequest(null, "C:\\Games\\SMOKE-APP.EXE"));
    var savedPolicy = saved.Value ?? throw new Exception("Missing saved policy");
    Check(saved.IsSuccess && savedPolicy.Value == "smoke-app.exe" && savedPolicy.Mode == BlockPolicyModes.BlockAndKill, "Save canonical process policy");

    RunningProcessItem[] reportItems = [new(900, "smoke-app.exe", "Smoke"), new(901, "samplegame.exe"), new(902, "explorer.exe"), new(900, "duplicate.exe")];
    var report = await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport,
        new ProcessReportRequest(DateTimeOffset.UtcNow, reportItems));
    Check(report.IsSuccess && report.Value is { TotalProcessesRecorded: 3 } && report.Value.Violations.Count == 2 &&
        report.Value.Violations.Single(x => x.ProcessName == "smoke-app.exe").ShouldTerminate &&
        !report.Value.Violations.Single(x => x.ProcessName == "samplegame.exe").ShouldTerminate, "Process report deduplicates PID and distinguishes kill from warning");
    var repeated = await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport,
        new ProcessReportRequest(DateTimeOffset.UtcNow, reportItems, [new(savedPolicy.Id, "smoke-app.exe", true)]));
    Check(repeated.Value?.Violations.Single(x => x.ProcessName == "smoke-app.exe").ViolationId == report.Value!.Violations.Single(x => x.ProcessName == "smoke-app.exe").ViolationId, "Violation deduplication window");
    var violations = await Request<PolicyViolationSummary[]>(gateway, NetworkMessageTypes.AdminViolationList, new PolicyViolationFilterRequest());
    Check(violations.Length == 2 && violations.Single(x => x.BlockPolicyId == savedPolicy.Id).ActionTaken == ViolationActions.BlockedAndTerminated, "Reported termination updates violation history");
    await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport,
        new ProcessReportRequest(DateTimeOffset.UtcNow, reportItems, [new(savedPolicy.Id, "smoke-app.exe", false, "Mock failure")]));
    violations = await Request<PolicyViolationSummary[]>(gateway, NetworkMessageTypes.AdminViolationList, new PolicyViolationFilterRequest());
    Check(violations.Single(x => x.BlockPolicyId == savedPolicy.Id).ActionTaken == ViolationActions.TerminateFailed, "Failed termination recorded");
    Check((await Request<PolicyViolationSummary[]>(gateway, NetworkMessageTypes.AdminViolationList, new PolicyViolationFilterRequest(999))).Length == 0 &&
        (await Request<PolicyViolationSummary[]>(gateway, NetworkMessageTypes.AdminViolationList, new PolicyViolationFilterRequest(Limit: 1))).Length == 1, "Violation machine filter and limit");

    var disabled = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicyToggle, new ToggleBlockPolicyRequest(savedPolicy.Id, null, false));
    var snapshot = await Request<ClientRunningProcessView[]>(gateway, NetworkMessageTypes.AdminProcessSnapshotList, new AdminProcessSnapshotRequest(1));
    Check(disabled.IsSuccess && disabled.Value is { IsActive: false } && !snapshot.Single(x => x.ProcessId == 900).IsBlocked, "Toggle by id immediately updates snapshot");
    var enabled = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicyToggle, new ToggleBlockPolicyRequest(null, "SMOKE-APP.EXE", true, BlockPolicyModes.WarnOnly));
    Check(enabled.IsSuccess && enabled.Value?.Id == savedPolicy.Id && enabled.Value.Mode == BlockPolicyModes.WarnOnly, "Toggle by name retains policy id and changes mode");
    var createdByToggle = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicyToggle, new ToggleBlockPolicyRequest(null, "toggle-new.exe", true));
    Check(createdByToggle.IsSuccess && createdByToggle.Value is { IsActive: true }, "Toggle creates policy for selected allowed process");
    var updated = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicySave,
        new SaveBlockPolicyRequest(createdByToggle.Value!.Id, "toggle-new.exe", BlockPolicyModes.WarnOnly, false));
    Check(updated.IsSuccess && updated.Value is { IsActive: false, Mode: BlockPolicyModes.WarnOnly }, "Save existing policy");
    var invalidToggle = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicyToggle, new ToggleBlockPolicyRequest(999, null, true));
    var protectedToggle = await Request<AdminResult<BlockPolicySummary>>(gateway, NetworkMessageTypes.AdminBlockPolicyToggle, new ToggleBlockPolicyRequest(null, "dotnet.exe", true));
    Check(!invalidToggle.IsSuccess && !protectedToggle.IsSuccess, "Toggle rejection branches");
    var largeReport = await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport,
        new ProcessReportRequest(DateTimeOffset.UtcNow, Enumerable.Range(1, ProcessMonitoringDefaults.MaxProcessesPerReport + 10).Select(i => new RunningProcessItem(i, "allowed.exe")).ToArray()));
    Check(largeReport.Value is { Violations.Count: 0 } && largeReport.Value.TotalProcessesRecorded == ProcessMonitoringDefaults.MaxProcessesPerReport, "Process report cap and allowed-only report");

    var overview = await Request<UsageStatisticsOverview>(gateway, NetworkMessageTypes.AdminStatisticsOverview, new StatisticsQueryRequest());
    Check(overview.TotalSessions >= 1 && overview.TotalHours >= 1 && overview.TotalUsageRevenue >= 10000m && overview.TotalServiceRevenue == 5000m &&
        overview.TotalTopUpAmount == 100000m && overview.TotalViolations == violations.Length && overview.ByAccount.Count == 1 && overview.ByMachine.Count == 1, "Statistics totals and detail tables");
    var future = await Request<UsageStatisticsOverview>(gateway, NetworkMessageTypes.AdminStatisticsOverview,
        new StatisticsQueryRequest(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(2)));
    Check(future.TotalSessions == 0 && future.TotalHours == 0 && future.TotalUsageRevenue == 0 && future.TotalServiceRevenue == 0 && future.TotalTopUpAmount == 0 && future.TotalViolations == 0, "Statistics date range");

    string[] commands = [RemoteCommandTypes.LockComputer, RemoteCommandTypes.UnlockComputer, RemoteCommandTypes.LogoutComputer,
        RemoteCommandTypes.ShutdownComputer, RemoteCommandTypes.RestartComputer];
    foreach (string type in commands)
    {
        var command = await Request<AdminResult<RemoteCommandSummary>>(gateway, NetworkMessageTypes.AdminRemoteCommandQueue, new QueueRemoteCommandRequest(1, type));
        Check(command.IsSuccess && command.Value is { Status: RemoteCommandStatuses.Succeeded, AcknowledgedAt: not null, CompletedAt: not null } && command.Value.CommandType == type, "Simulated remote command: " + type);
    }
    var commandHistory = await Request<RemoteCommandSummary[]>(gateway, NetworkMessageTypes.AdminRemoteCommandHistory, new RemoteCommandHistoryRequest(1));
    Check(commandHistory.Length == 5 && commands.All(type => commandHistory.Count(x => x.CommandType == type) == 1), "Five-command history");
    var invalidCommand = await Request<AdminResult<RemoteCommandSummary>>(gateway, NetworkMessageTypes.AdminRemoteCommandQueue, new QueueRemoteCommandRequest(1, "invalid"));
    var invalidTarget = await Request<AdminResult<RemoteCommandSummary>>(gateway, NetworkMessageTypes.AdminRemoteCommandQueue, new QueueRemoteCommandRequest(999, RemoteCommandTypes.LockComputer));
    Check(!invalidCommand.IsSuccess && !invalidTarget.IsSuccess, "Remote command validation");
    var maintenance = await Request<AdminResult<MachineAdminSummary>>(gateway, NetworkMessageTypes.AdminMachineSetStatus,
        new SetMachineStatusRequest(1, ComputerStatuses.Maintenance, "Kiểm tra phần cứng"));
    var poll = await Request<SessionResult<RemoteCommandPollResponse>>(gateway, NetworkMessageTypes.MachineRemoteCommandPoll, new RemoteCommandPollRequest(DateTimeOffset.UtcNow));
    var heartbeat = await Request<MachineHeartbeatAck>(gateway, NetworkMessageTypes.MachineHeartbeat, new MachineHeartbeatRequest(DateTimeOffset.UtcNow));
    Check(maintenance.IsSuccess && poll.Value is { PendingCommand: null, ComputerStatus: ComputerStatuses.Maintenance, MaintenanceReason: "Kiểm tra phần cứng" } &&
        heartbeat.ComputerStatus == ComputerStatuses.Maintenance && heartbeat.MaintenanceReason == "Kiểm tra phần cứng", "Maintenance reason in poll and heartbeat; no OS command delivery");
    await Request<AdminResult<MachineAdminSummary>>(gateway, NetworkMessageTypes.AdminMachineSetStatus, new SetMachineStatusRequest(1, ComputerStatuses.Available, null));
    var paid = await Request<InvoiceResult<InvoiceSummary>>(gateway, NetworkMessageTypes.AdminInvoiceSetStatus, new InvoiceStatusRequest(1, InvoiceStatuses.Paid));
    var unpaid = await Request<InvoiceResult<InvoiceSummary>>(gateway, NetworkMessageTypes.AdminInvoiceSetStatus, new InvoiceStatusRequest(1, InvoiceStatuses.Unpaid));
    Check(paid.IsSuccess && !unpaid.IsSuccess && !string.IsNullOrWhiteSpace(unpaid.Message), "Invoice rejects unpaid transition with reason");
    var envelope = await gateway.SendRequestAsync(new NetworkMessage(Guid.NewGuid().ToString("N"), NetworkMessageTypes.AdminBlockPolicySave,
        "MOCK-PC", null, JsonSerializer.SerializeToElement(new SaveBlockPolicyRequest(null, "explorer.exe"))));
    ResponseMetadata.ValidateResponse(envelope);
    Check(envelope.IsSuccess == false && envelope.Message == ResponseMetadata.ReadString(envelope.Data, "message"), "Business rejection reason retained in response envelope");

    using var canceled = new CancellationTokenSource(); canceled.Cancel();
    bool wasCanceled = false;
    try { await gateway.SendAsync<object, JsonElement>(NetworkMessageTypes.AdminAuditList, new { }, canceled.Token); }
    catch (OperationCanceledException) { wasCanceled = true; }
    Check(wasCanceled, "Cancellation");
    await gateway.SendAsync<object, JsonElement>(NetworkMessageTypes.AuthLogout, new { }, default);
    var client = await gateway.SendAsync<LoginRequest, LoginResponse>(NetworkMessageTypes.AuthLogin, new("mock-client", "MockTest123"), default);
    Check(client.IsSuccess && client.User?.Role == UserRole.Client, "Client login role");
    var session = await gateway.SendAsync<object, SessionResult<UsageSessionSummary>>(NetworkMessageTypes.SessionStart, new { }, default);
    Check(session.IsSuccess && session.Value is not null, "Client session");
    Check((await gateway.SendAsync<object, ServiceItemSummary[]>(NetworkMessageTypes.ProductList, new { }, default)).Length > 0, "Products");
    var clientReport = await Request<SessionResult<ProcessReportResponse>>(gateway, NetworkMessageTypes.MachineProcessReport,
        new ProcessReportRequest(DateTimeOffset.UtcNow, [new(1234, "smoke-app.exe", "Client smoke")]));
    Check(clientReport.IsSuccess && clientReport.Value?.Violations.Single().ShouldTerminate == false, "Client process report and warning-only policy");
    bool denied = false;
    try { await gateway.SendAsync<object, JsonElement>(NetworkMessageTypes.AdminCustomerList, new { }, default); }
    catch (InvalidOperationException) { denied = true; }
    Check(denied, "Client denied Admin request");
    foreach (string adminType in new[] { NetworkMessageTypes.AdminHostLanInfo,
        NetworkMessageTypes.AdminBlockPolicySave, NetworkMessageTypes.AdminStatisticsOverview })
    {
        bool refused = false;
        try { await Request<JsonElement>(gateway, adminType, new { }); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused, "Client denied Admin request: " + adminType);
    }
    var ended = await Request<SessionResult<UsageSessionSummary>>(gateway, NetworkMessageTypes.SessionEnd,
        new EndUsageSessionRequest(session.Value!.SessionId, "Smoke hoàn tất"));
    Check(ended.IsSuccess && ended.Value is { Status: UsageSessionStatuses.Ended }, "Client session end");
    await Request<JsonElement>(gateway, NetworkMessageTypes.AuthLogout, new { });
    await Request<LoginResponse>(gateway, NetworkMessageTypes.AuthLogin, new LoginRequest("mock-admin", "MockTest123"));
    snapshot = await Request<ClientRunningProcessView[]>(gateway, NetworkMessageTypes.AdminProcessSnapshotList, new AdminProcessSnapshotRequest(1));
    Check(snapshot.Single().Username == "mock-client" && snapshot.Single().AccountId == client.User!.Id && snapshot.Single().IsBlocked, "Snapshot preserves reported client identity");
    overview = await Request<UsageStatisticsOverview>(gateway, NetworkMessageTypes.AdminStatisticsOverview, new StatisticsQueryRequest());
    Check(overview.TotalSessions >= 2 && overview.ByAccount.Single().ViolationCount >= 1 && overview.ByMachine.Single().RemoteCommandCount == 5, "Statistics reflect sessions, client violations and remote commands");
    await gateway.DisconnectAsync();
    Check(gateway.State == ConnectionState.Disconnected, "Disconnect");
}
Console.WriteLine("MockGatewaySmoke complete.");
