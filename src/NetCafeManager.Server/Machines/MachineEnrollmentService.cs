using System.Collections.Concurrent;
using System.Data;
using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Persistence;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

/// <summary>
/// Issues one-time workstation enrollment tokens, completes one-time enrollment
/// by persisting AES-256-GCM wrapped keys, and revokes compromised machine keys.
/// </summary>
public sealed class MachineEnrollmentService
{
    private const string LockPrefix = "NetCafeManager:MachineEnrollment:";
    private const int MinValidityMinutes = 5;
    private const int MaxValidityMinutes = 120;
    private const int MaxFailedEnrollmentsPerWindow = 8;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly MachineKeyProtector _protector;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, FailureWindowState> _failures = new(StringComparer.OrdinalIgnoreCase);

    public MachineEnrollmentService(
        string connectionString,
        MachineKeyProtector protector,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _clock = timeProvider ?? TimeProvider.System;
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;
    }

    public Task<AdminResult<MachineEnrollmentIssuedDto>> IssueEnrollmentAsync(
        AuthenticatedUser actor,
        CreateMachineEnrollmentRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => IssueEnrollmentCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<AdminResult<MachineEnrollmentIssuedDto>> IssueEnrollmentCoreAsync(
        AuthenticatedUser actor,
        CreateMachineEnrollmentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<MachineEnrollmentIssuedDto>.Failure(
                "ENROLLMENT_FORBIDDEN",
                "Chỉ quản trị viên được phép cấp mã ghép máy.");
        }

        string computerName = request.ComputerName?.Trim() ?? string.Empty;
        if (computerName.Length is < 1 or > 50 || computerName.Any(char.IsControl))
        {
            return AdminResult<MachineEnrollmentIssuedDto>.Failure(
                "ENROLLMENT_INVALID_NAME",
                "Tên máy trạm phải từ 1–50 ký tự và không chứa ký tự điều khiển.");
        }

        if (request.ValidityMinutes is < MinValidityMinutes or > MaxValidityMinutes)
        {
            return AdminResult<MachineEnrollmentIssuedDto>.Failure(
                "ENROLLMENT_INVALID_VALIDITY",
                $"Thời hạn mã ghép máy phải từ {MinValidityMinutes} đến {MaxValidityMinutes} phút.");
        }

        if (request.DeviceType is not null && !MachineDeviceTypeService.IsKnown(request.DeviceType))
        {
            return AdminResult<MachineEnrollmentIssuedDto>.Failure(
                "ENROLLMENT_INVALID_DEVICE_TYPE",
                "Loại máy phải là máy khách hoặc máy quản trị.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireEnrollmentLockAsync(db, computerName, cancellationToken);

        DateTimeOffset now = _clock.GetUtcNow();
        DateTime utcNow = now.UtcDateTime;

        Computer? computer = await db.Computers
            .SingleOrDefaultAsync(row => row.Name == computerName, cancellationToken);
        string deviceType = request.DeviceType ?? computer?.DeviceType ?? MachineDeviceTypes.Client;
        if (computer?.DeviceType == MachineDeviceTypes.Administration &&
            deviceType != MachineDeviceTypes.Administration &&
            !await db.Computers.AnyAsync(
                row => row.Id != computer.Id &&
                       row.DeviceType == MachineDeviceTypes.Administration &&
                       row.ProtectedKeyBase64 != null &&
                       row.KeyRevokedAtUtc == null,
                cancellationToken))
        {
            return AdminResult<MachineEnrollmentIssuedDto>.Failure(
                "ENROLLMENT_LAST_ADMIN_MACHINE",
                $"{computer.Name} là máy quản trị duy nhất. Hãy ghép thêm một máy quản trị trước khi chuyển nó thành máy khách.");
        }

        if (computer is null)
        {
            computer = new Computer
            {
                Name = computerName,
                DeviceType = deviceType,
                Status = ComputerStatuses.Available,
                ConnectionStatus = MachineConnectionStatuses.Unknown,
                KeyVersion = 1,
                UpdatedAtUtc = utcNow
            };
            db.Computers.Add(computer);
            await db.SaveChangesAsync(cancellationToken);
            MachineSyncOutboxRecorder.StageChange(db, computer, utcNow, "MachineRegisteredForEnrollment");
        }

        List<MachineEnrollmentToken> activeTokens = await db.MachineEnrollmentTokens
            .Where(row =>
                row.ComputerName == computer.Name &&
                row.ConsumedAtUtc == null &&
                row.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);
        foreach (MachineEnrollmentToken old in activeTokens)
        {
            old.RevokedAtUtc = utcNow;
        }

        string rawCode = MachineKeyProtector.GenerateEnrollmentCode();
        string normalizedCode = MachineKeyProtector.NormalizeEnrollmentCode(rawCode);
        string hashBase64 = _protector.HashEnrollmentCode(computer.Name, normalizedCode);
        DateTimeOffset expiresAt = now.AddMinutes(request.ValidityMinutes);

        var enrollment = new MachineEnrollmentToken
        {
            Id = Guid.NewGuid(),
            ComputerName = computer.Name,
            TokenHashBase64 = hashBase64,
            CreatedByAccountId = actor.Id,
            CreatedAtUtc = utcNow,
            ExpiresAtUtc = expiresAt.UtcDateTime,
            ComputerId = computer.Id,
            DeviceType = deviceType
        };
        db.MachineEnrollmentTokens.Add(enrollment);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return AdminResult<MachineEnrollmentIssuedDto>.Success(
            new MachineEnrollmentIssuedDto(
                enrollment.Id,
                computer.Id,
                computer.Name,
                rawCode,
                expiresAt,
                deviceType),
            deviceType == MachineDeviceTypes.Administration
                ? $"Đã cấp mã ghép một lần cho máy quản trị {computer.Name}."
                : $"Đã cấp mã ghép một lần cho máy khách {computer.Name}.");
    }

    public Task<SessionResult<MachineEnrollmentCompletedDto>> CompleteEnrollmentAsync(
        CompleteMachineEnrollmentRequest request,
        string? remoteIpAddress,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => CompleteEnrollmentCoreAsync(request, remoteIpAddress, cancellationToken),
            cancellationToken,
            retryDuplicateKey: true);

    private async Task<SessionResult<MachineEnrollmentCompletedDto>> CompleteEnrollmentCoreAsync(
        CompleteMachineEnrollmentRequest request,
        string? remoteIpAddress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string computerName = request.ComputerName?.Trim() ?? string.Empty;
        string normalizedCode = MachineKeyProtector.NormalizeEnrollmentCode(request.EnrollmentCode);
        string limitKey = $"{remoteIpAddress ?? "local"}|{computerName}";
        DateTimeOffset now = _clock.GetUtcNow();

        if (IsRateLimited(limitKey, now))
        {
            return SessionResult<MachineEnrollmentCompletedDto>.Failure(
                "ENROLLMENT_RATE_LIMITED",
                "Quá nhiều lần ghép máy thất bại. Vui lòng đợi và thử lại sau.");
        }

        if (computerName.Length is < 1 or > 50 ||
            computerName.Any(char.IsControl) ||
            normalizedCode.Length < 12)
        {
            RecordFailure(limitKey, now);
            return RejectedEnrollment();
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireEnrollmentLockAsync(db, computerName, cancellationToken);

        DateTime utcNow = _clock.GetUtcNow().UtcDateTime;
        List<MachineEnrollmentToken> candidates = await db.MachineEnrollmentTokens
            .Where(row =>
                row.ComputerName == computerName &&
                row.ConsumedAtUtc == null &&
                row.RevokedAtUtc == null &&
                row.ExpiresAtUtc > utcNow)
            .OrderByDescending(row => row.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        MachineEnrollmentToken? matched = null;
        foreach (MachineEnrollmentToken candidate in candidates)
        {
            string computedHash = _protector.HashEnrollmentCode(candidate.ComputerName, normalizedCode);
            if (MachineKeyProtector.FixedTimeHashEquals(candidate.TokenHashBase64, computedHash))
            {
                matched = candidate;
                break;
            }
        }

        if (matched is null)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            RecordFailure(limitKey, now);
            return RejectedEnrollment();
        }

        matched.ConsumedAtUtc = utcNow;
        foreach (MachineEnrollmentToken other in candidates)
        {
            if (other.Id != matched.Id)
            {
                other.RevokedAtUtc = utcNow;
            }
        }

        int existingComputerId = await db.Computers
            .Where(row => row.Name == matched.ComputerName)
            .Select(row => row.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (existingComputerId > 0)
        {
            await SqlConcurrency.LockComputerAsync(db, existingComputerId, cancellationToken);
        }

        Computer? computer = await db.Computers
            .SingleOrDefaultAsync(row => row.Name == matched.ComputerName, cancellationToken);

        byte[] rawKey = RandomNumberGenerator.GetBytes(32);
        string machineKeyBase64;
        try
        {
            machineKeyBase64 = Convert.ToBase64String(rawKey);
            string protectedKey = _protector.ProtectKey(matched.ComputerName, rawKey);

            if (computer is null)
            {
                computer = new Computer
                {
                    Name = matched.ComputerName,
                    Status = ComputerStatuses.Available,
                    ConnectionStatus = MachineConnectionStatuses.Unknown,
                    ProtectedKeyBase64 = protectedKey,
                    KeyVersion = 1,
                    KeyRevokedAtUtc = null,
                    UpdatedAtUtc = utcNow
                };
                db.Computers.Add(computer);
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                if (computer.Status is ComputerStatuses.Maintenance or ComputerStatuses.Incident)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return SessionResult<MachineEnrollmentCompletedDto>.Failure(
                        "ENROLLMENT_MACHINE_UNAVAILABLE",
                        "Máy trạm đang ở trạng thái bảo trì hoặc sự cố.");
                }

                computer.ProtectedKeyBase64 = protectedKey;
                computer.KeyRevokedAtUtc = null;
                computer.KeyVersion = Math.Max(1, computer.KeyVersion + 1);
                if (computer.Status == ComputerStatuses.Disconnected)
                {
                    computer.Status = ComputerStatuses.Available;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawKey);
        }

        string? validIp = NormalizeUnconflictedIp(remoteIpAddress);
        if (validIp is not null)
        {
            bool ipTaken = await db.Computers.AnyAsync(
                row => row.Id != computer.Id && row.IpAddress == validIp,
                cancellationToken);
            if (!ipTaken)
            {
                computer.IpAddress = validIp;
            }
        }

        matched.ComputerId = computer.Id;
        computer.DeviceType = matched.DeviceType ?? computer.DeviceType ?? MachineDeviceTypes.Client;
        MachineSyncOutboxRecorder.StageChange(db, computer, utcNow, "MachineEnrolled");

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _failures.TryRemove(limitKey, out _);

        return SessionResult<MachineEnrollmentCompletedDto>.Success(
            new MachineEnrollmentCompletedDto(
                computer.Id,
                computer.Name,
                machineKeyBase64,
                computer.KeyVersion,
                computer.DeviceType),
            $"Ghép nối máy {computer.Name} thành công.");
    }

    public Task<AdminResult<MachineKeyRevokedDto>> RevokeKeyAsync(
        AuthenticatedUser actor,
        RevokeMachineKeyRequest request,
        CancellationToken cancellationToken = default) =>
        SqlConcurrency.RetryAsync(
            () => RevokeKeyCoreAsync(actor, request, cancellationToken),
            cancellationToken);

    private async Task<AdminResult<MachineKeyRevokedDto>> RevokeKeyCoreAsync(
        AuthenticatedUser actor,
        RevokeMachineKeyRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AdministratorGuard.IsAdministrator(actor))
        {
            return AdminResult<MachineKeyRevokedDto>.Failure(
                "MACHINE_FORBIDDEN",
                "Chỉ quản trị viên được phép thu hồi khóa máy.");
        }

        string? reason = string.IsNullOrWhiteSpace(request.Reason)
            ? "Quản trị viên thu hồi khóa máy"
            : request.Reason.Trim();
        if (request.ComputerId <= 0 || reason.Length > 500)
        {
            return AdminResult<MachineKeyRevokedDto>.Failure(
                "MACHINE_INVALID_INPUT",
                "Mã máy hoặc lý do thu hồi khóa không hợp lệ.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        string? lockedName = await db.Computers
            .Where(row => row.Id == request.ComputerId)
            .Select(row => row.Name)
            .SingleOrDefaultAsync(cancellationToken);
        if (lockedName is not null)
        {
            await AcquireEnrollmentLockAsync(db, lockedName, cancellationToken);
            await SqlConcurrency.LockComputerAsync(db, request.ComputerId, cancellationToken);
        }

        Computer? computer = await db.Computers
            .Include(row => row.UsageSessions)
            .SingleOrDefaultAsync(row => row.Id == request.ComputerId, cancellationToken);
        if (computer is null)
        {
            return AdminResult<MachineKeyRevokedDto>.Failure(
                "MACHINE_NOT_FOUND",
                "Không tìm thấy máy trạm.");
        }

        bool hasActiveSession = computer.UsageSessions.Any(
            session => session.EndedAtUtc == null && session.Status != UsageSessionStatuses.Ended);
        if (hasActiveSession)
        {
            return AdminResult<MachineKeyRevokedDto>.Failure(
                "MACHINE_HAS_ACTIVE_SESSION",
                "Hãy kết thúc hoặc đăng xuất phiên đang hoạt động trên máy trước khi thu hồi khóa.");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTime utcNow = now.UtcDateTime;

        computer.ProtectedKeyBase64 = null;
        computer.KeyRevokedAtUtc = utcNow;
        computer.KeyVersion = Math.Max(1, computer.KeyVersion + 1);
        if (computer.Status == ComputerStatuses.Available)
        {
            string previousStatus = computer.Status;
            computer.Status = ComputerStatuses.Disconnected;
            db.MachineStatusHistories.Add(new MachineStatusHistory
            {
                ComputerId = computer.Id,
                AdministratorAccountId = actor.Id,
                PreviousStatus = previousStatus,
                NewStatus = ComputerStatuses.Disconnected,
                Reason = reason,
                ChangedAtUtc = utcNow
            });
        }

        List<MachineEnrollmentToken> pendingTokens = await db.MachineEnrollmentTokens
            .Where(row =>
                (row.ComputerId == computer.Id || row.ComputerName == computer.Name) &&
                row.ConsumedAtUtc == null &&
                row.RevokedAtUtc == null)
            .ToListAsync(cancellationToken);
        foreach (MachineEnrollmentToken pending in pendingTokens)
        {
            pending.RevokedAtUtc = utcNow;
        }

        MachineSyncOutboxRecorder.StageChange(
            db,
            computer,
            utcNow,
            eventType: "MachineKeyRevoked",
            connectionStatus: MachineConnectionStatuses.Disconnected);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return AdminResult<MachineKeyRevokedDto>.Success(
            new MachineKeyRevokedDto(
                computer.Id,
                computer.Name,
                computer.KeyVersion,
                now),
            $"Đã thu hồi khóa của máy {computer.Name}. Khóa cũ không thể xác thực lại.");
    }

    private static string? NormalizeUnconflictedIp(string? rawIp)
    {
        string trimmed = rawIp?.Trim() ?? string.Empty;
        return trimmed.Length is > 0 and <= 45 && IPAddress.TryParse(trimmed, out _)
            ? trimmed
            : null;
    }

    private bool IsRateLimited(string key, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(key, out FailureWindowState? state))
        {
            return false;
        }

        lock (state)
        {
            if (now - state.StartedAt >= FailureWindow)
            {
                state.Count = 0;
                state.StartedAt = now;
                return false;
            }

            return state.Count >= MaxFailedEnrollmentsPerWindow;
        }
    }

    private void RecordFailure(string key, DateTimeOffset now)
    {
        FailureWindowState state = _failures.GetOrAdd(
            key,
            _ => new FailureWindowState { StartedAt = now });
        lock (state)
        {
            if (now - state.StartedAt >= FailureWindow)
            {
                state.StartedAt = now;
                state.Count = 1;
            }
            else
            {
                state.Count++;
            }
        }
    }

    private static SessionResult<MachineEnrollmentCompletedDto> RejectedEnrollment() =>
        SessionResult<MachineEnrollmentCompletedDto>.Failure(
            "ENROLLMENT_INVALID_OR_EXPIRED",
            "Mã ghép nối không hợp lệ, đã hết hạn hoặc đã được sử dụng.");

    private static Task<int> AcquireEnrollmentLockAsync(
        NetCafeDbContext db,
        string computerName,
        CancellationToken cancellationToken)
    {
        string resource = LockPrefix + computerName.Trim().ToUpperInvariant();
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {resource},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 8000;
            IF @LockResult < 0
                THROW 51021, N'Cannot acquire machine enrollment lock.', 1;
            """, cancellationToken);
    }

    private sealed class FailureWindowState
    {
        public DateTimeOffset StartedAt { get; set; }
        public int Count { get; set; }
    }
}
