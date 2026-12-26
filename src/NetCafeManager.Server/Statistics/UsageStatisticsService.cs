using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Statistics;

namespace NetCafeManager.Server.Statistics;

public sealed class UsageStatisticsService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;

    public UsageStatisticsService(
        string connectionString,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<UsageStatisticsOverview> GetOverviewAsync(
        AuthenticatedUser actor,
        StatisticsQueryRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Cần quyền Quản trị viên để xem thống kê.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTime nowUtc = now.UtcDateTime;
        DateTime? fromUtc = request?.FromUtc?.UtcDateTime;
        DateTime? toUtc = request?.ToUtc?.UtcDateTime;

        await using var db = new NetCafeDbContext(_options);

        var accounts = await db.Accounts
            .AsNoTracking()
            .Where(row => row.Role == nameof(UserRole.Client))
            .OrderBy(row => row.Username)
            .Select(row => new
            {
                row.Id,
                row.Username,
                row.FullName,
                row.Balance,
                row.IsActive
            })
            .ToListAsync(cancellationToken);

        var computers = await db.Computers
            .AsNoTracking()
            .OrderBy(row => row.Name)
            .Select(row => new
            {
                row.Id,
                row.Name,
                row.Status,
                row.ConnectionStatus,
                row.LastHeartbeatAtUtc
            })
            .ToListAsync(cancellationToken);

        var sessionsQuery = db.UsageSessions.AsNoTracking();
        if (fromUtc.HasValue)
        {
            sessionsQuery = sessionsQuery.Where(row => row.StartedAtUtc >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            sessionsQuery = sessionsQuery.Where(row => row.StartedAtUtc <= toUtc.Value);
        }

        var sessions = await sessionsQuery
            .Select(row => new
            {
                row.Id,
                row.AccountId,
                row.ComputerId,
                row.StartedAtUtc,
                row.EndedAtUtc,
                row.HourlyRateApplied,
                row.UsageCost,
                row.Status,
                row.EndReason
            })
            .ToListAsync(cancellationToken);

        var serviceUsages = await db.ServiceUsages
            .AsNoTracking()
            .Where(row => (!fromUtc.HasValue || row.UsageSession.StartedAtUtc >= fromUtc.Value) &&
                          (!toUtc.HasValue || row.UsageSession.StartedAtUtc <= toUtc.Value))
            .Select(row => new
            {
                row.UsageSession.AccountId,
                LineTotal = (decimal)row.Quantity * row.UnitPriceApplied
            })
            .ToListAsync(cancellationToken);

        var topUps = await db.TopUpTransactions
            .AsNoTracking()
            .Where(row => (!fromUtc.HasValue || row.CreatedAtUtc >= fromUtc.Value) &&
                          (!toUtc.HasValue || row.CreatedAtUtc <= toUtc.Value))
            .Select(row => new
            {
                row.AccountId,
                row.Amount
            })
            .ToListAsync(cancellationToken);

        var violations = await db.PolicyViolations
            .AsNoTracking()
            .Where(row => (!fromUtc.HasValue || row.DetectedAtUtc >= fromUtc.Value) &&
                          (!toUtc.HasValue || row.DetectedAtUtc <= toUtc.Value))
            .Select(row => new
            {
                row.ComputerId,
                row.AccountId
            })
            .ToListAsync(cancellationToken);

        var remoteCommands = await db.RemoteCommands
            .AsNoTracking()
            .Where(row => (!fromUtc.HasValue || row.SentAtUtc >= fromUtc.Value) &&
                          (!toUtc.HasValue || row.SentAtUtc <= toUtc.Value))
            .GroupBy(row => row.ComputerId)
            .Select(g => new { ComputerId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var statusIncidents = await db.MachineStatusHistories
            .AsNoTracking()
            .Where(row => (row.NewStatus == ComputerStatuses.Disconnected ||
                           row.NewStatus == ComputerStatuses.Incident ||
                           row.NewStatus == ComputerStatuses.Maintenance) &&
                          (!fromUtc.HasValue || row.ChangedAtUtc >= fromUtc.Value) &&
                          (!toUtc.HasValue || row.ChangedAtUtc <= toUtc.Value))
            .GroupBy(row => row.ComputerId)
            .Select(g => new { ComputerId = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        double ComputeMinutes(DateTime startedUtc, DateTime? endedUtc)
        {
            DateTime effectiveEnd = endedUtc ?? nowUtc;
            return Math.Max(0d, (effectiveEnd - startedUtc).TotalMinutes);
        }

        decimal ComputeEffectiveUsageCost(DateTime startedUtc, DateTime? endedUtc, decimal rate, decimal recordedCost, string status)
        {
            if (endedUtc.HasValue || status == UsageSessionStatuses.Ended)
            {
                return recordedCost;
            }

            decimal billedMinutes = Math.Max(1m, (decimal)Math.Ceiling(Math.Max(0d, (nowUtc - startedUtc).TotalMinutes)));
            return decimal.Round(rate * billedMinutes / 60m, 2, MidpointRounding.AwayFromZero);
        }

        var remoteCmdByComputer = remoteCommands.ToDictionary(x => x.ComputerId, x => x.Count);
        var incidentByComputer = statusIncidents.ToDictionary(x => x.ComputerId, x => x.Count);

        var accountStats = accounts.Select(acc =>
        {
            var accSessions = sessions.Where(s => s.AccountId == acc.Id).ToList();
            double minutes = Math.Round(accSessions.Sum(s => ComputeMinutes(s.StartedAtUtc, s.EndedAtUtc)), 1);
            decimal usageCost = accSessions.Sum(s =>
                ComputeEffectiveUsageCost(s.StartedAtUtc, s.EndedAtUtc, s.HourlyRateApplied, s.UsageCost, s.Status));
            decimal serviceCost = serviceUsages.Where(u => u.AccountId == acc.Id).Sum(u => u.LineTotal);
            decimal topUpSum = topUps.Where(t => t.AccountId == acc.Id).Sum(t => t.Amount);
            int violationCount = violations.Count(v => v.AccountId == acc.Id);
            DateTime? lastStarted = accSessions.Count == 0
                ? null
                : accSessions.Max(s => s.StartedAtUtc);

            return new AccountUsageStatisticSummary(
                acc.Id,
                acc.Username,
                acc.FullName ?? string.Empty,
                acc.Balance,
                acc.IsActive,
                accSessions.Count,
                minutes,
                usageCost,
                serviceCost,
                topUpSum,
                violationCount,
                lastStarted.HasValue ? new DateTimeOffset(lastStarted.Value, TimeSpan.Zero) : null);
        }).ToList();

        var machineStats = computers.Select(comp =>
        {
            var compSessions = sessions.Where(s => s.ComputerId == comp.Id).ToList();
            double minutes = Math.Round(compSessions.Sum(s => ComputeMinutes(s.StartedAtUtc, s.EndedAtUtc)), 1);
            decimal usageCost = compSessions.Sum(s =>
                ComputeEffectiveUsageCost(s.StartedAtUtc, s.EndedAtUtc, s.HourlyRateApplied, s.UsageCost, s.Status));
            int disconnectSessionEnds = compSessions.Count(s => s.EndReason == "MatKetNoi");
            int historyIncidents = incidentByComputer.GetValueOrDefault(comp.Id, 0);
            int cmdCount = remoteCmdByComputer.GetValueOrDefault(comp.Id, 0);
            int violationCount = violations.Count(v => v.ComputerId == comp.Id);

            return new MachineUsageStatisticSummary(
                comp.Id,
                comp.Name,
                comp.Status,
                comp.ConnectionStatus,
                compSessions.Count,
                minutes,
                usageCost,
                cmdCount,
                disconnectSessionEnds + historyIncidents,
                violationCount,
                comp.LastHeartbeatAtUtc.HasValue
                    ? new DateTimeOffset(comp.LastHeartbeatAtUtc.Value, TimeSpan.Zero)
                    : null);
        }).ToList();

        double totalMinutes = sessions.Sum(s => ComputeMinutes(s.StartedAtUtc, s.EndedAtUtc));
        decimal totalUsageRevenue = sessions.Sum(s =>
            ComputeEffectiveUsageCost(s.StartedAtUtc, s.EndedAtUtc, s.HourlyRateApplied, s.UsageCost, s.Status));
        decimal totalServiceRevenue = serviceUsages.Sum(u => u.LineTotal);
        decimal totalTopUpAmount = topUps.Sum(t => t.Amount);

        return new UsageStatisticsOverview(
            now,
            sessions.Count,
            Math.Round(totalMinutes / 60d, 2),
            totalUsageRevenue,
            totalServiceRevenue,
            totalTopUpAmount,
            violations.Count,
            accountStats,
            machineStats);
    }
}
