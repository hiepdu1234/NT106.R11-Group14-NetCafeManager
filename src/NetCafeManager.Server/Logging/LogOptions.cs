namespace NetCafeManager.Server.Logging;

/// <summary>The log goes to files too when a directory is configured.</summary>
internal sealed record LogOptions
{
    internal string? Directory { get; init; }

    internal int KeepDays { get; init; } = 30;

    /// <summary>Then the same day goes on in another file.</summary>
    internal long MaximumFileBytes { get; init; } = 20L << 20;

    /// <summary>All files together. The oldest go first, so a flood of errors cannot fill the disk.</summary>
    internal long MaximumTotalBytes { get; init; } = 500L << 20;

    /// <summary>
    /// More than the busiest café needs. Beyond it only errors are written, so that a program
    /// that sends nonsense without end cannot push the old lines out.
    /// </summary>
    internal int MaximumLinesPerMinute { get; init; } = 6_000;

    /// <summary>How long to wait after the disk refused to write.</summary>
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Lines that may wait in memory meanwhile.</summary>
    internal int QueueLength { get; init; } = 10_000;

    internal static LogOptions FromEnvironment() => new()
    {
        Directory = EnvironmentSettings.FullPath("NETCAFE_LOG_DIRECTORY"),
        KeepDays = EnvironmentSettings.WholeNumber("NETCAFE_LOG_KEEP_DAYS", new LogOptions().KeepDays, 1, 3650)
    };
}
