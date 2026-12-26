namespace NetCafeManager.Shared.Updates;

/// <summary>State of one machine in one rollout, as stored in the database.</summary>
public static class UpdateStates
{
    public const string Waiting = "ChoNhan";
    public const string Downloading = "DangTai";
    public const string Ready = "SanSang";
    public const string Installing = "DangCai";
    public const string Succeeded = "ThanhCong";
    public const string Failed = "ThatBai";
    public const string RolledBack = "DaQuayLai";
    public const string Cancelled = "DaHuy";

    public static bool IsOpen(string? state) => state is Waiting or Downloading or Ready or Installing;
}

// ---- machine and server

public sealed record UpdateCheckRequest;

/// <param name="WaitSeconds">Not to be installed before. Counted by the clock of the server.</param>
public sealed record UpdateOffer(long RolloutId, SignedManifest Package, int WaitSeconds);

public sealed record UpdateCheckResponse(UpdateOffer? Offer);

public sealed record UpdateDownloadRequest(long RolloutId, long Offset);

/// <param name="RetryAfterSeconds">
/// Above zero when there is no data because enough other machines are downloading.
/// </param>
public sealed record UpdateChunk(byte[] Data, int RetryAfterSeconds = 0)
{
    public const int MaxBytes = 256 * 1024;
}

public sealed record UpdateReport(long RolloutId, string? State, int Percent = 0, string? ErrorCode = null);

// ---- administrator and server

/// <param name="Problem">Why this package cannot be sent out, or null when it can.</param>
public sealed record UpdatePackageSummary(
    string FileName,
    string? Version,
    string? MinimumVersion,
    long Bytes,
    DateTimeOffset? CreatedAt,
    string? Notes,
    string? Problem);

/// <param name="Version">Of the running program, or of the last one seen when the machine is off.</param>
/// <param name="CanUpdate">False for a program from before updates existed.</param>
/// <param name="RolloutId">The newest rollout for the machine; the fields after it belong to it.</param>
public sealed record MachineUpdateSummary(
    int ComputerId,
    string MachineName,
    string? DeviceType,
    string? Version,
    bool IsConnected,
    bool CanUpdate,
    long? RolloutId = null,
    string? TargetVersion = null,
    string? State = null,
    int Percent = 0,
    string? ErrorCode = null,
    DateTimeOffset? NotBefore = null,
    DateTimeOffset? ChangedAt = null,
    string? RequestedBy = null);

/// <param name="Directory">Null when the server has no folder for packages.</param>
public sealed record UpdateOverview(
    string? Directory,
    IReadOnlyList<UpdatePackageSummary> Packages,
    IReadOnlyList<MachineUpdateSummary> Machines);

public sealed record StartUpdateRequest(
    string? Version,
    IReadOnlyList<int>? ComputerIds,
    DateTimeOffset? NotBefore = null);

public sealed record CancelUpdateRequest(IReadOnlyList<int>? ComputerIds);
