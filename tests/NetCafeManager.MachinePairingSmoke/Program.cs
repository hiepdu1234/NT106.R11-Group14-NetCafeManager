using System.Diagnostics;
using System.Text;
using NetCafeManager.Client;
using NetCafeManager.Client.Networking;
using NetCafeManager.Client.Pages;
using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Sessions;

// A machine without a key gets one by typing the one-time code on the set-up page: nobody types or
// copies the Base64 key. Drives the real window against a pretend server; no database, no network.
internal static class Program
{
    private const string Code = "ABCD-EFGH-JKLM-NPQR";
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "NetCafeManager-PairingSmoke-" + Guid.NewGuid().ToString("N"));
    private static readonly List<CompleteMachineEnrollmentRequest> Codes = [];
    private static readonly MockScenario Scenario = new("normal");
    private static Pairing _mode;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Environment.SetEnvironmentVariable("NETCAFE_CLIENT_CONFIG_DIR", Folder);
        Directory.CreateDirectory(Folder);
        ApplicationConfiguration.Initialize();
        int exitCode = 1;
        try
        {
            var context = new ApplicationContext();
            var start = new System.Windows.Forms.Timer { Interval = 1 };
            start.Tick += async (_, _) =>
            {
                start.Stop();
                try
                {
                    await RunAsync();
                    exitCode = 0;
                    Console.WriteLine("Machine pairing smoke passed.");
                }
                catch (Exception ex) { Console.WriteLine(ex); }
                context.ExitThread();
            };
            start.Start();
            Application.Run(context);
        }
        finally { Directory.Delete(Folder, recursive: true); }
        return exitCode;
    }

    private static async Task RunAsync()
    {
        string settings = Path.Combine(Folder, "desktop-settings.json");
        MainForm window = await OpenAsync();
        MachineSetupControl page = window.MachinePage;
        Check(page.Visible && !page.HasKey && page.KeyStateLabel.Text.Contains("chưa có"), "a machine without a key opens on the set-up page");
        Check(page.PairButton.Visible && !page.MachineKeyInput.Visible && !page.HandshakeButton.Visible, "the page asks for the code, not for the Base64 key");
        Check(ReferenceEquals(window.AcceptButton, page.PairButton), "Enter pairs the machine");

        page.MachineNameInput.Text = "MAY-07";
        page.PairButton.PerformClick();
        Check(Codes.Count == 0 && Status(window).Contains("Vui lòng nhập mã ghép"), "nothing is sent without a code");

        _mode = Pairing.Unreachable;
        page.EnrollmentCodeInput.Text = Code;
        await PairAsync(page);
        Check(Codes.Count == 0 && Status(window).Contains("không trả lời") && page.EnrollmentCodeInput.Text == Code, "server out of reach: told so, the code stays for another try");

        _mode = Pairing.RejectCode;
        await PairAsync(page);
        Check(Codes.Count == 1 && Status(window).Contains("không hợp lệ") && !page.HasKey && !File.Exists(settings), "refused code: no key, nothing saved");

        page.ManualKeyInput.Checked = true;
        Check(page.MachineKeyInput.Visible && page.HandshakeButton.Visible, "typing a key by hand is still possible");
        page.ManualKeyInput.Checked = false;
        Check(!page.MachineKeyInput.Visible && !page.HandshakeButton.Visible, "and can be hidden again");

        // The code is spent as soon as the server hands out the key, so the key must survive this.
        _mode = Pairing.BreakAfterKey;
        page.EnrollmentCodeInput.Text = Code.ToLowerInvariant();
        await PairAsync(page);
        Check(Codes[^1] is { ComputerName: "MAY-07", EnrollmentCode: Code }, "the code and the machine name reach the server");
        string saved = File.Exists(settings) ? File.ReadAllText(settings) : "";
        Check(page.HasKey && page.EnrollmentCodeInput.Text.Length == 0 && DesktopSettings.Load().TryUnprotectMachineKey() == Scenario.KeyBase64, "connection lost right after pairing: the key is kept, the code is cleared");
        Check(saved.Contains("MAY-07") && !saved.Contains(Scenario.KeyBase64) && !saved.Contains(Code), "the file holds neither the readable key nor the code");
        Check(page.PairButton.Text.StartsWith("Tạo khóa mới") && page.HandshakeButton.Visible, "a machine with a key offers to check it, or to replace it");
        await CloseAsync(window);

        _mode = Pairing.Accept;
        window = await OpenAsync();
        Check(await UntilAsync(() => window.LoginPage.Visible), "next start: straight to the login page with the kept key");
        Check(Codes.Count == 2, "without another code");
        await CloseAsync(window);

        File.Delete(settings);
        window = await OpenAsync();
        window.MachinePage.MachineNameInput.Text = "MAY-08";
        window.MachinePage.EnrollmentCodeInput.Text = Code;
        window.MachinePage.PairButton.PerformClick();
        Check(await UntilAsync(() => window.LoginPage.Visible), "one click: key made, saved, machine verified, login page open");
        Check(DesktopSettings.Load() is { MachineName: "MAY-08" } done && Convert.FromBase64String(done.TryUnprotectMachineKey()!).Length == 32, "the saved key is 32 bytes");
        await CloseAsync(window);
    }

    private static async Task<MainForm> OpenAsync()
    {
        var window = new MainForm(() => new PairingGateway(Scenario, () => _mode, Codes))
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-5000, 0),
            ShowInTaskbar = false
        };
        window.Show();
        await UntilAsync(() => window.LoginPage.Visible || window.MachinePage.PairButton is { Visible: true, Enabled: true });
        return window;
    }

    private static async Task PairAsync(MachineSetupControl page)
    {
        page.PairButton.PerformClick();
        if (!await UntilAsync(() => page.PairButton.Enabled)) throw new TimeoutException("Pairing did not finish.");
    }

    private static async Task CloseAsync(MainForm window)
    {
        window.Close();
        await UntilAsync(() => window.IsDisposed);
    }

    private static string Status(MainForm window) =>
        (typeof(MainForm).GetField("_status", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window) as Control)!.Text;

    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(20)) return false;
            await Task.Delay(30);
        }
        return true;
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("FAIL " + name);
        Console.WriteLine("PASS " + name);
    }
}
