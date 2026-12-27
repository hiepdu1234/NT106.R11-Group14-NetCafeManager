using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Server.Logging;

namespace NetCafeManager.Server.Persistence;

/// <summary>
/// Locking rules shared by every service that writes to SQL Server.
/// <para>
/// Transactions run at READ COMMITTED. SERIALIZABLE made unrelated machines block each
/// other through index range locks.
/// </para>
/// <para>
/// A service that computes a new value from a stored one (balance, stock, machine status)
/// must lock that row here BEFORE reading it. Always lock in this order: application locks,
/// then account, computer, service item, usage session.
/// </para>
/// </summary>
internal static class SqlConcurrency
{
    private const int MaxAttempts = 6;

    // Both limits keep the reply below the 10-second timeout of the desktop client.
    // SQL Server looks for deadlocks every 5 seconds, so a victim may only hear of it then.
    private static readonly TimeSpan DeadlockRetryLimit = TimeSpan.FromSeconds(7);

    // An application lock refused quickly was a deadlock too. One refused after its own
    // 5-second timeout is still taken; waiting for it again would outlast the client.
    private static readonly TimeSpan OtherRetryLimit = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Runs a self-contained unit of work again after a lock conflict. SQL Server has rolled
    /// the transaction back by then, so the operation must open its own context and transaction.
    /// </summary>
    public static async Task<T> RetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken,
        bool retryDuplicateKey = false)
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
                (IsLockConflict(ex) || (retryDuplicateKey && IsDuplicateKey(ex))) &&
                Stopwatch.GetElapsedTime(startedAt) <
                    (IsDeadlock(ex) ? DeadlockRetryLimit : OtherRetryLimit))
            {
                ServerLog.Info("SQL_RETRY", $"SQL lock conflict, retry {attempt}.", ("attempt", attempt));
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

    public static Task LockComputerAsync(
        NetCafeDbContext db,
        int computerId,
        CancellationToken cancellationToken) =>
        LockAsync(
            db,
            $"DECLARE @Row int; SELECT @Row = 1 FROM dbo.MAY_TINH WITH (UPDLOCK, ROWLOCK) WHERE MaMay = {computerId};",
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
    /// 1205: chosen as deadlock victim. The others are raised by the services when
    /// sp_getapplock is refused, always before anything is written.
    /// </summary>
    public static bool IsLockConflict(Exception? exception) =>
        HasSqlError(exception, static number => number is 1205 or 51001 or 51002 or 51003 or 51004 or 51021);

    private static bool IsDeadlock(Exception? exception) =>
        HasSqlError(exception, static number => number == 1205);

    private static bool IsDuplicateKey(Exception? exception) =>
        HasSqlError(exception, static number => number is 2601 or 2627);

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
