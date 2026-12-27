using System.ComponentModel;
using System.Diagnostics;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Updates;

/// <summary>
/// Another version of this program, started by this one, and the signal it gives once it has
/// come far enough. Only this very process is ever stopped here.
/// </summary>
internal sealed class StartedProgram : IDisposable
{
    /// <summary>The signal means: the window is on the screen.</summary>
    internal const string WhenShown = "--signal-when-shown";

    /// <summary>The signal means: the server knows the machine and has answered a heartbeat.</summary>
    internal const string WhenOnline = "--signal-when-online";

    private const string NamePrefix = @"Local\NetCafeManager-Started-";
    private readonly Process _process;
    private readonly EventWaitHandle _signal;

    private StartedProgram(Process process, EventWaitHandle signal)
    {
        _process = process;
        _signal = signal;
    }

    /// <summary>Null when Windows cannot start it at all.</summary>
    internal static StartedProgram? TryStart(string program, string when)
    {
        string name = NamePrefix + Guid.NewGuid().ToString("N");
        var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        try
        {
            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(program)
            };
            // A damaged version must end, not show a window with an error and wait for a click.
            start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
            start.ArgumentList.Add(when);
            start.ArgumentList.Add(name);
            if (Process.Start(start) is { } process)
            {
                return new StartedProgram(process, signal);
            }
        }
        catch (Win32Exception)
        {
            // Missing, damaged, or not for this computer.
        }

        signal.Dispose();
        return null;
    }

    /// <summary>What the started program calls; null when it was started by a person.</summary>
    internal static Action? FindSignal(string[] arguments, string when)
    {
        if (arguments is not [var asked, var name] || asked != when ||
            !name.StartsWith(NamePrefix, StringComparison.Ordinal) ||
            !EventWaitHandle.TryOpenExisting(name, out EventWaitHandle? signal))
        {
            return null;
        }

        return () =>
        {
            using (signal)
            {
                signal.Set();
            }
        };
    }

    /// <summary>Null when the signal came, otherwise why it did not.</summary>
    internal async Task<string?> WaitAsync(TimeSpan limit, CancellationToken cancellationToken = default)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (_signal.WaitOne(0))
            {
                return null;
            }

            if (_process.HasExited)
            {
                return UpdateErrors.NotStarted;
            }

            if (Stopwatch.GetElapsedTime(started) >= limit)
            {
                return UpdateErrors.NoHeartbeat;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    internal void Stop()
    {
        try
        {
            _process.Kill();
            _process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Gone by itself.
        }
    }

    public void Dispose()
    {
        _signal.Dispose();
        _process.Dispose();
    }
}
