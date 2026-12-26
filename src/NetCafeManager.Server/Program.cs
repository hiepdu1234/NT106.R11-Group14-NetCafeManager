using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NetCafeManager.Infrastructure.Database;
using NetCafeManager.Infrastructure.Security;
using NetCafeManager.Server.Administration;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Authentication.Registration;
using NetCafeManager.Server.Authentication.TwoFactor;
using NetCafeManager.Server.Authorization;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Customers;
using NetCafeManager.Server.Inventory;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Server.Logging;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Monitoring;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Operations;
using NetCafeManager.Server.Sessions;
using NetCafeManager.Server.Statistics;
using NetCafeManager.Server.Sync;
using NetCafeManager.Server.Updates;
using NetCafeManager.Shared.Authentication;
using NetCafeManager.Shared.Networking;

namespace NetCafeManager.Server;

internal static class Program
{
    private const decimal FallbackDefaultHourlyRate = 10_000m;

    private static async Task Main(string[] args)
    {
        // The messages are Vietnamese; the code page of a Windows console cannot show them.
        Console.OutputEncoding = Encoding.UTF8;

        if (args is ["--backup-db", var backupPath])
        {
            string dbConn = RequireEnvironment("NETCAFE_DB_CONNECTION");
            var backupService = new SqlServerBackupRestoreService();
            DatabaseBackupRestoreResult result = await backupService.BackupAsync(dbConn, backupPath);
            Console.WriteLine(result.Message);
            return;
        }

        if (args is ["--restore-db", var restorePath])
        {
            string dbConn = RequireEnvironment("NETCAFE_DB_CONNECTION");
            var restoreService = new SqlServerBackupRestoreService();
            DatabaseBackupRestoreResult result = await restoreService.RestoreAsync(dbConn, restorePath);
            Console.WriteLine(result.Message);
            return;
        }

        if (args is ["--set-machine-type", var machineName, var machineType])
        {
            if (!MachineDeviceTypeService.IsKnown(machineType))
            {
                throw new ArgumentException("Machine type must be Client or Administration.");
            }

            bool found = await new MachineDeviceTypeService(RequireEnvironment("NETCAFE_DB_CONNECTION"))
                .SetByNameAsync(machineName, machineType);
            Console.WriteLine(found
                ? $"Đã ghi {machineName} là {machineType}. Hãy mở lại phần mềm trên máy đó."
                : $"Không tìm thấy máy {machineName}.");
            return;
        }

        if (args is ["--disable-two-factor", var username])
        {
            Console.WriteLine(await DisableTwoFactorAsync(
                RequireEnvironment("NETCAFE_DB_CONNECTION"),
                username));
            return;
        }

        if (args.Length > 0 && args is not ["--check-auth-config"])
        {
            throw new ArgumentException(
                "Supported options: --check-auth-config | --backup-db <file.bak> | --restore-db <file.bak> | " +
                "--set-machine-type <machine> <Client|Administration> | --disable-two-factor <username>.");
        }

        using ServerAuthenticationConfiguration authenticationConfiguration =
            ServerAuthenticationConfiguration.Load();
        SupabaseSyncOptions? supabaseOptions = SupabaseSyncOptions.LoadOptional();
        BackupOptions backupOptions = BackupOptions.FromEnvironment();
        AlertMailer? alertMailer = AlertMailer.FromEnvironment(authenticationConfiguration.Smtp);
        string? updateDirectory = EnvironmentSettings.FullPath("NETCAFE_UPDATE_DIRECTORY");

        if (args is ["--check-auth-config"])
        {
            Console.WriteLine("Authentication configuration is valid. No database or SMTP connection was attempted.");
            Console.WriteLine(authenticationConfiguration.RegistrationEnabled
                ? "Client registration is enabled with SQL Server persistence."
                : "Client registration is disabled.");
            Console.WriteLine(supabaseOptions is not null
                ? "Supabase Outbox sync is configured."
                : "Supabase Outbox sync is disabled (LAN-only mode).");
            return;
        }

        LogOptions logOptions = LogOptions.FromEnvironment();
        await using LogFile? logFile = logOptions.Directory is null ? null : new LogFile(logOptions);
        ServerLog.File = logFile;
        try
        {
            await RunServerAsync(
                authenticationConfiguration, supabaseOptions, backupOptions, alertMailer, updateDirectory, logFile);
            ServerLog.Info("STOPPED", "Server da dung.");
        }
        catch (Exception ex)
        {
            // The console window is often gone by the time somebody asks why.
            ServerLog.ToFile(LogLevel.Error, "SERVER_FAILED", "Server dung vi loi.", ex);
            throw;
        }
    }

