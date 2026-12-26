namespace NetCafeManager.Shared.Statistics;

public sealed record StatisticsQueryRequest(
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

public sealed record AccountUsageStatisticSummary(
    Guid AccountId,
    string Username,
    string FullName,
    decimal CurrentBalance,
    bool IsActive,
    int SessionCount,
    double TotalMinutes,
    decimal TotalUsageCost,
    decimal TotalServiceCost,
    decimal TotalTopUpAmount,
    int ViolationCount,
    DateTimeOffset? LastSessionAt);

public sealed record MachineUsageStatisticSummary(
    int ComputerId,
    string ComputerName,
    string CurrentStatus,
    string ConnectionStatus,
    int SessionCount,
    double TotalMinutes,
    decimal TotalUsageCost,
    int RemoteCommandCount,
    int DisconnectOrIncidentCount,
    int ViolationCount,
    DateTimeOffset? LastHeartbeatAt);

public sealed record UsageStatisticsOverview(
    DateTimeOffset GeneratedAt,
    int TotalSessions,
    double TotalHours,
    decimal TotalUsageRevenue,
    decimal TotalServiceRevenue,
    decimal TotalTopUpAmount,
    int TotalViolations,
    IReadOnlyList<AccountUsageStatisticSummary> ByAccount,
    IReadOnlyList<MachineUsageStatisticSummary> ByMachine);
