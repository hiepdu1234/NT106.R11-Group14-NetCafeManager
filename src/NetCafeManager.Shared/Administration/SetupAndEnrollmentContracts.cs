namespace NetCafeManager.Shared.Administration;

public static class MachineConnectionStatuses
{
    public const string Unknown = "ChuaXacDinh";
    public const string Normal = "BinhThuong";
    public const string AwaitingHeartbeat = "ChoHeartbeat";
    public const string Disconnected = "MatKetNoi";
}

public sealed record SetupStatusRequest;

public sealed record SetupStatusResponse(
    bool IsSystemConfigured,
    bool HasAdministrator,
    decimal DefaultHourlyRate,
    DateTimeOffset ServerTimeUtc);

public sealed record InitializeFirstAdminRequest(
    string BootstrapCode,
    string Username,
    string Email,
    string FullName,
    string Password,
    string ConfirmPassword,
    decimal DefaultHourlyRate,
    string AdminMachineName)
{
    public override string ToString() =>
        $"InitializeFirstAdminRequest {{ Username = {Username}, AdminMachineName = {AdminMachineName}, Credentials = [REDACTED] }}";
}

public sealed record InitializeFirstAdminResponse(
    Guid AdministratorId,
    string Username,
    decimal DefaultHourlyRate,
    int AdminComputerId,
    string AdminMachineName,
    string AdminMachineKeyBase64)
{
    public override string ToString() =>
        $"InitializeFirstAdminResponse {{ AdministratorId = {AdministratorId}, Username = {Username}, AdminComputerId = {AdminComputerId}, AdminMachineName = {AdminMachineName}, Key = [REDACTED] }}";
}

/// <param name="DeviceType">Null keeps the type of an existing machine; a new one is Client.</param>
public sealed record CreateMachineEnrollmentRequest(
    string ComputerName,
    int ValidityMinutes = 15,
    string? DeviceType = null);

public sealed record MachineEnrollmentIssuedDto(
    Guid EnrollmentId,
    int ComputerId,
    string ComputerName,
    string EnrollmentCode,
    DateTimeOffset ExpiresAtUtc,
    string? DeviceType = null)
{
    public override string ToString() =>
        $"MachineEnrollmentIssuedDto {{ EnrollmentId = {EnrollmentId}, ComputerId = {ComputerId}, ComputerName = {ComputerName}, ExpiresAtUtc = {ExpiresAtUtc:O}, Code = [REDACTED] }}";
}

public sealed record CompleteMachineEnrollmentRequest(
    string ComputerName,
    string EnrollmentCode)
{
    public override string ToString() =>
        $"CompleteMachineEnrollmentRequest {{ ComputerName = {ComputerName}, Code = [REDACTED] }}";
}

public sealed record MachineEnrollmentCompletedDto(
    int ComputerId,
    string ComputerName,
    string MachineKeyBase64,
    int KeyVersion,
    string? DeviceType = null)
{
    public override string ToString() =>
        $"MachineEnrollmentCompletedDto {{ ComputerId = {ComputerId}, ComputerName = {ComputerName}, KeyVersion = {KeyVersion}, Key = [REDACTED] }}";
}

public sealed record RevokeMachineKeyRequest(
    int ComputerId,
    string? Reason);

public sealed record MachineKeyRevokedDto(
    int ComputerId,
    string ComputerName,
    int NewKeyVersion,
    DateTimeOffset RevokedAtUtc);

public sealed record CloudSyncStatusRequest;

public sealed record CloudSyncStatusSummary(
    bool IsConfigured,
    bool IsOnline,
    int PendingOutboxCount,
    int FailedOutboxCount,
    DateTimeOffset? LastSyncedAtUtc,
    string StatusMessage);
