using System.Collections.Concurrent;
using System.Net.Sockets;
using NetCafeManager.Server.Logging;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Networking;

/// <summary>One accepted socket, with enough activity data to tell a dead one from a live one.</summary>
internal sealed class MachineConnection
{
    // A live client polls for remote commands every 2 seconds.
    internal static readonly TimeSpan SilenceLimit = RemoteCommandPollDefaults.Interval * 4;

    private readonly TcpClient _client;
    private readonly TimeProvider _timeProvider;
    private readonly TaskCompletionSource _cleanedUp =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastActivity;
    private int _processing;
    private int _closing;

    internal MachineConnection(
        TcpClient client,
        TcpConnectionContext context,
        TimeProvider timeProvider)
    {
        _client = client;
        Context = context;
        _timeProvider = timeProvider;
        OpenedAt = timeProvider.GetTimestamp();
        _lastActivity = OpenedAt;
    }

    internal TcpConnectionContext Context { get; }

    internal long OpenedAt { get; }

    /// <summary>Completes after the session has ended and the machine state has been stored.</summary>
    internal Task CleanedUp => _cleanedUp.Task;

    internal bool IsClosing => Volatile.Read(ref _closing) == 1;

    internal bool IsSilent =>
        Volatile.Read(ref _processing) == 0 &&
        _timeProvider.GetElapsedTime(Interlocked.Read(ref _lastActivity)) >= SilenceLimit;

    /// <summary>True for a connection that has not proved its machine key in time.</summary>
    internal bool IsUnverifiedTooLong(ConnectionLimits limits) =>
        Context.VerifiedMachine is null &&
        Volatile.Read(ref _processing) == 0 &&
        (_timeProvider.GetElapsedTime(Interlocked.Read(ref _lastActivity)) >= limits.UnverifiedIdle ||
         _timeProvider.GetElapsedTime(OpenedAt) >= limits.UnverifiedTotal);

    internal void TlsCompleted() =>
        Interlocked.Exchange(ref _lastActivity, _timeProvider.GetTimestamp());

    internal void RequestReceived()
    {
        Volatile.Write(ref _processing, 1);
        Interlocked.Exchange(ref _lastActivity, _timeProvider.GetTimestamp());
    }

    internal void ResponseSent()
    {
        Interlocked.Exchange(ref _lastActivity, _timeProvider.GetTimestamp());
        Volatile.Write(ref _processing, 0);
    }

    internal void MarkClosing() => Volatile.Write(ref _closing, 1);

    internal void MarkCleanedUp() => _cleanedUp.TrySetResult();

    /// <summary>Breaks the pending read; the connection's own handler then does the clean-up.</summary>
    internal void Close()
    {
        Context.HeartbeatTimedOut = true;
        try
        {
            _client.Client?.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // Socket co the da dong dong thoi.
        }
        catch (ObjectDisposedException)
        {
            // Socket da duoc giai phong.
        }

        _client.Close();
    }
}

/// <summary>
/// Tracks the verified connections of each workstation. After a network drop the client is
/// back within seconds while the old socket stays open until its heartbeat times out, so two
/// connections exist for one machine. The dead one must not keep the customer locked out, and
/// its late clean-up must not mark the machine as disconnected.
/// </summary>
internal sealed class MachineConnectionRegistry(TimeProvider timeProvider)
{
    private static readonly TimeSpan CleanUpWait = TimeSpan.FromSeconds(5);

    private sealed class Slot
    {
        // Orders "store MatKetNoi" against "a new connection arrived".
        internal SemaphoreSlim Gate { get; } = new(1, 1);

        // Guarded by lock(Connections).
        internal List<MachineConnection> Connections { get; } = [];

        // Guarded by Gate.
        internal long? DisconnectStoredAt { get; set; }
    }

    private readonly ConcurrentDictionary<int, Slot> _slots = new();

