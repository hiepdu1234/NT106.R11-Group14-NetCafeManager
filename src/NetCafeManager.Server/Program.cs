using NetCafeManager.Infrastructure.Database;
using System.Globalization;
using System.Net;
using NetCafeManager.Server.Authentication;
using NetCafeManager.Server.Machines;
using NetCafeManager.Server.Networking;
using NetCafeManager.Server.Sessions;
using NetCafeManager.Server.Inventory;
using NetCafeManager.Server.Billing;
using NetCafeManager.Server.Customers;
using NetCafeManager.Server.Invoices;
using NetCafeManager.Server.Administration;
using System.Security.Cryptography.X509Certificates;

namespace NetCafeManager.Server;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args.Length > 0 && args is not ["--check-auth-config"])
            throw new ArgumentException("Supported option: --check-auth-config.");
        using ServerAuthenticationConfiguration authenticationConfiguration =
            ServerAuthenticationConfiguration.Load();
        if (args is ["--check-auth-config"])
        {
            Console.WriteLine("Authentication configuration is valid. No database or SMTP connection was attempted.");
            Console.WriteLine(authenticationConfiguration.RegistrationEnabled
                ? "Registration requested; a production SQL repository must be wired before startup."
                : "Client registration is disabled.");
            return;
        }

        using var cancellationTokenSource =
            new CancellationTokenSource();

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
            throw new InvalidOperationException(
                $"Database initialization failed at {databaseResult.CurrentStep} " +
                $"[{databaseResult.ErrorCode}]: {databaseResult.Message}");
        }
        Console.WriteLine(databaseResult.Message);

        decimal hourlyRate = ReadPositiveDecimal(
            "NETCAFE_HOURLY_RATE");

        // Quan supplies IRegistrationRepository here when the SQL adapter
        // is ready. Registration requested without that adapter fails closed.
        ServerAuthenticationHost authenticationHost =
            ServerAuthenticationHost.CreateForSqlServer(authenticationConfiguration);
        AuthenticationServices authentication = authenticationHost.Services;
        var handshakes = new MachineHandshakeService(
            connectionString,
            EnvironmentMachineKeyProvider.Create());
        var heartbeats = new MachineHeartbeatService(connectionString);
        var usageSessions = new UsageSessionService(
            connectionString,
            hourlyRate);
        var remoteCommands = new RemoteCommandService(connectionString);

        AuthTcpHandler authHandler = authenticationHost.LoginHandler;
        var sessionHandler = new SessionTcpHandler(
            usageSessions,
            authentication.Authentication);
        var machineHandler = new MachineTcpHandler(
            handshakes,
            heartbeats,
            sessionHandler,
            remoteCommands);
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
            new AdministrativeAuditService(connectionString));

        int port = ReadPort();
        IPAddress listenAddress = ReadListenAddress();
        using X509Certificate2? serverCertificate = LoadServerCertificate();
        if (!IPAddress.IsLoopback(listenAddress) && serverCertificate is null)
        {
            throw new InvalidOperationException(
                "Khi mở Server ra LAN, phải cấu hình chứng thư TLS bằng " +
                "NETCAFE_TLS_CERTIFICATE_PATH.");
        }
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
            registrationHandler: authenticationHost.RegistrationHandler);

        Console.WriteLine(
            "NetCafeManager TCP Authentication Server");
        Console.WriteLine(serverCertificate is null
            ? "Chế độ demo loopback không TLS."
            : "TLS đã bật cho kết nối TCP.");
        await server.StartAsync(cancellationTokenSource.Token);
    }

    private static decimal ReadPositiveDecimal(string variableName)
    {
        string raw = RequireEnvironment(variableName);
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

#pragma warning disable SYSLIB0057
        var certificate = new X509Certificate2(
            path,
            Environment.GetEnvironmentVariable("NETCAFE_TLS_CERTIFICATE_PASSWORD"),
            X509KeyStorageFlags.EphemeralKeySet |
            X509KeyStorageFlags.Exportable);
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
