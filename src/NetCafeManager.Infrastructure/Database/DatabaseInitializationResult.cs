namespace NetCafeManager.Infrastructure.Database;

public sealed record DatabaseInitializationResult(
    bool IsSuccess,
    string CurrentStep,
    IReadOnlyList<string> AppliedMigrations,
    string? ErrorCode,
    string Message);
