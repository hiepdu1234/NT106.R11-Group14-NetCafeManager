using NetCafeManager.Shared.Administration;
using NetCafeManager.Shared.Sessions;

namespace NetCafeManager.Server.Machines;

public interface IRemoteCommandDispatcher
{
    Task<PendingRemoteCommand?> TakePendingAsync(
        VerifiedMachine machine, CancellationToken cancellationToken = default);
    Task<SessionResult<RemoteCommandPollResponse>> PollAsync(
        VerifiedMachine machine, CancellationToken cancellationToken = default);
    Task<SessionResult<RemoteCommandSummary>> CompleteAsync(
        VerifiedMachine machine, RemoteCommandResultRequest request,
        CancellationToken cancellationToken = default);
}
