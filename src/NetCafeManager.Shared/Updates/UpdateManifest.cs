using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NetCafeManager.Shared.Updates;

/// <summary>What the publisher signs. It names one exact package and nothing else.</summary>
/// <param name="MinimumVersion">
/// The oldest version a client may go back to after this one, so that a signed package with a
/// known hole cannot be sent to it again.
/// </param>
/// <param name="InstalledBytes">Size of the unpacked files.</param>
/// <param name="ConfirmSeconds">
/// How long the new program has to reach the server before the old one takes its place again.
/// </param>
public sealed record UpdateManifest(
    string Product,
    string Version,
    string MinimumVersion,
    long PackageBytes,
    string PackageSha256,
    long InstalledBytes,
    int ConfirmSeconds,
    DateTimeOffset CreatedAt,
    string? Notes)
{
    public const string ClientProduct = "NetCafeManager.Client";
    public const long MaxPackageBytes = 500L * 1024 * 1024;
    public const long MaxInstalledBytes = 2048L * 1024 * 1024;
    public const int DefaultConfirmSeconds = 180;
    public const int MaxNotesLength = 200;
}

/// <summary>
/// The signed text itself in Base64 and its signature. The text is kept as it was signed:
/// writing the same JSON again could give other bytes.
/// </summary>
public sealed record SignedManifest(string Manifest, string Signature);

public static partial class UpdateVersions
{
    /// <summary>The first client that can install a package. Older ones are replaced by hand.</summary>
    public static readonly Version FirstWithUpdates = new(1, 4, 0);

    /// <summary>Three numbers and nothing else, because the text becomes the name of a folder.</summary>
    public static Version? TryParse(string? text) =>
        text is not null && Pattern().IsMatch(text)
            ? System.Version.Parse(text)
            : null;

    [GeneratedRegex(@"^(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>ECDSA P-256 with SHA-256. Clients keep the public key; the server only passes packages on.</summary>
public static class UpdateSignature
{
    /// <summary>Lies next to the client program and in the folder of the packages.</summary>
    public const string PublicKeyFileName = "update-signing-key.pub";

    private const int MaxManifestLength = 16 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Signed together with the text, so that a signature made for something else never fits.
    private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("NetCafeManager client update 1\n");

    public static SignedManifest Sign(UpdateManifest manifest, ECDsa privateKey)
    {
        byte[] text = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        byte[] signedText = [.. Purpose, .. text];
        return new SignedManifest(
            Convert.ToBase64String(text),
            Convert.ToBase64String(privateKey.SignData(signedText, HashAlgorithmName.SHA256)));
    }

    /// <summary>Nothing of the manifest is read before its signature has been checked.</summary>
    /// <exception cref="UpdateRejectedException"/>
    public static UpdateManifest Open(SignedManifest? signed, ECDsa publicKey)
    {
        byte[] text = Decode(signed?.Manifest);
        byte[] signature = Decode(signed?.Signature);
        byte[] signedText = [.. Purpose, .. text];
        if (!publicKey.VerifyData(signedText, signature, HashAlgorithmName.SHA256))
        {
            throw new UpdateRejectedException(UpdateErrors.BadSignature);
        }

        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(text, JsonOptions);
        }
        catch (JsonException)
        {
            manifest = null;
        }

        return manifest is not null && IsValid(manifest)
            ? manifest
            : throw new UpdateRejectedException(UpdateErrors.BadManifest);
    }

    /// <exception cref="UpdateRejectedException">There is no usable key.</exception>
    public static ECDsa ReadPublicKey(string directory)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(Path.Combine(directory, PublicKeyFileName)));
            if (key.KeySize == 256)
            {
                return key;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       ArgumentException or CryptographicException)
        {
            // Said below.
        }

        key.Dispose();
        throw new UpdateRejectedException(UpdateErrors.NoPublicKey);
    }

    public static bool IsValid(UpdateManifest manifest) =>
        manifest.Product == UpdateManifest.ClientProduct &&
        UpdateVersions.TryParse(manifest.Version) is { } version &&
        UpdateVersions.TryParse(manifest.MinimumVersion) is { } minimum &&
        minimum >= UpdateVersions.FirstWithUpdates && minimum <= version &&
        manifest.PackageBytes is > 0 and <= UpdateManifest.MaxPackageBytes &&
        manifest.InstalledBytes is > 0 and <= UpdateManifest.MaxInstalledBytes &&
        manifest.PackageSha256 is { Length: 64 } hash && hash.All(char.IsAsciiHexDigitUpper) &&
        manifest.ConfirmSeconds is >= 30 and <= 900 &&
        (manifest.Notes?.Length ?? 0) <= UpdateManifest.MaxNotesLength;

    private static byte[] Decode(string? base64)
    {
        try
        {
            return base64 is { Length: > 0 and <= MaxManifestLength }
                ? Convert.FromBase64String(base64)
                : throw new UpdateRejectedException(UpdateErrors.BadSignature);
        }
        catch (FormatException)
        {
            throw new UpdateRejectedException(UpdateErrors.BadSignature);
        }
    }
}

/// <summary>A package that must not be installed, or could not be.</summary>
public sealed class UpdateRejectedException(string code) : Exception(UpdateErrors.Describe(code))
{
    public string Code { get; } = code;
}

/// <summary>Machines report only the code; the text is made where it is shown.</summary>
public static class UpdateErrors
{
    public const string NoPublicKey = "UPDATE_NO_PUBLIC_KEY";
    public const string BadSignature = "UPDATE_BAD_SIGNATURE";
    public const string BadManifest = "UPDATE_BAD_MANIFEST";
    public const string BadHash = "UPDATE_BAD_HASH";
    public const string BadPackage = "UPDATE_BAD_PACKAGE";
    public const string BelowMinimum = "UPDATE_BELOW_MINIMUM";
    public const string PackageMissing = "UPDATE_PACKAGE_MISSING";
    public const string DiskFull = "UPDATE_DISK_FULL";
    public const string CannotWrite = "UPDATE_CANNOT_WRITE";
    public const string NotStarted = "UPDATE_NOT_STARTED";
    public const string NoHeartbeat = "UPDATE_NO_HEARTBEAT";
    public const string Interrupted = "UPDATE_INTERRUPTED";

    public static string Describe(string? code) => code switch
    {
        NoPublicKey => "Thiếu hoặc hỏng tệp khóa công khai " + UpdateSignature.PublicKeyFileName + ".",
        BadSignature => "Chữ ký số của gói không đúng.",
        BadManifest => "Bản kê của gói không hợp lệ.",
        BadHash => "Nội dung gói không khớp mã băm đã ký.",
        BadPackage => "Gói thiếu tệp hoặc không đúng phiên bản đã ghi.",
        BelowMinimum => "Bản này thấp hơn phiên bản tối thiểu mà máy còn được phép dùng.",
        PackageMissing => "Server không còn gói này, hoặc gói đã bị thay đổi.",
        DiskFull => "Ổ đĩa của máy không đủ chỗ.",
        CannotWrite => "Máy không ghi được vào thư mục cập nhật.",
        NotStarted => "Bản mới không khởi động được.",
        NoHeartbeat => "Bản mới không gửi được heartbeat tới Server đúng hạn.",
        Interrupted => "Máy tắt hoặc phần mềm bị đóng giữa lúc cài.",
        null => string.Empty,
        _ => string.Create(CultureInfo.InvariantCulture, $"Lỗi không rõ ({code}).")
    };
}
