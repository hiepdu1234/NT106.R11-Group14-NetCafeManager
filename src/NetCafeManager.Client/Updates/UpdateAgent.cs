using System.Security.Cryptography;
using NetCafeManager.Client.Networking;
using NetCafeManager.Shared.Networking;
using NetCafeManager.Shared.Sessions;
using NetCafeManager.Shared.Updates;

namespace NetCafeManager.Client.Updates;

/// <summary>A checked version on this machine that may replace the running one now.</summary>
internal sealed record PreparedUpdate(UpdateOffer Offer, UpdateManifest Manifest, string Program);

/// <summary>
/// Asks the server for an update, fetches and checks it, and waits until nobody uses the
/// machine. The server is not trusted with the content: the signature is checked here with the
/// key that came with the running program.
/// </summary>
/// <param name="isIdle">True while a restart would disturb nobody.</param>
internal sealed class UpdateAgent(
    IServerGateway server,
    UpdateFolder folder,
    string publicKeyDirectory,
    Func<bool> isIdle)
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);


    // Another window of this machine, or the old program that is closing.
    private static readonly TimeSpan FolderInUse = TimeSpan.FromSeconds(2);

    // The server refused; it may be an older one that knows nothing of updates.
    private static readonly TimeSpan Refused = TimeSpan.FromMinutes(5);

    // Leaves room on the network and in the queue of requests for the customers.
    private static readonly TimeSpan BetweenPieces = TimeSpan.FromMilliseconds(50);

    private long? _readyReported;

    /// <summary>Someone may just be sitting down: look twice before closing the window.</summary>
    internal TimeSpan QuietTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Returns when a version should be started now. Ends only so, or with the connection.</summary>
    internal async Task<PreparedUpdate> WaitForUpdateAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan pause;
            try
            {
                (PreparedUpdate? update, pause) = await CheckAsync(cancellationToken);
                if (update is not null)
                {
                    return update;
                }
            }
            catch (TimeoutException) when (server.State == ConnectionState.Connected)
            {
                pause = CheckInterval;
            }
            catch (InvalidOperationException)
            {
                pause = Refused;
            }

            await Task.Delay(pause, cancellationToken);
        }
    }

    internal async Task<(PreparedUpdate? Update, TimeSpan Pause)> CheckAsync(CancellationToken cancellationToken)
    {
        UpdateRejectedException? noFolder = null;
        try
        {
            if (!folder.TryOpen())
            {
                return (null, FolderInUse);
            }
        }
        catch (UpdateRejectedException ex)
        {
            noFolder = ex;
        }

        SessionResult<UpdateCheckResponse> answer = await SendAsync<UpdateCheckResponse>(
            NetworkMessageTypes.MachineUpdateCheck, new UpdateCheckRequest(), cancellationToken);
        if (answer.Value?.Offer is not { } offer)
        {
            folder.DiscardDownloads();
            return (null, CheckInterval);
        }

        if (folder.Memory.Outcome is { } known && known.RolloutId == offer.RolloutId)
        {
            // Done before, but the server has not heard of it.
            await ReportAsync(offer, known.State, 0, cancellationToken, known.ErrorCode);
            return (null, CheckInterval);
        }

        try
        {
            return noFolder is null
                ? await PrepareAsync(offer, cancellationToken)
                : throw noFolder;
        }
        catch (UpdateRejectedException ex)
        {
            await FinishAsync(offer, UpdateStates.Failed, ex.Code, cancellationToken);
            return (null, CheckInterval);
        }
    }

    private async Task<(PreparedUpdate? Update, TimeSpan Pause)> PrepareAsync(
        UpdateOffer offer,
        CancellationToken cancellationToken)
    {
        UpdateManifest manifest;
        using (ECDsa key = UpdateSignature.ReadPublicKey(publicKeyDirectory))
        {
            manifest = UpdateSignature.Open(offer.Package, key);
        }

        Version version = UpdateVersions.TryParse(manifest.Version)!;
        if (version == folder.Running)
        {
            await FinishAsync(offer, UpdateStates.Succeeded, null, cancellationToken);
            return (null, CheckInterval);
        }

        if (version < folder.Minimum)
        {
            throw new UpdateRejectedException(UpdateErrors.BelowMinimum);
        }

        var target = new InstalledVersion(manifest.Version, manifest.PackageSha256);
        if (folder.FindInstalled(target) is null)
        {
            if (!await DownloadAsync(offer, manifest, cancellationToken))
            {
                return (null, CheckInterval);
            }

            await Task.Run(() => folder.Unpack(manifest, cancellationToken), cancellationToken);
        }

        string program = folder.FindInstalled(target) ??
            throw new UpdateRejectedException(UpdateErrors.CannotWrite);
        if (_readyReported != offer.RolloutId)
        {
            if (!await ReportAsync(offer, UpdateStates.Ready, 100, cancellationToken))
            {
                return (null, CheckInterval);
            }

            _readyReported = offer.RolloutId;
        }

        if (offer.WaitSeconds > 0)
        {
            return (null, TimeSpan.FromSeconds(Math.Min(offer.WaitSeconds, CheckInterval.TotalSeconds)));
        }

        if (!isIdle())
        {
            return (null, QuietTime);
        }

        await Task.Delay(QuietTime, cancellationToken);
        if (!isIdle() || !await ReportAsync(offer, UpdateStates.Installing, 100, cancellationToken))
        {
            return (null, QuietTime);
        }

        // Said again if somebody was faster, because the machine is not installing then.
        _readyReported = null;
        return isIdle() ? (new PreparedUpdate(offer, manifest, program), default) : (null, QuietTime);
    }

    /// <summary>False when the server no longer wants this machine to have the package.</summary>
    private async Task<bool> DownloadAsync(
        UpdateOffer offer,
        UpdateManifest manifest,
        CancellationToken cancellationToken)
    {
        await using FileStream file = folder.OpenDownload(manifest);
        int reported = -1;
        while (file.Length < manifest.PackageBytes)
        {
            int percent = (int)(file.Length * 100 / manifest.PackageBytes);
            if (percent / 10 != reported)
            {
                if (!await ReportAsync(offer, UpdateStates.Downloading, percent, cancellationToken))
                {
                    return false;
                }

                reported = percent / 10;
            }

            SessionResult<UpdateChunk> answer = await SendAsync<UpdateChunk>(
                NetworkMessageTypes.MachineUpdateDownload,
                new UpdateDownloadRequest(offer.RolloutId, file.Length),
                cancellationToken);
            if (!answer.IsSuccess || answer.Value is not { Data: not null } piece)
            {
                return false;
            }

            if (piece.Data.Length == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(piece.RetryAfterSeconds, 1, 60)), cancellationToken);
                continue;
            }

            try
            {
                await file.WriteAsync(piece.Data, cancellationToken);
                await file.FlushAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw UpdateFolder.Reject(ex);
            }

            await Task.Delay(BetweenPieces, cancellationToken);
        }

        return true;
    }

    private async Task FinishAsync(
        UpdateOffer offer,
        string state,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            folder.Remember(new UpdateOutcome(offer.RolloutId, state, errorCode));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then only the server knows. If the report is lost too, it is all done again.
        }

        await ReportAsync(offer, state, 0, cancellationToken, errorCode);
    }

    private async Task<bool> ReportAsync(
        UpdateOffer offer,
        string state,
        int percent,
        CancellationToken cancellationToken,
        string? errorCode = null) =>
        (await SendAsync<UpdateReport>(
            NetworkMessageTypes.MachineUpdateReport,
            new UpdateReport(offer.RolloutId, state, percent, errorCode),
            cancellationToken)).IsSuccess;

    private Task<SessionResult<T>> SendAsync<T>(string type, object payload, CancellationToken cancellationToken) =>
        server.SendAsync<object, SessionResult<T>>(type, payload, cancellationToken);
}
