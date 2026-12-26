using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.UpdatePackager;

/// <summary>Turns the published folder of the client into one signed package.</summary>
public static class ClientPackage
{
    private const string Program = "NetCafeManager.Client";

    // What a machine or this computer writes, never what a build produces.
    private static readonly string[] ForeignExtensions = [".ps1", ".pfx", ".log", ".dpapi", ".bak"];

    /// <param name="outputDirectory">Gets name.zip, name.json and the public key.</param>
    /// <exception cref="InvalidOperationException">Said in Vietnamese; nothing was written.</exception>
    public static (UpdateManifest Manifest, string ManifestFile) Create(
        ECDsa key,
        string clientDirectory,
        string outputDirectory,
        string? minimumVersion = null,
        string? notes = null,
        int confirmSeconds = UpdateManifest.DefaultConfirmSeconds)
    {
        clientDirectory = Path.GetFullPath(clientDirectory);
        string[] files =
        [
            .. Directory.EnumerateFiles(clientDirectory, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file) != UpdateSignature.PublicKeyFileName)
                .Order(StringComparer.Ordinal)
        ];
        string? foreign = files.FirstOrDefault(file =>
            Path.GetFileName(file) == "desktop-settings.json" ||
            ForeignExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase));
        if (foreign is not null)
        {
            throw new InvalidOperationException(
                $"Thư mục có tệp không thuộc bản dựng: {Path.GetRelativePath(clientDirectory, foreign)}. " +
                "Hãy dùng thư mục vừa publish.");
        }

        if (!File.Exists(Path.Combine(clientDirectory, Program + ".exe")) ||
            !File.Exists(Path.Combine(clientDirectory, Program + ".dll")))
        {
            throw new InvalidOperationException($"Không thấy {Program}.exe trong {clientDirectory}.");
        }

        string version = AssemblyName.GetAssemblyName(Path.Combine(clientDirectory, Program + ".dll"))
            .Version!.ToString(3);
        string name = Path.Combine(outputDirectory, $"{Program}-{version}");
        if (File.Exists(name + ".json") || File.Exists(name + ".zip"))
        {
            throw new InvalidOperationException(
                $"Đã có gói {version} trong {outputDirectory}. Mỗi bản phát hành cần một số phiên bản mới.");
        }

        string publicKey = SigningKey.PublicKeyOf(key);
        string publicKeyFile = Path.Combine(outputDirectory, UpdateSignature.PublicKeyFileName);
        if (File.Exists(publicKeyFile) && File.ReadAllText(publicKeyFile) != publicKey)
        {
            throw new InvalidOperationException(
                $"{publicKeyFile} thuộc về khóa ký khác. Máy khách đang tin khóa đó sẽ từ chối gói này.");
        }

        Directory.CreateDirectory(outputDirectory);
        string temporary = name + ".zip.tmp";
        try
        {
            long installed = publicKey.Length;
            using (ZipArchive zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (string file in files)
                {
                    installed += new FileInfo(file).Length;
                    zip.CreateEntryFromFile(
                        file,
                        Path.GetRelativePath(clientDirectory, file).Replace('\\', '/'),
                        CompressionLevel.Optimal);
                }

                using var writer = new StreamWriter(zip.CreateEntry(UpdateSignature.PublicKeyFileName).Open());
                writer.Write(publicKey);
            }

            string hash;
            using (FileStream package = File.OpenRead(temporary))
            {
                hash = Convert.ToHexString(SHA256.HashData(package));
            }

            var manifest = new UpdateManifest(
                UpdateManifest.ClientProduct,
                version,
                minimumVersion ?? UpdateVersions.FirstWithUpdates.ToString(),
                new FileInfo(temporary).Length,
                hash,
                installed,
                confirmSeconds,
                DateTimeOffset.UtcNow,
                string.IsNullOrWhiteSpace(notes) ? null : notes.Trim());
            if (!UpdateSignature.IsValid(manifest))
            {
                throw new InvalidOperationException(
                    $"Phiên bản phải từ {UpdateVersions.FirstWithUpdates} trở lên, bản tối thiểu không được " +
                    $"cao hơn phiên bản, ghi chú tối đa {UpdateManifest.MaxNotesLength} ký tự, " +
                    "thời gian chờ 30-900 giây.");
            }

            // The server looks for the .json, so that comes last.
            SignedManifest signed = UpdateSignature.Sign(manifest, key);
            File.WriteAllText(publicKeyFile, publicKey);
            File.Move(temporary, name + ".zip");
            File.WriteAllText(name + ".json", JsonSerializer.Serialize(signed, JsonSerializerOptions.Web));
            return (manifest, name + ".json");
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
