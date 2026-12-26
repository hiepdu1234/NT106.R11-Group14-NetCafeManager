using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.UpdatePackager;

internal static class Program
{
    private const string Usage =
        "Cách dùng:\n" +
        "  new-key <thư mục khóa>\n" +
        "  pack <thư mục khóa> <thư mục Client đã publish> <thư mục Updates>\n" +
        "       [--minimum x.y.z] [--notes \"ghi chú\"] [--confirm số giây]";

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            switch (args)
            {
                case ["new-key", var directory]:
                    SigningKey.Create(directory);
                    Console.WriteLine($"Đã tạo khóa ký trong {Path.GetFullPath(directory)}.");
                    Console.WriteLine($"Không chép {SigningKey.FileName} đi đâu; chỉ {UpdateSignature.PublicKeyFileName} đi cùng máy khách.");
                    return 0;
                case ["pack", var keys, var client, var output, .. var options]
                    when ReadOptions(options) is { } read:
                    using (ECDsa key = SigningKey.Open(keys))
                    {
                        (UpdateManifest manifest, string file) = ClientPackage.Create(
                            key,
                            client,
                            output,
                            read.GetValueOrDefault("--minimum"),
                            read.GetValueOrDefault("--notes"),
                            read.TryGetValue("--confirm", out string? seconds)
                                ? int.Parse(seconds, NumberStyles.None, CultureInfo.InvariantCulture)
                                : UpdateManifest.DefaultConfirmSeconds);
                        Console.WriteLine(
                            $"Đã đóng gói và ký bản {manifest.Version} ({manifest.PackageBytes / 1048576.0:0.0} MB), " +
                            $"bản tối thiểu {manifest.MinimumVersion}: {file}");
                    }

                    return 0;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (CryptographicException)
        {
            Console.Error.WriteLine(
                $"Không mở được {SigningKey.FileName}: khóa chỉ dùng được bằng tài khoản Windows đã tạo ra nó.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       InvalidOperationException or FormatException or OverflowException)
        {
            Console.Error.WriteLine(ex.Message);
        }

        return 1;
    }

    private static Dictionary<string, string>? ReadOptions(string[] options)
    {
        var read = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < options.Length; index += 2)
        {
            if (options[index] is not ("--minimum" or "--notes" or "--confirm") ||
                index + 1 == options.Length ||
                !read.TryAdd(options[index], options[index + 1]))
            {
                return null;
            }
        }

        return read;
    }
}
