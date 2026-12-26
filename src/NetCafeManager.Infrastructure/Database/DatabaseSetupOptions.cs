namespace NetCafeManager.Infrastructure.Database;

public sealed record DatabaseSetupOptions(
    string ConnectionString,
    string? MigrationsDirectory = null,
    string? ApplicationVersion = null,
    IReadOnlyList<string>? RequiredTables = null);
