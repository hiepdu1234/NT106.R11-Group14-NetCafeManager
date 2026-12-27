using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Server.Updates;

internal sealed record ClientRelease(UpdateManifest Manifest, SignedManifest Signed, string PackagePath);

/// <summary>
/// Client packages in a folder of the server: name.json with the signed manifest and name.zip.
/// They are put there by someone with access to this computer, never over the network. The
/// check here is a service to the administrator; each machine checks again with its own key.
/// </summary>
internal sealed class ClientReleaseStore(string? directory)
{
    private const int MaxManifestFileBytes = 64 * 1024;
    private const int MaxListed = 50;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Hashing 30 MB for every question would be wasted: a file with the same size and time is the same.
    private readonly ConcurrentDictionary<string, (long Bytes, DateTime ChangedAt, string Sha256)> _hashes =
        new(StringComparer.OrdinalIgnoreCase);

    internal string? Directory { get; } = directory;

    internal async Task<IReadOnlyList<UpdatePackageSummary>> ListAsync(CancellationToken cancellationToken)
    {
        var packages = new List<UpdatePackageSummary>();
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in ManifestFiles())
        {
            try
            {
                UpdateManifest manifest = (await OpenAsync(file, cancellationToken)).Manifest;
                packages.Add(new UpdatePackageSummary(
                    Path.GetFileName(file),
                    manifest.Version,
                    manifest.MinimumVersion,
                    manifest.PackageBytes,
                    manifest.CreatedAt,
                    manifest.Notes,
                    versions.Add(manifest.Version) ? null : "Trùng phiên bản với một gói khác."));
            }
            catch (UpdateRejectedException ex)
            {
                packages.Add(new UpdatePackageSummary(Path.GetFileName(file), null, null, 0, null, null, ex.Message));
            }
        }

        return [.. packages.OrderByDescending(package => UpdateVersions.TryParse(package.Version))];
    }

    /// <param name="sha256">The exact package an administrator chose, or null for whatever is there.</param>
    internal async Task<ClientRelease?> FindAsync(
        string version,
        string? sha256,
        CancellationToken cancellationToken)
    {
        foreach (string file in ManifestFiles())
        {
            try
            {
                ClientRelease release = await OpenAsync(file, cancellationToken);
                if (release.Manifest.Version == version &&
                    (sha256 is null || release.Manifest.PackageSha256 == sha256))
                {
                    return release;
                }
            }
            catch (UpdateRejectedException)
            {
                // Listed with its reason; here it is just not a package.
            }
        }

        return null;
    }

    private string[] ManifestFiles()
    {
        try
        {
            return Directory is null
                ? []
                : [.. System.IO.Directory.EnumerateFiles(Directory, "*.json").Order(StringComparer.OrdinalIgnoreCase).Take(MaxListed)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<ClientRelease> OpenAsync(string manifestFile, CancellationToken cancellationToken)
    {
        try
        {
            using ECDsa key = UpdateSignature.ReadPublicKey(Directory!);
            if (new FileInfo(manifestFile).Length > MaxManifestFileBytes)
            {
                throw new UpdateRejectedException(UpdateErrors.BadManifest);
            }

            SignedManifest? signed = JsonSerializer.Deserialize<SignedManifest>(
                await File.ReadAllBytesAsync(manifestFile, cancellationToken),
                JsonOptions);
            UpdateManifest manifest = UpdateSignature.Open(signed, key);
            string package = Path.ChangeExtension(manifestFile, ".zip");
            if (!File.Exists(package))
            {
                throw new UpdateRejectedException(UpdateErrors.PackageMissing);
            }

            return new FileInfo(package).Length == manifest.PackageBytes &&
                   await HashAsync(package, cancellationToken) == manifest.PackageSha256
                ? new ClientRelease(manifest, signed!, package)
                : throw new UpdateRejectedException(UpdateErrors.BadHash);
        }
        catch (JsonException)
        {
            throw new UpdateRejectedException(UpdateErrors.BadManifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Just being copied, or removed since the folder was listed.
            throw new UpdateRejectedException(UpdateErrors.PackageMissing);
        }
    }

    private async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        DateTime changedAt = File.GetLastWriteTimeUtc(path);
        if (_hashes.TryGetValue(path, out var known) && known.Bytes == file.Length && known.ChangedAt == changedAt)
        {
            return known.Sha256;
        }

        string hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
        _hashes[path] = (file.Length, changedAt, hash);
        return hash;
    }
}
