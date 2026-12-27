using NetCafeManager.Client.Networking;
using NetCafeManager.Client.Updates;

namespace NetCafeManager.Client;

internal static class Program
{
    // Ngay sau khi bật máy, mở chương trình lần đầu có thể mất gần nửa phút.
    private static readonly TimeSpan StartLimit = TimeSpan.FromMinutes(2);

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string? mode = Environment.GetEnvironmentVariable("NETCAFE_GATEWAY");
        if (string.IsNullOrWhiteSpace(mode) || mode.Equals("tcp", StringComparison.OrdinalIgnoreCase))
        {
            Action? shown = StartedProgram.FindSignal(args, StartedProgram.WhenShown);
            Action? online = StartedProgram.FindSignal(args, StartedProgram.WhenOnline);
            if (shown is null && online is null && HandOverToInstalledVersion())
            {
                return;
            }

            var window = new MainForm();
            window.NotifyWhenOnline(online);
            if (shown is not null)
            {
                window.Shown += (_, _) => shown();
            }

            Application.Run(window);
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

    // Lối tắt luôn mở bản cài tay. Nếu máy đã nhận bản cập nhật thì bản này mở nó rồi thoát;
    // bản đó không mở được thì chạy tiếp bản cài tay để máy vẫn dùng được.
    private static bool HandOverToInstalledVersion()
    {
        using UpdateFolder folder = UpdateFolder.ForThisProgram();
        if (folder.FindProgramToStart() is not { } program)
        {
            return false;
        }

        using StartedProgram? started = StartedProgram.TryStart(program, StartedProgram.WhenShown);
        if (started is null)
        {
            return false;
        }

        if (started.WaitAsync(StartLimit).GetAwaiter().GetResult() is null)
        {
            return true;
        }

        started.Stop();
        return false;
    }
}
