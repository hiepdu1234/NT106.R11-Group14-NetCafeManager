using NetCafeManager.Client.Networking;

namespace NetCafeManager.Client;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        string? mode = Environment.GetEnvironmentVariable("NETCAFE_GATEWAY");
        if (string.IsNullOrWhiteSpace(mode) || mode.Equals("tcp", StringComparison.OrdinalIgnoreCase))
        {
            Application.Run(new MainForm());
            return;
        }
#if DEBUG
        if (mode.Equals("mock", StringComparison.OrdinalIgnoreCase))
        {
            string name = (Environment.GetEnvironmentVariable("NETCAFE_MOCK_SCENARIO") ?? "normal").Trim().ToLowerInvariant();
            if (!MockScenario.IsKnown(name))
            {
                MessageBox.Show("Kịch bản Mock không hợp lệ. Chọn normal, reject, inventory, timeout, lost hoặc tls.");
                return;
            }
            var scenario = new MockScenario(name);
            Application.Run(new MainForm(() => new MockServerGateway(scenario), scenario));
            return;
        }
#endif
        MessageBox.Show("NETCAFE_GATEWAY không hợp lệ hoặc Mock không được phép trong bản Release. Ứng dụng không khởi động.");
    }
}
