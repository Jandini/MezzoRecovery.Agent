using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Devices;
using MezzoRecovery.TapeDrive.Linux;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Synchronous media operations (Rewind, Eject, EOD). Each runs under the per-device lock.
/// These operations are device-level utilities and do not report to the new tape-run pipeline.
/// Results are logged locally and reflected in the device status refresh at the end.
/// </summary>
public sealed class TapeMediaControlService(
    TapeDeviceLockManager locks,
    TapeOperationStateStore state,
    AgentDeviceStateStore deviceStore,
    DeviceReportPublisher publisher,
    TapeMediaLoader mediaLoader,
    ILogger<TapeMediaControlService> logger)
{
    /// <summary>
    /// Checks the drive and starts the action in the background. The answer goes back to the API as the
    /// command's result (ARC-04); the action's outcome follows as a media action report.
    /// </summary>
    public AgentCommandResult Execute(HubConnection hub, ExecuteTapeMediaActionCommand command)
    {
        if (CheckCanExecute(command) is { } refused)
        {
            logger.LogWarning(
                "ExecuteTapeMediaAction {Action} refused for device {DeviceId}: {Message}",
                command.OperationType, command.TapeDeviceId, refused.Message);
            return refused;
        }

        _ = Task.Run(() => RunAsync(hub, command));
        return AgentCommandResult.Done;
    }

    private AgentCommandResult? CheckCanExecute(ExecuteTapeMediaActionCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.NonRewindingDevicePath))
            return AgentCommandResult.Refused("InvalidPath", "The drive has no non-rewinding device path.");

        // State-store guard: blocks concurrent ops tracked by the agent.
        if (state.Get(command.TapeDeviceId) is not null)
            return AgentCommandResult.Refused("DeviceBusy", "The drive is busy with another operation.");

        // Cache-based guard: avoids sending commands to a physically absent or busy tape
        // without the latency of an MTIOCGET ioctl. Hardware errors (drive actually busy,
        // no media) are caught when the action runs.
        var cacheSnapshot = deviceStore.GetByStableKey(command.StableDeviceKey);
        if (cacheSnapshot is null)
            return null;
        if (cacheSnapshot.Status == AgentTapeDeviceStatus.Busy || cacheSnapshot.MediaStatus.IsBusy())
            return AgentCommandResult.Refused("DeviceBusy", "The drive is busy with another operation.");
        if (cacheSnapshot.Status == AgentTapeDeviceStatus.NoMedia || cacheSnapshot.MediaStatus == TapeMediaStatus.NoMedia)
            return AgentCommandResult.Refused("NoMedia", "No tape is loaded in the drive.");
        return null;
    }

    private async Task RunAsync(HubConnection hub, ExecuteTapeMediaActionCommand command)
    {
        logger.LogInformation(
            "ExecuteTapeMediaAction {Action}: RunAsync started for device {DeviceId}.",
            command.OperationType, command.TapeDeviceId);

        // Immediately surface the in-motion state before acquiring the lock so the UI
        // responds without waiting for lock acquisition or tape hardware latency.
        var pendingMediaStatus = command.OperationType switch
        {
            TapeOperationTypes.Rewind => TapeMediaStatus.Rewinding,
            TapeOperationTypes.Eod    => TapeMediaStatus.FastForwarding,
            TapeOperationTypes.Eject  => TapeMediaStatus.Ejecting,
            _                          => TapeMediaStatus.Unknown,
        };
        deviceStore.UpdateMediaStatus(command.StableDeviceKey, pendingMediaStatus);
        deviceStore.UpdateStatus(command.StableDeviceKey, AgentTapeDeviceStatus.Busy, "PENDING");
        await publisher.PublishCurrentAsync(hub, CancellationToken.None);
        logger.LogInformation(
            "ExecuteTapeMediaAction {Action}: published Busy+{MediaStatus} for device {DeviceId}.",
            command.OperationType, pendingMediaStatus, command.TapeDeviceId);

        logger.LogInformation(
            "ExecuteTapeMediaAction {Action}: acquiring lock for device {DeviceId}.",
            command.OperationType, command.TapeDeviceId);
        using var deviceLock = await locks.AcquireAsync(command.StableDeviceKey, CancellationToken.None);
        logger.LogInformation(
            "ExecuteTapeMediaAction {Action}: lock acquired for device {DeviceId}.",
            command.OperationType, command.TapeDeviceId);

        var startedAt = DateTimeOffset.UtcNow;
        var cts = new CancellationTokenSource();
        var op = new TapeOperationStateStore.RunningOperation(
            command.TapeDeviceId,
            command.StableDeviceKey,
            command.OperationType,
            command.RequestedByUserId,
            startedAt,
            blockSizeBytes: 0,
            bufferSizeBytes: 0,
            cts);

        if (!state.TryRegister(op))
        {
            logger.LogWarning(
                "ExecuteTapeMediaAction {Action}: race - another op registered first.",
                command.OperationType);
            // Correct the pending Busy state we published; fire-and-forget is fine here
            // since the race winner will publish its own state imminently.
            _ = publisher.PublishDeviceStateRefreshAsync(hub, command.StableDeviceKey, CancellationToken.None);
            return;
        }

        // Confirm MediaStatus via Observe now that the op is registered in the state store,
        // so the published value is backed by the canonical active-op derivation path.
        var prePublish = deviceStore.GetByStableKey(command.StableDeviceKey);
        if (prePublish is not null)
            mediaLoader.Observe(hub, prePublish, flags: null, AgentTapeDeviceStatus.Busy);

        deviceStore.UpdateStatus(command.StableDeviceKey, AgentTapeDeviceStatus.Busy, "BUSY");
        await publisher.PublishCurrentAsync(hub, CancellationToken.None);

        bool  actionOk    = false;
        string? actionError = null;
        long?   blockCount  = null;

        try
        {
            logger.LogInformation(
                "ExecuteTapeMediaAction {Action}: opening tape session on {Path}.",
                command.OperationType, command.NonRewindingDevicePath);
            await using var tape = LinuxTapeSession.OpenRead(command.NonRewindingDevicePath);

            logger.LogInformation(
                "ExecuteTapeMediaAction {Action}: executing tape command on device {DeviceId}.",
                command.OperationType, command.TapeDeviceId);

            bool ok;
            TapeDrive.Models.TapeDeviceDiagnostics? diag;
            switch (command.OperationType)
            {
                case TapeOperationTypes.Rewind:
                    ok = tape.Navigator.TryRewind(out diag);
                    break;
                case TapeOperationTypes.Eject:
                    ok = tape.Navigator.TryEject(out diag);
                    break;
                case TapeOperationTypes.Eod:
                    ok = tape.Navigator.TrySeekEndOfRecordedMedia(out diag);
                    if (ok)
                    {
                        if (tape.Status.TryTell(out var blk, out _))
                        {
                            blockCount = blk;
                            logger.LogInformation(
                                "ExecuteTapeMediaAction Eod: tape tell returned block {Block} for device {DeviceId}.",
                                blk, command.TapeDeviceId);
                        }
                        else
                        {
                            logger.LogWarning(
                                "ExecuteTapeMediaAction Eod: MTIOCPOS (tell) failed for device {DeviceId}; block count not recorded.",
                                command.TapeDeviceId);
                        }
                    }
                    break;
                default:
                    ok = false;
                    diag = null;
                    break;
            }

            if (ok)
            {
                actionOk = true;
                logger.LogInformation(
                    "ExecuteTapeMediaAction {Action}: tape command succeeded on device {DeviceId}.",
                    command.OperationType, command.TapeDeviceId);
            }
            else
            {
                actionError = diag?.Detail ?? $"{command.OperationType} failed.";
                logger.LogWarning(
                    "ExecuteTapeMediaAction {Action}: tape command failed on device {DeviceId}: {Detail}",
                    command.OperationType, command.TapeDeviceId, actionError);
            }
        }
        catch (Exception ex)
        {
            actionError = ex.Message;
            logger.LogError(ex,
                "ExecuteTapeMediaAction {Action}: tape command threw on device {DeviceId}.",
                command.OperationType, command.TapeDeviceId);
        }
        finally
        {
            logger.LogInformation(
                "ExecuteTapeMediaAction {Action}: cleaning up for device {DeviceId}.",
                command.OperationType, command.TapeDeviceId);
            state.Remove(command.TapeDeviceId);
            cts.Dispose();

            try
            {
                await hub.SendAsync(AgentHubMethods.ReportTapeMediaActionResult,
                    new TapeMediaActionResultReport(
                        command.StableDeviceKey,
                        command.OperationType,
                        actionOk,
                        actionOk ? null : actionError,
                        blockCount),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "ExecuteTapeMediaAction {Action}: failed to send result report for device {DeviceId}.",
                    command.OperationType, command.TapeDeviceId);
            }

            try
            {
                // Probe and publish just this device immediately so the UX updates
                // without waiting for the next scheduled full discovery sweep.
                await publisher.PublishDeviceStateRefreshAsync(hub, command.StableDeviceKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "ExecuteTapeMediaAction {Action}: post-op device report failed for device {DeviceId}.",
                    command.OperationType, command.TapeDeviceId);
            }
        }
    }
}
