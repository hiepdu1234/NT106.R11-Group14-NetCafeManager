using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;

namespace NetCafeManager.Server.Persistence;

/// <summary>
/// Row locks and retries for services that compute a new value from a stored one (balance, stock).
/// Such a service runs at READ COMMITTED and locks the row here BEFORE reading it. SERIALIZABLE made
/// unrelated purchases block each other through index range locks. Always lock in this order:
/// application locks, then account, service item, usage session.
/// </summary>
internal static class SqlConcurrency
{
    private const int MaxAttempts = 6;

    // Both limits keep the reply below the 10-second timeout of the desktop client.
    // SQL Server looks for deadlocks every 5 seconds, so a victim may only hear of it then.
    private static readonly TimeSpan DeadlockRetryLimit = TimeSpan.FromSeconds(7);

    // An application lock refused quickly was a deadlock too. One refused after its own
    // timeout is still taken; waiting for it again would outlast the client.
    private static readonly TimeSpan OtherRetryLimit = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Runs a self-contained unit of work again after a lock conflict. SQL Server has rolled
    /// the transaction back by then, so the operation must open its own context and transaction.
    /// </summary>
    public static async Task<T> RetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        long startedAt = Stopwatch.GetTimestamp();
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception ex) when (
                attempt < MaxAttempts &&
                IsLockConflict(ex) &&
                Stopwatch.GetElapsedTime(startedAt) <
                    (IsDeadlock(ex) ? DeadlockRetryLimit : OtherRetryLimit))
            {
                await Task.Delay(
                    Random.Shared.Next(15, 40 * attempt),
                    cancellationToken);
            }
        }
    }

    public static Task LockAccountAsync(
        NetCafeDbContext db,
        Guid accountId,
        CancellationToken cancellationToken) =>
        LockAsync(
            db,
            $"DECLARE @Row int; SELECT @Row = 1 FROM dbo.TAI_KHOAN WITH (UPDLOCK, ROWLOCK) WHERE MaTK = {accountId};",
            cancellationToken);

    public static Task LockServiceItemAsync(
        NetCafeDbContext db,
        int serviceItemId,
        CancellationToken cancellationToken) =>
        LockAsync(
            db,
            $"DECLARE @Row int; SELECT @Row = 1 FROM dbo.DICH_VU WITH (UPDLOCK, ROWLOCK) WHERE MaDV = {serviceItemId};",
            cancellationToken);

    public static Task LockUsageSessionAsync(
        NetCafeDbContext db,
        long usageSessionId,
        CancellationToken cancellationToken) =>
        LockAsync(
            db,
            $"DECLARE @Row int; SELECT @Row = 1 FROM dbo.PHIEN_SU_DUNG WITH (UPDLOCK, ROWLOCK) WHERE MaPhien = {usageSessionId};",
            cancellationToken);

    /// <summary>
    /// 1205: chosen as deadlock victim. 51002: raised by the services when
    /// sp_getapplock is refused, before anything is written.
    /// </summary>
    private static bool IsLockConflict(Exception? exception) =>
        HasSqlError(exception, static number => number is 1205 or 51002);

    private static bool IsDeadlock(Exception? exception) =>
        HasSqlError(exception, static number => number == 1205);

    private static bool HasSqlError(Exception? exception, Func<int, bool> matches)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is SqlException sqlException && matches(sqlException.Number))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task LockAsync(
        NetCafeDbContext db,
        FormattableString sql,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "A row lock only lasts until the end of the transaction; begin one first.");
        }

        await db.Database.ExecuteSqlInterpolatedAsync(sql, cancellationToken);
    }
}
