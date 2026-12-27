using System.Security.Cryptography;
using System.Text;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.UpdatePackager;

/// <summary>
/// The private key of the publisher. Whoever has it can put any program on every machine, so
/// it stays on one computer, readable only by the Windows account that made it, and outside
/// the source code and the folder of the server.
/// </summary>
public static class SigningKey
{
    public const string FileName = "signing-key.dpapi";
    private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("NetCafeManager update signing key");

    public static void Create(string directory)
    {
        string path = Path.Combine(directory, FileName);
        if (File.Exists(path))
        {
            // Machines that trust the old key would be left behind.
            throw new IOException($"Đã có khóa ký {path}. Khóa cũ được giữ nguyên.");
        }

        Directory.CreateDirectory(directory);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] clear = key.ExportPkcs8PrivateKey();
        try
        {
            byte[] secret = ProtectedData.Protect(clear, Purpose, DataProtectionScope.CurrentUser);
            using var file = new FileStream(path, FileMode.CreateNew);
            file.Write(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }

        File.WriteAllText(Path.Combine(directory, UpdateSignature.PublicKeyFileName), PublicKeyOf(key));
    }

    public static ECDsa Open(string directory)
    {
        byte[] clear = ProtectedData.Unprotect(
            File.ReadAllBytes(Path.Combine(directory, FileName)),
            Purpose,
            DataProtectionScope.CurrentUser);
        try
        {
            var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(clear, out _);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    public static string PublicKeyOf(ECDsa key) => key.ExportSubjectPublicKeyInfoPem() + "\n";
}