    /// <summary>
    /// Adds a connection whose machine has just been verified and closes the dead ones of the
    /// same machine. Returns true when the stored machine state may be out of date.
    /// A second window that is still talking to the server is left alone: replacing it would
    /// make the two windows throw each other out forever.
    /// </summary>
    internal async Task<bool> RegisterAsync(
        MachineConnection connection,
        int computerId,
        CancellationToken cancellationToken)
    {
        Slot slot = _slots.GetOrAdd(computerId, static _ => new Slot());
        MachineConnection[] old;
        bool disconnectStored;
        await slot.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (slot.Connections)
            {
                old = slot.Connections
                    .Where(other => other.IsClosing || other.IsSilent)
                    .ToArray();
                slot.Connections.Add(connection);
            }

            disconnectStored = slot.DisconnectStoredAt >= connection.OpenedAt;
        }
        finally
        {
            slot.Gate.Release();
        }

        if (old.Length == 0)
        {
            return disconnectStored;
        }

        foreach (MachineConnection other in old)
        {
            other.Close();
        }

        ServerLog.Info(
            "CONNECTION_REPLACED",
            $"Replaced {old.Length} old connection(s) of the same machine.",
            ("count", old.Length));
        try
        {
            await Task.WhenAll(old.Select(other => other.CleanedUp))
                .WaitAsync(CleanUpWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            // The old handler finishes by itself; the client must still get its reply.
            ServerLog.Warning("OLD_CONNECTION_SLOW", "Old connection is still cleaning up.");
        }

        return true;
    }

    /// <summary>Leaves a revocation on every connection the account is logged in at.</summary>
    internal void RevokeAccess(Guid accountId, AccessRevocation revocation)
    {
        foreach (Slot slot in _slots.Values)
        {
            lock (slot.Connections)
            {
                foreach (MachineConnection connection in slot.Connections)
                {
                    if (connection.Context.User?.Id == accountId)
                    {
                        connection.Context.RevokeAccess(revocation);
                    }
                }
            }
        }
    }

    /// <summary>The program version told by the newest open connection of the machine.</summary>
    internal string? ProgramVersionOf(int computerId) => NewestOf(computerId)?.ProgramVersion;

    /// <summary>The newest open connection of the machine, or null when it is not connected.</summary>
    internal TcpConnectionContext? NewestOf(int computerId)
    {
        if (!_slots.TryGetValue(computerId, out Slot? slot))
        {
            return null;
        }

        lock (slot.Connections)
        {
            return slot.Connections
                .FindLast(connection => !connection.IsClosing)?
                .Context;
        }
    }

    /// <summary>Every machine with an open connection and the program version it told.</summary>
    internal IReadOnlyList<(string Name, string? Version)> ConnectedPrograms()
    {
        var machines = new List<(string, string?)>();
        foreach (Slot slot in _slots.Values)
        {
            lock (slot.Connections)
            {
                if (slot.Connections.FindLast(connection => !connection.IsClosing) is { } newest &&
                    newest.Context.VerifiedMachine is { } machine)
                {
                    machines.Add((machine.MachineName, newest.Context.ProgramVersion));
                }
            }
        }

        return machines;
    }

    /// <summary>True for a silent connection whose machine already talks over a newer one.</summary>
    internal bool IsReplaced(MachineConnection connection)
    {
        if (!connection.IsSilent ||
            connection.Context.VerifiedMachine is not { } machine ||
            !_slots.TryGetValue(machine.ComputerId, out Slot? slot))
        {
            return false;
        }

        lock (slot.Connections)
        {
            int index = slot.Connections.IndexOf(connection);
            return index >= 0 &&
                   slot.Connections.Skip(index + 1).Any(newer =>
                       !newer.IsClosing && !newer.IsSilent);
        }
    }

    /// <summary>Stores the disconnect only when this was the machine's last connection.</summary>
    internal async Task ReleaseAsync(
        MachineConnection connection,
        Func<Task> storeDisconnect,
        CancellationToken cancellationToken)
    {
        if (connection.Context.VerifiedMachine is not { } machine)
        {
            return;
        }

        Slot slot = _slots.GetOrAdd(machine.ComputerId, static _ => new Slot());
        await slot.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (slot.Connections)
            {
                slot.Connections.Remove(connection);
                if (slot.Connections.Count > 0)
                {
                    return;
                }
            }

            try
            {
                await storeDisconnect();
            }
            finally
            {
                slot.DisconnectStoredAt = timeProvider.GetTimestamp();
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }
}
