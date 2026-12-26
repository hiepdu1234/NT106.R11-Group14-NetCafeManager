using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;

namespace NetCafeManager.Server.Administration;

public sealed class AdministrativeAuditService
{
    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly TimeProvider _clock;

    public AdministrativeAuditService(
        string connectionString,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<bool> TryRecordAsync(
        AuthenticatedUser actor,
        string action,
        string targetType,
        string? targetId,
        bool succeeded,
        string description,
        CancellationToken cancellationToken = default,
        string? sourceMachine = null)
    {
        if (!AdministratorGuard.IsAdministrator(actor)) return false;

        try
        {
            return await SqlConcurrency.RetryAsync(
                async () =>
                {
                    await using var db = new NetCafeDbContext(_options);
                    db.AdministrativeAudits.Add(new AdministrativeAudit
                    {
                        AdministratorAccountId = actor.Id,
                        Action = Limit(action, 80),
                        TargetType = Limit(targetType, 50),
                        TargetId = string.IsNullOrWhiteSpace(targetId)
                            ? null
                            : Limit(targetId.Trim(), 100),
                        Succeeded = succeeded,
                        Description = Limit(
                            string.IsNullOrWhiteSpace(description)
                                ? "Administrator command was processed."
                                : description.Trim(),
                            500),
                        CreatedAtUtc = _clock.GetUtcNow().UtcDateTime,
                        SourceMachine = string.IsNullOrWhiteSpace(sourceMachine)
                            ? null
                            : Limit(sourceMachine.Trim(), 100)
                    });
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (DbUpdateException ex)
        {
            LogFailure(ex);
            return false;
        }
        catch (DbException ex)
        {
            LogFailure(ex);
            // SQL Server is unreachable. The action itself is done; do not report it as failed.
            return false;
        }
        catch (InvalidOperationException ex)
        {
            LogFailure(ex);
            return false;
        }
    }

    // Who called says which action is missing in the audit; this says why.
    private static void LogFailure(Exception error) =>
        ServerLog.Error("DATABASE_WRITE_FAILED", $"Loi ghi nhat ky quan tri: {error.GetType().Name}", error);

    public async Task<IReadOnlyList<AdministrativeAuditSummary>> ListRecentAsync(
        AuthenticatedUser actor,
        CancellationToken cancellationToken = default)
    {
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            throw new UnauthorizedAccessException("Administrator role is required.");
        }

        await using var db = new NetCafeDbContext(_options);
        return await db.AdministrativeAudits
            .AsNoTracking()
            .OrderByDescending(audit => audit.CreatedAtUtc)
            .Take(300)
            .Select(audit => new AdministrativeAuditSummary(
                audit.Id,
                audit.AdministratorAccount.Username,
                audit.Action,
                audit.TargetType,
                audit.TargetId,
                audit.Succeeded,
                audit.Description,
                new DateTimeOffset(audit.CreatedAtUtc, TimeSpan.Zero),
                audit.SourceMachine))
            .ToListAsync(cancellationToken);
    }

    private static string Limit(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];
}

