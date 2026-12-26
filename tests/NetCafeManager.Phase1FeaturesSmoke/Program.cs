using System.Text.Json;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Machines;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Billing;
using NetCafeManager.Shared.Monitoring;
using NetCafeManager.Shared.Networking;

static void Check(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException("PHASE1 SMOKE FAILED: " + message);
    }
}

// 1. Two-tier BalanceWarningEvaluator (15 min & 5 min & Exhausted)
BalanceWarningState okState = BalanceWarningEvaluator.Evaluate(10_000m, 10_000m); // 60 mins
Check(!okState.ShouldWarn && okState.WarningLevel == BalanceWarningLevels.None, "60 mins must not warn");

BalanceWarningState warn15 = BalanceWarningEvaluator.Evaluate(2_000m, 10_000m); // 12 mins
Check(warn15.ShouldWarn && warn15.WarningLevel == BalanceWarningLevels.Minutes15, "12 mins must trigger Minutes15 warning");

BalanceWarningState warn5 = BalanceWarningEvaluator.Evaluate(800m, 10_000m); // 4.8 mins
Check(warn5.ShouldWarn && warn5.WarningLevel == BalanceWarningLevels.Minutes5, "4.8 mins must trigger Minutes5 urgent warning");

BalanceWarningState zero = BalanceWarningEvaluator.Evaluate(0m, 10_000m);
Check(zero.ShouldWarn && zero.WarningLevel == BalanceWarningLevels.Exhausted, "0 balance must trigger Exhausted");
Console.WriteLine("PASS [1/5] Two-tier 15m/5m BalanceWarningEvaluator verified.");

// 2. Wake-on-LAN MAC parser & 102-byte Magic Packet
Check(WakeOnLanService.TryParseMacAddress("aa-bb-cc-11-22-33", out byte[] macBytes, out string normMac) &&
      normMac == "AA:BB:CC:11:22:33", "Valid hyphenated MAC must normalize to AA:BB:CC:11:22:33");
Check(!WakeOnLanService.TryParseMacAddress("00:00:00:00:00:00", out _, out _), "All-zero MAC must be rejected");
Check(!WakeOnLanService.TryParseMacAddress("FF:FF:FF:FF:FF:FF", out _, out _), "Broadcast MAC must be rejected");
byte[] magic = WakeOnLanService.BuildMagicPacket(macBytes);
Check(magic.Length == 102 && magic.Take(6).All(b => b == 0xFF), "Magic packet must have 102 bytes starting with 6x0xFF");
for (int copy = 0; copy < 16; copy++)
{
    Check(magic.AsSpan(6 + copy * 6, 6).SequenceEqual(macBytes), $"Magic packet copy #{copy} mismatch");
}
Console.WriteLine("PASS [2/5] Wake-on-LAN MAC normalization and 102-byte UDP Magic Packet verified.");

// 3. Process monitoring normalization & system process protection
Check(ProtectedProcessNames.ToCanonicalProcessFileName(@"C:\Games\CheatEngine.EXE") == "cheatengine.exe",
    "Executable path must normalize to canonical filename");
Check(ProtectedProcessNames.IsProtected("explorer.exe") &&
      ProtectedProcessNames.IsProtected("svchost") &&
      ProtectedProcessNames.IsProtected("sqlservr.exe") &&
      ProtectedProcessNames.IsProtected("NetCafeManager.Client.exe"),
    "Critical Windows, SQL Server, and NetCafeManager processes must be protected");
Check(!ProtectedProcessNames.IsProtected("cheatengine.exe") &&
      !ProtectedProcessNames.IsProtected("wireshark.exe"),
    "Non-system user processes must be blockable");
Console.WriteLine("PASS [3/5] Process name normalization and system process protection verified.");

// 4. RemoteCommandTypes & NetworkLogMetadata recognition for all Phase 1 messages
string[] newCommands =
[
    RemoteCommandTypes.LockComputer,
    RemoteCommandTypes.UnlockComputer,
    RemoteCommandTypes.LogoutComputer,
    RemoteCommandTypes.ShutdownComputer,
    RemoteCommandTypes.RestartComputer
];
Check(newCommands.Distinct().Count() == 5, "All 5 remote command types must be distinct");

string[] phase1Messages =
[
    NetworkMessageTypes.MachineProcessReport,
    NetworkMessageTypes.AdminWakeOnLan,
    NetworkMessageTypes.AdminHostLanInfo,
    NetworkMessageTypes.AdminProcessSnapshotList,
    NetworkMessageTypes.AdminBlockPolicyList,
    NetworkMessageTypes.AdminBlockPolicySave,
    NetworkMessageTypes.AdminBlockPolicyToggle,
    NetworkMessageTypes.AdminViolationList,
    NetworkMessageTypes.AdminStatisticsOverview
];
JsonElement emptyObj = JsonSerializer.SerializeToElement(new { secret = "DO_NOT_LOG" });
foreach (string msgType in phase1Messages)
{
    var msg = new NetworkMessage(Guid.NewGuid().ToString("N"), msgType, "PC-01", null, emptyObj);
    string formatted = NetworkLogMetadata.Format(msg);
    Check(formatted.Contains($"type={msgType}", StringComparison.Ordinal) &&
          !formatted.Contains("DO_NOT_LOG", StringComparison.Ordinal),
        $"NetworkLogMetadata must recognize {msgType} without leaking payloads");
}
Console.WriteLine("PASS [4/5] All 5 RemoteCommandTypes and 9 Phase 1 NetworkMessageTypes verified.");

// 5. Host LAN IPv4 discovery
IReadOnlyList<string> lanIps = HostLanInfoService.DiscoverLanIpv4Addresses();
Check(lanIps.Count >= 1 && lanIps.All(ip => !string.IsNullOrWhiteSpace(ip)),
    "HostLanInfoService must return at least one valid IPv4 address");
Console.WriteLine($"PASS [5/5] HostLanInfoService discovered IPv4: {string.Join(", ", lanIps)}");

Console.WriteLine("Phase1FeaturesSmoke: ALL 5/5 SUITES PASSED ON .NET 10.");