    private static async Task RunServerAsync(
        ServerAuthenticationConfiguration authenticationConfiguration,
        SupabaseSyncOptions? supabaseOptions,
        BackupOptions backupOptions,
        AlertMailer? alertMailer,
        string? updateDirectory,
        LogFile? logFile)
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellationTokenSource.Cancel();
        };

        string connectionString = authenticationConfiguration.ConnectionString;
        var databaseInitializer = new SqlServerDatabaseInitializer();
        DatabaseInitializationResult databaseResult =
            await databaseInitializer.InitializeAsync(
                new DatabaseSetupOptions(connectionString),
                cancellationTokenSource.Token);
        if (!databaseResult.IsSuccess)
        {
            ServerLog.ToFile(
                LogLevel.Error,
                "DATABASE_FAILED",
                text: null,
                error: null,
                ("step", databaseResult.CurrentStep),
                ("code", databaseResult.ErrorCode));
            throw new InvalidOperationException(
                $"Database initialization failed at {databaseResult.CurrentStep} " +
                $"[{databaseResult.ErrorCode}]: {databaseResult.Message}");
        }

        ServerLog.Info(
            "DATABASE_READY",
            databaseResult.Message,
            ("migrations", databaseResult.AppliedMigrations.Count));

        decimal hourlyRate = ReadOptionalPositiveDecimal(
            "NETCAFE_HOURLY_RATE",
            FallbackDefaultHourlyRate);

        byte[] masterSecret = authenticationConfiguration.CopyOtpHashSecret();
        using var machineKeyProtector = CreateProtectorAndZeroBuffer(masterSecret);

        IRegistrationRepository? registrationRepository =
            authenticationConfiguration.RegistrationEnabled
                ? new SqlServerRegistrationRepository(connectionString)
                : null;
        ServerAuthenticationHost authenticationHost =
            ServerAuthenticationHost.CreateForSqlServer(
                authenticationConfiguration,
                registrationRepository);
        AuthenticationServices authentication = authenticationHost.Services;

        IMachineKeyProvider? legacyEnvironmentKeys = EnvironmentMachineKeyProvider.TryCreateOptional();
        var machineKeyProvider = new SqlServerMachineKeyProvider(
            connectionString,
            machineKeyProtector,
            legacyEnvironmentKeys);

        string? bootstrapCode = Environment.GetEnvironmentVariable("NETCAFE_BOOTSTRAP_SETUP_CODE")?.Trim();
        var probeSetup = new SystemSetupService(
            connectionString,
            machineKeyProtector,
            bootstrapCode,
            new Pbkdf2PasswordHasher(authenticationConfiguration.PasswordHashIterations));
        var currentSetupStatus = await probeSetup.GetStatusAsync(hourlyRate, cancellationTokenSource.Token);
        if (!currentSetupStatus.HasAdministrator && string.IsNullOrWhiteSpace(bootstrapCode))
        {
            bootstrapCode = MachineKeyProtector.GenerateEnrollmentCode();
            Console.WriteLine("================================================================");
            Console.WriteLine("HE THONG CHUA CO QUAN TRI VIEN DAU TIEN.");
            Console.WriteLine($"Ma thiet lap lan dau (dung 1 lan trong Setup Wizard): {bootstrapCode}");
            Console.WriteLine("================================================================");
        }

        var systemSetupService = new SystemSetupService(
            connectionString,
            machineKeyProtector,
            bootstrapCode,
            new Pbkdf2PasswordHasher(authenticationConfiguration.PasswordHashIterations));
        var machineEnrollments = new MachineEnrollmentService(
            connectionString,
            machineKeyProtector);
        var setupHandler = new SetupAndEnrollmentTcpHandler(
            systemSetupService,
            machineEnrollments,
            hourlyRate);

        using SupabasePostgrestMachineSyncClient? supabaseClient =
            supabaseOptions is null ? null : new SupabasePostgrestMachineSyncClient(supabaseOptions);
        var outboxSyncWorker = new SupabaseOutboxSyncWorker(
            connectionString,
            supabaseClient,
            supabaseOptions);

        var handshakes = new MachineHandshakeService(
            connectionString,
            machineKeyProvider);
        var heartbeats = new MachineHeartbeatService(connectionString);
        var usageSessions = new UsageSessionService(
            connectionString,
            hourlyRate);
        var remoteCommands = new RemoteCommandService(connectionString);

        int port = ReadPort();
        IPAddress listenAddress = ReadListenAddress();
        ConnectionLimits connectionLimits = ConnectionLimits.FromEnvironment();
        SslProtocols tlsProtocols = TlsPolicy.Parse(
            Environment.GetEnvironmentVariable("NETCAFE_TLS_PROFILE"));
        using X509Certificate2? serverCertificate = LoadServerCertificate();
        if (!IPAddress.IsLoopback(listenAddress) && serverCertificate is null)
        {
            throw new InvalidOperationException(
                "Khi mở Server ra LAN, phải cấu hình chứng thư TLS bằng " +
                "NETCAFE_TLS_CERTIFICATE_PATH.");
        }

        var processMonitoring = new ProcessMonitoringService(connectionString);
        var wakeOnLan = new WakeOnLanService(connectionString);
        var statistics = new UsageStatisticsService(connectionString);
        var hostLanInfo = new HostLanInfoService(
            connectionString,
            listenAddress,
            port,
            serverCertificate,
            hourlyRate);

        var connections = new MachineConnectionRegistry(TimeProvider.System);
        var access = new AccessRevoker(authentication.Sessions, usageSessions, connections);
        authentication.PasswordReset.PasswordChanged = accountId =>
            access.RevokeAsync(accountId, AccessRevocation.PasswordChanged);

        AuthTcpHandler authHandler = authenticationHost.LoginHandler;
        var sessionHandler = new SessionTcpHandler(
            usageSessions,
            authentication.Authentication);
        var machineHandler = new MachineTcpHandler(
            handshakes,
            heartbeats,
            sessionHandler,
            remoteCommands,
            processMonitoring: processMonitoring);
        PasswordResetTcpHandler passwordResetHandler = authenticationHost.PasswordResetHandler;
        var productPurchaseHandler = new ProductPurchaseTcpHandler(
            new ProductPurchaseService(connectionString),
            new ProductInventoryService(connectionString),
            authentication.Authentication);
        var adminOperationsHandler = new AdminOperationsTcpHandler(
            new CustomerManagementService(connectionString),
            new HourPackageService(connectionString),
            new TopUpService(connectionString),
            new ProductInventoryService(connectionString),
            new InvoiceService(connectionString),
            new BalanceRefundService(connectionString),
            authentication.Authentication,
            new MachineAdministrationService(connectionString),
            remoteCommands,
            new AdministrativeAuditService(connectionString),
            machineEnrollments,
            outboxSyncWorker.GetStatusSummaryAsync,
            processMonitoring,
            wakeOnLan,
            statistics,
            hostLanInfo,
            access,
            connections.ProgramVersionOf);

        var metrics = new ServerMetrics();
        var backups = new DatabaseBackupJob(connectionString, backupOptions);
        var health = new HealthMonitor(
            new HealthChecks(
                connectionString,
                backups,
                metrics,
                connections,
                serverCertificate?.NotAfter,
                new HealthLimits(),
                TimeProvider.System,
                logFile),
            backups,
            metrics,
            connections,
            alertMailer);
        backups.Finished = health.RefreshAsync;
        var updates = new ClientUpdateService(
            connectionString,
            new ClientReleaseStore(updateDirectory),
            connections);

        var server = new TcpServer(
            listenAddress,
            port,
            authHandler,
            machineHandler,
            sessionHandler,
            passwordResetHandler,
            productPurchaseHandler,
            adminOperationsHandler,
            serverCertificate,
            registrationHandler: authenticationHost.RegistrationHandler,
            setupHandler: setupHandler,
            authorizationGate: new AuthorizationGate(
                authentication.Authentication,
                new MachineDeviceTypeService(connectionString)),
            limits: connectionLimits,
            connections: connections,
            tlsProtocols: tlsProtocols,
            twoFactorHandler: authenticationHost.TwoFactorHandler,
            operationsHandler: new OperationsTcpHandler(
                health,
                backups,
                new AdministrativeAuditService(connectionString)),
            metrics: metrics,
            updateHandler: new UpdateTcpHandler(
                updates,
                new AdministrativeAuditService(connectionString)));

        ServerLog.Info(
            "STARTED",
            $"NetCafeManager TCP Server {ProtocolVersions.OfProgram(typeof(Program).Assembly)}, " +
            $"giao thức {ProtocolVersions.Minimum}-{ProtocolVersions.Current}",
            ("version", ProtocolVersions.OfProgram(typeof(Program).Assembly)),
            ("tls", serverCertificate is null ? "none" : TlsPolicy.Describe(tlsProtocols)),
            ("process", Environment.ProcessId));
        Console.WriteLine(serverCertificate is null
            ? "Chế độ loopback không TLS."
            : $"TLS đã bật cho kết nối TCP ({TlsPolicy.Describe(tlsProtocols)}).");
        Console.WriteLine(supabaseOptions is null
            ? "Đồng bộ Cloud: tắt (chỉ vận hành SQL Server LAN cục bộ)."
            : $"Đồng bộ Cloud: bật (Supabase {supabaseOptions.BaseUri}).");

        Console.WriteLine(backupOptions.Directory is null
            ? "Sao lưu tự động: tắt (chưa đặt NETCAFE_BACKUP_DIRECTORY)."
            : $"Sao lưu tự động: mỗi {backupOptions.Interval.TotalHours:0} giờ vào {backupOptions.Directory}, " +
              $"giữ {backupOptions.Keep.TotalDays:0} ngày.");
        Console.WriteLine(logFile is null
            ? "Log ra tệp: tắt (chưa đặt NETCAFE_LOG_DIRECTORY)."
            : $"Log ra tệp: {logFile.GetStatus().Directory}, giữ {logFile.GetStatus().KeepDays} ngày.");
        Console.WriteLine(updateDirectory is null
            ? "Cập nhật máy khách: tắt (chưa đặt NETCAFE_UPDATE_DIRECTORY)."
            : $"Cập nhật máy khách: lấy gói đã ký trong {updateDirectory}.");

        Task background = Task.WhenAll(
            outboxSyncWorker.RunAsync(cancellationTokenSource.Token),
            backups.RunAsync(cancellationTokenSource.Token),
            health.RunAsync(cancellationTokenSource.Token));
        try
        {
            await server.StartAsync(
                cancellationTokenSource.Token,
                async token =>
                {
                    int ended = await usageSessions.EndInterruptedAsync(token);
                    if (ended > 0)
                    {
                        ServerLog.Warning(
                            "SESSIONS_RECOVERED",
                            $"Đã đóng {ended} phiên còn treo từ lần chạy trước.",
                            ("count", ended));
                    }
                });
        }
        finally
        {
            cancellationTokenSource.Cancel();
            try
            {
                await background;
            }
            catch (Exception)
            {
                // Just cancelled. SQL Server may report a query that was cut off as an error of
                // its own, and that must not hide the reason why the server stops.
            }
        }
    }

    // For an administrator who lost both the phone and the recovery codes. Whoever can run
    // this has the database already.
    private static async Task<string> DisableTwoFactorAsync(string connectionString, string username)
    {
        UserAccount? account = await new SqlServerUserAccountRepository(connectionString)
            .FindByUsernameAsync(username);
        if (account is null)
        {
            return $"Không tìm thấy tài khoản {username}.";
        }

        // The protector is not used to delete; the real master secret is not needed here.
        var twoFactor = new TwoFactorService(connectionString, new TwoFactorProtector(new byte[32]));
        if (!await twoFactor.DisableAsync(account.Id))
        {
            return $"Tài khoản {account.Username} chưa bật xác thực hai lớp.";
        }

        await new AdministrativeAuditService(connectionString).TryRecordAsync(
            new AuthenticatedUser(account.Id, account.Username, account.Role, account.Balance),
            NetworkMessageTypes.AdminTwoFactorDisable,
            "Account",
            account.Username,
            succeeded: true,
            "Đã tắt xác thực hai lớp bằng lệnh trên máy chủ.");
        return $"Đã tắt xác thực hai lớp của {account.Username}. Hãy đăng nhập và bật lại.";
    }

    private static MachineKeyProtector CreateProtectorAndZeroBuffer(byte[] secretBuffer)
    {
        try
        {
            return new MachineKeyProtector(secretBuffer);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBuffer);
        }
    }

    private static decimal ReadOptionalPositiveDecimal(string variableName, decimal fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(variableName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!decimal.TryParse(
                raw,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out decimal value) || value <= 0)
        {
            throw new InvalidOperationException(
                $"{variableName} phải là số dương theo định dạng invariant.");
        }

        return value;
    }

    private static int ReadPort() =>
        Environment.GetEnvironmentVariable("NETCAFE_TCP_PORT") is null
            ? 5050
            : ReadInteger("NETCAFE_TCP_PORT", 1, 65535);

    private static IPAddress ReadListenAddress()
    {
        string raw = Environment.GetEnvironmentVariable(
            "NETCAFE_LISTEN_ADDRESS") ?? IPAddress.Loopback.ToString();
        return IPAddress.TryParse(raw, out IPAddress? address)
            ? address
            : throw new InvalidOperationException(
                "NETCAFE_LISTEN_ADDRESS phải là địa chỉ IP hợp lệ.");
    }

    private static X509Certificate2? LoadServerCertificate()
    {
        string? path = Environment.GetEnvironmentVariable(
            "NETCAFE_TLS_CERTIFICATE_PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                "Không tìm thấy tệp chứng thư TLS của Server.");
        }

        // The private key stays inside this process and cannot be exported from it.
        X509KeyStorageFlags storageFlags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;
#pragma warning disable SYSLIB0057
        var certificate = new X509Certificate2(
            path,
            Environment.GetEnvironmentVariable("NETCAFE_TLS_CERTIFICATE_PASSWORD"),
            storageFlags);
#pragma warning restore SYSLIB0057
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException(
                "Chứng thư TLS phải chứa private key.");
        }

        return certificate;
    }

    private static int ReadInteger(
        string variableName,
        int minimum,
        int maximum)
    {
        string raw = RequireEnvironment(variableName);
        if (!int.TryParse(raw, out int value) ||
            value < minimum ||
            value > maximum)
        {
            throw new InvalidOperationException(
                $"{variableName} phải nằm trong khoảng {minimum}-{maximum}.");
        }

        return value;
    }

    private static string RequireEnvironment(string variableName) =>
        Environment.GetEnvironmentVariable(variableName) is { } value &&
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException(
                $"Thiếu biến môi trường {variableName}.");
}
