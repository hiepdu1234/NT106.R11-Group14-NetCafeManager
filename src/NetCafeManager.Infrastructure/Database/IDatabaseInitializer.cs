namespace NetCafeManager.Infrastructure.Database;

public interface IDatabaseInitializer
{
    Task<DatabaseInitializationResult> InitializeAsync(
        DatabaseSetupOptions options,
        CancellationToken cancellationToken);
}
