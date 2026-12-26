using System.Collections.Concurrent;
using System.Data;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NetCafeManager.Infrastructure.Persistence;
using NetCafeManager.Infrastructure.Persistence.Entities;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Sync;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Security;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Administration;

/// <summary>
/// Controlled one-time bootstrap service for creating the initial Administrator
/// account, system settings, and first administration workstation credential.
/// Once any Administrator exists or IsSystemConfigured is true, all bootstrap
/// attempts permanently fail closed.
/// </summary>
public sealed class SystemSetupService
{
    private const string LockResource = "NetCafeManager:SystemSetup:Bootstrap";
    private const int MaxBootstrapFailuresPerWindow = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);

    private readonly DbContextOptions<NetCafeDbContext> _options;
    private readonly IPasswordHasher _passwordHasher;
    private readonly MachineKeyProtector _keyProtector;
    private readonly TimeProvider _clock;
    private readonly byte[]? _bootstrapCodeDigest;
    private readonly ConcurrentDictionary<string, FailureBucket> _failures = new(StringComparer.Ordinal);

    public SystemSetupService(
        string connectionString,
        MachineKeyProtector keyProtector,
        string? bootstrapSetupCode,
        IPasswordHasher? passwordHasher = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _keyProtector = keyProtector ?? throw new ArgumentNullException(nameof(keyProtector));
        _passwordHasher = passwordHasher ?? new Pbkdf2PasswordHasher();
        _clock = timeProvider ?? TimeProvider.System;
        _options = new DbContextOptionsBuilder<NetCafeDbContext>()
            .UseSqlServer(connectionString)
            .Options;

        string trimmedCode = bootstrapSetupCode?.Trim() ?? string.Empty;
        if (trimmedCode.Length >= 8)
        {
            _bootstrapCodeDigest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmedCode));
        }
    }

    public async Task<SetupStatusResponse> GetStatusAsync(
        decimal fallbackHourlyRate = 10_000m,
        CancellationToken cancellationToken = default)
    {
        await using var db = new NetCafeDbContext(_options);
        bool hasAdmin = await db.Accounts
            .AsNoTracking()
            .AnyAsync(row => row.Role == nameof(UserRole.Administrator), cancellationToken);
        SystemSettings? settings = await db.SystemSettings
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.SettingsId == 1, cancellationToken);

        bool configured = hasAdmin || (settings?.IsSystemConfigured == true);
        decimal rate = settings is { DefaultHourlyRate: > 0m }
            ? settings.DefaultHourlyRate
            : fallbackHourlyRate;

        return new SetupStatusResponse(
            configured,
            hasAdmin,
            rate,
            _clock.GetUtcNow());
    }

    public async Task<AdminResult<InitializeFirstAdminResponse>> InitializeFirstAdminAsync(
        InitializeFirstAdminRequest request,
        string? remoteSourceKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string source = string.IsNullOrWhiteSpace(remoteSourceKey) ? "unknown" : remoteSourceKey.Trim();
        DateTimeOffset now = _clock.GetUtcNow();
        if (IsRateLimited(source, now))
        {
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_RATE_LIMITED",
                "Quá nhiều lần nhập sai mã thiết lập. Vui lòng chờ và thử lại sau.");
        }

        if (_bootstrapCodeDigest is null)
        {
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_CODE_NOT_ENABLED",
                "Server chưa bật mã thiết lập lần đầu (NETCAFE_BOOTSTRAP_SETUP_CODE).");
        }

        string username = request.Username?.Trim() ?? string.Empty;
        string email = request.Email?.Trim().ToLowerInvariant() ?? string.Empty;
        string fullName = request.FullName?.Trim() ?? string.Empty;
        string machineName = request.AdminMachineName?.Trim() ?? string.Empty;
        string suppliedCode = request.BootstrapCode?.Trim() ?? string.Empty;

        if (!ValidateInput(
                username,
                email,
                fullName,
                request.Password,
                request.ConfirmPassword,
                request.DefaultHourlyRate,
                machineName,
                out string? validationError))
        {
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_INVALID_INPUT",
                validationError!);
        }

        if (!VerifyBootstrapCode(suppliedCode))
        {
            RecordFailure(source, now);
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_INVALID_CODE",
                "Mã thiết lập lần đầu không hợp lệ.");
        }

        await using var db = new NetCafeDbContext(_options);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        await AcquireBootstrapLockAsync(db, cancellationToken);

        bool hasAdmin = await db.Accounts.AnyAsync(
            row => row.Role == nameof(UserRole.Administrator),
            cancellationToken);
        SystemSettings? settings = await db.SystemSettings
            .SingleOrDefaultAsync(row => row.SettingsId == 1, cancellationToken);
        if (hasAdmin || settings?.IsSystemConfigured == true)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_ALREADY_COMPLETED",
                "Hệ thống đã có quản trị viên đầu tiên; không thể khởi tạo lại.");
        }

        bool duplicateAccount = await db.Accounts.AnyAsync(
            row => row.Username == username || row.Email == email,
            cancellationToken);
        if (duplicateAccount)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return AdminResult<InitializeFirstAdminResponse>.Failure(
                "SETUP_DUPLICATE_ACCOUNT",
                "Tên đăng nhập hoặc email đã tồn tại.");
        }

        PasswordHash passwordHash = _passwordHasher.HashPassword(request.Password!);
        DateTime utcNow = _clock.GetUtcNow().UtcDateTime;

        var admin = new Account
        {
            Id = Guid.NewGuid(),
            Username = username,
            Email = email,
            FullName = fullName,
            PasswordAlgorithm = passwordHash.Algorithm,
            PasswordIterations = passwordHash.Iterations,
            PasswordSaltBase64 = passwordHash.SaltBase64,
            PasswordHashBase64 = passwordHash.HashBase64,
            Role = nameof(UserRole.Administrator),
            Balance = 0m,
            IsActive = true,
            EmailVerified = true,
            CreatedAtUtc = utcNow
        };
        db.Accounts.Add(admin);

        if (settings is null)
        {
            settings = new SystemSettings
            {
                SettingsId = 1,
                IsSystemConfigured = true,
                DefaultHourlyRate = decimal.Round(request.DefaultHourlyRate, 2),
                RegistrationOtpLifetimeSeconds = (int)Authentication.Registration.RegistrationService.OtpLifetime.TotalSeconds,
                HeartbeatIntervalSeconds = (int)HeartbeatDefaults.Interval.TotalSeconds,
                HeartbeatTimeoutSeconds = (int)HeartbeatDefaults.EffectiveTimeout.TotalSeconds,
                InitializedAtUtc = utcNow
            };
            db.SystemSettings.Add(settings);
        }
        else
        {
            settings.IsSystemConfigured = true;
            settings.DefaultHourlyRate = decimal.Round(request.DefaultHourlyRate, 2);
            settings.InitializedAtUtc = utcNow;
        }

        byte[] rawMachineKey = RandomNumberGenerator.GetBytes(32);
        string machineKeyBase64;
        Computer? computer;
        try
        {
            machineKeyBase64 = Convert.ToBase64String(rawMachineKey);
            string protectedKey = _keyProtector.ProtectKey(machineName, rawMachineKey);

            computer = await db.Computers
                .SingleOrDefaultAsync(row => row.Name == machineName, cancellationToken);
            if (computer is null)
            {
                computer = new Computer
                {
                    Name = machineName,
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
            CryptographicOperations.ZeroMemory(rawMachineKey);
        }

        computer.DeviceType = MachineDeviceTypes.Administration;
        MachineSyncOutboxRecorder.StageChange(
            db,
            computer,
            utcNow,
            eventType: "AdminWorkstationProvisioned");

        db.AdministrativeAudits.Add(new AdministrativeAudit
        {
            AdministratorAccountId = admin.Id,
            Action = NetworkMessageTypesForAudit.SetupFirstAdmin,
            TargetType = "System",
            TargetId = admin.Id.ToString("D"),
            Succeeded = true,
            Description = $"Initialized first Administrator and provisioned {computer.Name}.",
            CreatedAtUtc = utcNow,
            SourceMachine = computer.Name
        });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        _failures.TryRemove(source, out _);

        return AdminResult<InitializeFirstAdminResponse>.Success(
            new InitializeFirstAdminResponse(
                admin.Id,
                admin.Username,
                settings.DefaultHourlyRate,
                computer.Id,
                computer.Name,
                machineKeyBase64),
            "Khởi tạo quản trị viên đầu tiên và cấp khóa máy quản trị thành công.");
    }

    private bool VerifyBootstrapCode(string suppliedCode)
    {
        if (_bootstrapCodeDigest is null || string.IsNullOrWhiteSpace(suppliedCode))
        {
            return false;
        }

        byte[] suppliedBytes = Encoding.UTF8.GetBytes(suppliedCode);
        byte[] suppliedDigest = SHA256.HashData(suppliedBytes);
        try
        {
            return CryptographicOperations.FixedTimeEquals(_bootstrapCodeDigest, suppliedDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(suppliedBytes);
            CryptographicOperations.ZeroMemory(suppliedDigest);
        }
    }

    private static bool ValidateInput(
        string username,
        string email,
        string fullName,
        string? password,
        string? confirmPassword,
        decimal hourlyRate,
        string machineName,
        out string? error)
    {
        if (username.Length is < 3 or > 50 ||
            username.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            error = "Tên đăng nhập Admin phải từ 3–50 ký tự và không chứa khoảng trắng.";
            return false;
        }

        if (fullName.Length is < 1 or > 100 || fullName.Any(char.IsControl))
        {
            error = "Họ tên phải từ 1–100 ký tự.";
            return false;
        }

        if (email.Length is < 3 or > 255 ||
            email.Any(char.IsControl) ||
            !MailAddress.TryCreate(email, out MailAddress? parsed) ||
            !string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase))
        {
            error = "Email quản trị viên không đúng định dạng.";
            return false;
        }

        if (password is null ||
            password.Length is < 8 or > 64 ||
            string.IsNullOrWhiteSpace(password))
        {
            error = "Mật khẩu quản trị viên phải từ 8–64 ký tự.";
            return false;
        }

        if (!string.Equals(password, confirmPassword, StringComparison.Ordinal))
        {
            error = "Mật khẩu xác nhận không khớp.";
            return false;
        }

        if (hourlyRate is <= 0m or > 10_000_000m)
        {
            error = "Đơn giá giờ mặc định phải lớn hơn 0 và không vượt quá 10.000.000.";
            return false;
        }

        if (machineName.Length is < 1 or > 50 || machineName.Any(char.IsControl))
        {
            error = "Tên máy quản trị phải từ 1–50 ký tự.";
            return false;
        }

        error = null;
        return true;
    }

    private bool IsRateLimited(string source, DateTimeOffset now)
    {
        if (!_failures.TryGetValue(source, out FailureBucket? bucket))
        {
            return false;
        }

        lock (bucket)
        {
            if (now - bucket.WindowStartedAt >= FailureWindow)
            {
                bucket.Count = 0;
                bucket.WindowStartedAt = now;
                return false;
            }

            return bucket.Count >= MaxBootstrapFailuresPerWindow;
        }
    }

    private void RecordFailure(string source, DateTimeOffset now)
    {
        if (_failures.Count > 2048)
        {
            foreach ((string key, FailureBucket existing) in _failures)
            {
                if (now - existing.WindowStartedAt >= FailureWindow)
                {
                    _failures.TryRemove(key, out _);
                }
            }
        }

        FailureBucket bucket = _failures.GetOrAdd(
            source,
            _ => new FailureBucket { WindowStartedAt = now });
        lock (bucket)
        {
            if (now - bucket.WindowStartedAt >= FailureWindow)
            {
                bucket.WindowStartedAt = now;
                bucket.Count = 1;
            }
            else
            {
                bucket.Count++;
            }
        }
    }

    private static Task<int> AcquireBootstrapLockAsync(
        NetCafeDbContext db,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = {LockResource},
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 10000;
            IF @LockResult < 0
                THROW 51020, N'Cannot acquire system bootstrap lock.', 1;
            """, cancellationToken);

    private static class NetworkMessageTypesForAudit
    {
        public const string SetupFirstAdmin = "SETUP_INITIALIZE_FIRST_ADMIN";
    }

    private sealed class FailureBucket
    {
        public DateTimeOffset WindowStartedAt { get; set; }
        public int Count { get; set; }
    }
}
