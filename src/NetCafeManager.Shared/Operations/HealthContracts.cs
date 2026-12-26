namespace NetCafeManager.Shared.Operations;

public static class HealthLevels
{
    public const string Good = "GOOD";
    public const string Warning = "WARNING";
    public const string Critical = "CRITICAL";

    /// <summary>The worst of the levels; an unknown one counts as a warning.</summary>
    public static string Worst(IEnumerable<string> levels) =>
        levels.Aggregate(Good, (worst, level) => Rank(level) > Rank(worst) ? level : worst);

    private static int Rank(string level) => level switch { Good => 0, Critical => 2, _ => 1 };
}

/// <param name="Key">Stays the same when the text changes.</param>
public sealed record HealthItem(string Key, string Name, string Level, string Message);

/// <summary>An item changed its level at that moment.</summary>
public sealed record HealthAlert(DateTimeOffset At, string Name, string Level, string Message);

/// <param name="Requests">In the last minutes, like the two times.</param>
public sealed record ServerActivity(
    string ProgramVersion,
    DateTimeOffset StartedAt,
    int Connections,
    int ConnectedMachines,
    int Requests,
    double AverageMilliseconds,
    double SlowestMilliseconds,
    int WindowMinutes);

public sealed record BackupFile(string Name, DateTimeOffset CreatedAt, long Bytes);

/// <param name="RestoreTested">The file was restored into a temporary database and checked.</param>
public sealed record BackupAttempt(
    DateTimeOffset FinishedAt,
    bool Succeeded,
    bool RestoreTested,
    string Message);

/// <param name="Files">Newest first.</param>
public sealed record BackupStatus(
    bool IsEnabled,
    string? Directory,
    int IntervalHours,
    int KeepDays,
    bool IsRunning,
    DateTimeOffset? NextAt,
    BackupAttempt? LastAttempt,
    IReadOnlyList<BackupFile> Files);

/// <param name="Alerts">Newest first, since the server started.</param>
public sealed record HealthReport(
    DateTimeOffset CheckedAt,
    string Level,
    IReadOnlyList<HealthItem> Items,
    IReadOnlyList<HealthAlert> Alerts,
    ServerActivity Activity,
    BackupStatus Backup);
