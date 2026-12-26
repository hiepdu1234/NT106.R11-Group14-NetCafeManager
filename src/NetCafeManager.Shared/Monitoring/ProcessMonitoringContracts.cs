namespace NetCafeManager.Shared.Monitoring;

public static class ProcessMonitoringDefaults
{
    public static readonly TimeSpan ReportInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ViolationDeduplicationWindow = TimeSpan.FromSeconds(60);
    public const int MaxProcessesPerReport = 250;
}

public static class BlockPolicyTypes
{
    public const string Process = "TienTrinh";
    public const string Website = "Website";
}

public static class BlockPolicyModes
{
    public const string BlockAndKill = "Chan";
    public const string WarnOnly = "CanhBao";
}

public static class ViolationActions
{
    public const string Warned = "CanhBao";
    public const string BlockedAndTerminated = "ChanVaDong";
    public const string TerminateFailed = "KhongDongDuoc";
}

public static class ProtectedProcessNames
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "system",
        "idle",
        "registry",
        "smss",
        "csrss",
        "wininit",
        "services",
        "lsass",
        "svchost",
        "fontdrvhost",
        "winlogon",
        "dwm",
        "explorer",
        "sihost",
        "taskhostw",
        "ctfmon",
        "conhost",
        "dllhost",
        "WmiPrvSE",
        "spoolsv",
        "SearchHost",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "RuntimeBroker",
        "ApplicationFrameHost",
        "SecurityHealthService",
        "MsMpEng",
        "sqlservr",
        "sqlwriter",
        "dotnet",
        "netcafemanager.client",
        "netcafemanager.server",
        "netcafemanager.admin"
    };

    public static string NormalizeExecutableName(string? rawName)
    {
        string trimmed = (rawName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        int slash = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        if (slash >= 0 && slash + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slash + 1)..];
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.Trim().ToLowerInvariant();
    }

    public static string ToCanonicalProcessFileName(string? rawName)
    {
        string baseName = NormalizeExecutableName(rawName);
        return baseName.Length == 0 ? string.Empty : $"{baseName}.exe";
    }

    public static bool IsProtected(string? rawName)
    {
        string baseName = NormalizeExecutableName(rawName);
        return baseName.Length == 0 || Names.Contains(baseName);
    }
}

public sealed record RunningProcessItem(
    int ProcessId,
    string ProcessName,
    string? WindowTitle = null);

public sealed record ReportedProcessAction(
    int BlockPolicyId,
    string ProcessName,
    bool Terminated,
    string? Note = null);

public sealed record ProcessReportRequest(
    DateTimeOffset CollectedAt,
    IReadOnlyList<RunningProcessItem> Processes,
    IReadOnlyList<ReportedProcessAction>? LastActions = null);

public sealed record DetectedProcessViolation(
    long ViolationId,
    int BlockPolicyId,
    string ProcessName,
    string Mode,
    bool ShouldTerminate,
    string WarningMessage);

public sealed record ProcessReportResponse(
    DateTimeOffset ReceivedAt,
    int TotalProcessesRecorded,
    IReadOnlyList<DetectedProcessViolation> Violations);

public sealed record AdminProcessSnapshotRequest(
    int ComputerId = 0);

public sealed record ClientRunningProcessView(
    int ComputerId,
    string ComputerName,
    Guid? AccountId,
    string? Username,
    int ProcessId,
    string ProcessName,
    string? WindowTitle,
    bool IsBlocked,
    string? PolicyMode,
    int? BlockPolicyId,
    DateTimeOffset ReportedAt);

public sealed record BlockPolicySummary(
    int Id,
    string Type,
    string Value,
    string Mode,
    bool IsActive,
    string CreatedByUsername,
    DateTimeOffset CreatedAt);

public sealed record SaveBlockPolicyRequest(
    int? PolicyId,
    string? ProcessName,
    string Mode = BlockPolicyModes.BlockAndKill,
    bool IsActive = true);

public sealed record ToggleBlockPolicyRequest(
    int? PolicyId,
    string? ProcessName,
    bool IsActive,
    string? Mode = null);

public sealed record PolicyViolationFilterRequest(
    int ComputerId = 0,
    int Limit = 200);

public sealed record PolicyViolationSummary(
    long Id,
    int ComputerId,
    string ComputerName,
    Guid? AccountId,
    string? Username,
    int BlockPolicyId,
    string PolicyMode,
    string DetectedValue,
    string ActionTaken,
    DateTimeOffset DetectedAt);
