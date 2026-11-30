using System.Text.Json;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Customers;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Inventory;
using NetCafeManager.Shared.Invoices;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL: " + name);
    Console.WriteLine("PASS: " + name);
}

static async Task VerifyMachine(IServerGateway gateway, MockScenario scenario)
{
    await gateway.ConnectAsync(new ServerConnectionOptions("mock.invalid", 5050, "MOCK-PC"), default);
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
    Check((await gateway.SendAsync<object, MachineAdminSummary[]>(NetworkMessageTypes.AdminMachineList, new { }, default)).Length > 0, "Machines");
    Check((await gateway.SendAsync<object, AdministrativeAuditSummary[]>(NetworkMessageTypes.AdminAuditList, new { }, default)).Length > 0, "Audit");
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
    bool denied = false;
    try { await gateway.SendAsync<object, JsonElement>(NetworkMessageTypes.AdminCustomerList, new { }, default); }
    catch (InvalidOperationException) { denied = true; }
    Check(denied, "Client denied Admin request");
    await gateway.DisconnectAsync();
    Check(gateway.State == ConnectionState.Disconnected, "Disconnect");
}
Console.WriteLine("MockGatewaySmoke complete.");
