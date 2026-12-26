namespace NetCafeManager.Server.Sync;

/// <summary>
/// Optional server-side configuration for syncing workstation status from the
/// SQL Server Outbox to Supabase. Credentials are redacted from ToString().
/// </summary>
public sealed record SupabaseSyncOptions(
    Uri BaseUri,
    string ServiceKey,
    TimeSpan PollInterval,
    int BatchSize)
{
    public static SupabaseSyncOptions? LoadOptional(Func<string, string?>? readEnvironment = null)
    {
        Func<string, string?> read = readEnvironment ?? Environment.GetEnvironmentVariable;
        string? rawUrl = read("NETCAFE_SUPABASE_URL")?.Trim();
        string? rawKey = read("NETCAFE_SUPABASE_SERVICE_KEY")?.Trim();

        bool hasUrl = !string.IsNullOrWhiteSpace(rawUrl);
        bool hasKey = !string.IsNullOrWhiteSpace(rawKey);
        if (!hasUrl && !hasKey)
        {
            return null;
        }

        if (!hasUrl || !hasKey)
        {
            throw new InvalidOperationException(
                "Cần cấu hình đồng thời cả NETCAFE_SUPABASE_URL và NETCAFE_SUPABASE_SERVICE_KEY khi bật đồng bộ Supabase.");
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new InvalidOperationException(
                "NETCAFE_SUPABASE_URL phải là địa chỉ HTTPS hợp lệ (hoặc HTTP loopback khi kiểm thử cục bộ).");
        }

        if (rawKey!.Length < 16 || rawKey.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                "NETCAFE_SUPABASE_SERVICE_KEY không hợp lệ.");
        }

        int intervalSeconds = ReadBoundedInt(read, "NETCAFE_SUPABASE_SYNC_INTERVAL_SECONDS", 2, 300, 5);
        int batchSize = ReadBoundedInt(read, "NETCAFE_SUPABASE_BATCH_SIZE", 1, 200, 50);

        string normalizedBase = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/";
        return new SupabaseSyncOptions(
            new Uri(normalizedBase, UriKind.Absolute),
            rawKey,
            TimeSpan.FromSeconds(intervalSeconds),
            batchSize);
    }

    private static int ReadBoundedInt(
        Func<string, string?> read,
        string variableName,
        int min,
        int max,
        int fallback)
    {
        string? raw = read(variableName)?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, out int value) || value < min || value > max)
        {
            throw new InvalidOperationException(
                $"{variableName} phải nằm trong khoảng {min}..{max}.");
        }

        return value;
    }

    public override string ToString() =>
        $"SupabaseSyncOptions {{ BaseUri = {BaseUri}, PollInterval = {PollInterval}, BatchSize = {BatchSize}, ServiceKey = [REDACTED] }}";
}
