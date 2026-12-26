namespace NetCafeManager.Server.Operations;

/// <summary>Automatic backups are on when a directory is configured.</summary>
internal sealed record BackupOptions
{
    /// <summary>Written by SQL Server, so its service account needs access too.</summary>
    internal string? Directory { get; init; }

    internal TimeSpan Interval { get; init; } = TimeSpan.FromHours(24);

    internal TimeSpan Keep { get; init; } = TimeSpan.FromDays(14);

    internal static BackupOptions FromEnvironment()
    {
        var defaults = new BackupOptions();
        return new BackupOptions
        {
            Directory = EnvironmentSettings.FullPath("NETCAFE_BACKUP_DIRECTORY"),
            Interval = TimeSpan.FromHours(EnvironmentSettings.WholeNumber(
                "NETCAFE_BACKUP_INTERVAL_HOURS", (int)defaults.Interval.TotalHours, 1, 168)),
            Keep = TimeSpan.FromDays(EnvironmentSettings.WholeNumber(
                "NETCAFE_BACKUP_KEEP_DAYS", (int)defaults.Keep.TotalDays, 1, 3650))
        };
    }
}
