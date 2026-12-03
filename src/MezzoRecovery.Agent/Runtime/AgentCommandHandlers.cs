using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Devices;
using MezzoRecovery.Agent.TapeOperations;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Runtime;

/// <summary>
/// The hub commands the Api sends to the agent. Registered on each new hub connection before it starts.
/// Logs under the connection loop's category, as it did when this was part of the loop.
/// </summary>
public sealed class AgentCommandHandlers(
    DeviceReportPublisher reportPublisher,
    TapeRunRunner tapeRunRunner,
    TapeMediaControlService tapeMediaControl,
    AgentDeviceStateStore deviceStore,
    TapeFileUploader fileUploader,
    AgentCacheStatusReporter cacheStatus,
    ScsiTapeRescanner scsiRescanner,
    AgentReconnectResume resume,
    ILogger<AgentConnectionLoop> logger)
{
    /// <param name="hub">The connection the handlers answer on.</param>
    /// <param name="info">Agent identity and Api address.</param>
    /// <param name="ct">The agent's run token, used for work a command starts in the background.</param>
    public void Register(HubConnection hub, AgentRuntimeInfo info, CancellationToken ct)
    {
        hub.On<AgentConfigCommand>(AgentClientMethods.UpdateAgentConfig, async cmd =>
        {
            cacheStatus.TapeCacheDirectory = string.IsNullOrEmpty(cmd.TapeCacheDirectory)
                ? AgentPaths.DefaultCacheDirectory
                : cmd.TapeCacheDirectory;
            fileUploader.UpdateConcurrency(cmd.MaxConcurrentFileUploads, cmd.MaxConcurrentPartsPerFile);
            // The API refuses runs from an agent older than its minimum (FUN-08).
            if (AgentVersions.IsOlderThan(info.Version, cmd.MinimumAgentVersion))
                logger.LogWarning(
                    "This agent ({Version}) is older than the server needs ({Minimum}); runs are refused until it is updated with 'sudo mra update'.",
                    info.Version, cmd.MinimumAgentVersion);
            await cacheStatus.ReportCacheStatusAsync(hub, CancellationToken.None);
        });

        hub.On(AgentClientMethods.RefreshTapeDevices, async () =>
        {
            logger.LogInformation("RefreshTapeDevices command received from server.");
            try
            {
                await reportPublisher.PublishFullDiscoveryAsync(hub, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Device refresh on demand failed.");
            }
        });

        hub.On<RefreshTapeDeviceCommand>(AgentClientMethods.RefreshTapeDevice, async command =>
        {
            logger.LogInformation(
                "RefreshTapeDevice command received for device {DeviceId}.",
                command.TapeDeviceId);
            try
            {
                await reportPublisher.PublishDeviceStateRefreshAsync(
                    hub,
                    command.StableDeviceKey,
                    CancellationToken.None,
                    forcePreflight: true);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Device state refresh failed for {DeviceId}.",
                    command.TapeDeviceId);
            }
        });

        hub.On(AgentClientMethods.RescanScsi, async () =>
        {
            logger.LogInformation("RescanScsi command received from server.");
            try
            {
                scsiRescanner.Rescan();
                logger.LogInformation("SCSI host scan completed. Re-discovering devices.");
                await reportPublisher.PublishFullDiscoveryAsync(hub, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "SCSI rescan failed.");
            }
        });

        // Run, upload and media commands answer with an AgentCommandResult (ARC-04): the API waits
        // for it to know the command arrived. Each handler only checks and hands off, so it answers fast.
        hub.On<StartTapeRunCommand, AgentCommandResult>(AgentClientMethods.StartTapeRun, command =>
        {
            logger.LogInformation(
                "StartTapeRun received: run {RunId} type={RunType} device {DeviceId}.",
                command.RunId, command.RunType, command.TapeDeviceId);
            return Task.FromResult(tapeRunRunner.Start(hub, command));
        });

        hub.On<CancelTapeRunCommand, AgentCommandResult>(AgentClientMethods.CancelTapeRun, command =>
        {
            logger.LogInformation("CancelTapeRun received for run {RunId}.", command.RunId);
            tapeRunRunner.RequestCancel(command.RunId);
            // Immediately report the updated operation snapshot so the API and UI
            // know the cancel was received even before the run terminates.
            _ = reportPublisher.PublishActiveOperationsAsync(hub, CancellationToken.None);
            return AgentCommandResult.Done;
        });

        hub.On<CancelTapeRunUploadsCommand, AgentCommandResult>(AgentClientMethods.CancelTapeRunUploads, command =>
        {
            logger.LogInformation("CancelTapeRunUploads received for run {RunId}.", command.RunId);
            fileUploader.CancelRunUploads(command.RunId);
            return Task.FromResult(AgentCommandResult.Done);
        });

        hub.On<ResumeRunUploadsCommand, AgentCommandResult>(AgentClientMethods.ResumeRunUploads, command =>
        {
            logger.LogInformation("ResumeRunUploads received for run {RunId}.", command.RunId);
            fileUploader.ResumeRunUploads(command.RunId);
            _ = resume.ResumePendingUploadsAsync(info.BaseUri, info.Credential, ct, runId: command.RunId);
            return Task.FromResult(AgentCommandResult.Done);
        });

        hub.On<PauseTapeRunUploadCommand, AgentCommandResult>(AgentClientMethods.PauseTapeRunUpload, command =>
        {
            logger.LogInformation("PauseTapeRunUpload received for run {RunId}.", command.RunId);
            fileUploader.PauseRunUpload(command.RunId);
            return Task.FromResult(AgentCommandResult.Done);
        });

        hub.On<ResumeTapeRunUploadCommand, AgentCommandResult>(AgentClientMethods.ResumeTapeRunUpload, command =>
        {
            logger.LogInformation("ResumeTapeRunUpload received for run {RunId}.", command.RunId);
            fileUploader.ResumeRunUpload(command.RunId);
            return Task.FromResult(AgentCommandResult.Done);
        });

        hub.On<StopTapeRunReadingCommand, AgentCommandResult>(AgentClientMethods.StopTapeRunReading, command =>
        {
            logger.LogInformation("StopTapeRunReading received for run {RunId}.", command.RunId);
            tapeRunRunner.RequestStopReading(command.RunId);
            _ = reportPublisher.PublishActiveOperationsAsync(hub, CancellationToken.None);
            return Task.FromResult(AgentCommandResult.Done);
        });

        hub.On<ExecuteTapeMediaActionCommand, AgentCommandResult>(AgentClientMethods.ExecuteTapeMediaAction, command =>
        {
            logger.LogInformation(
                "ExecuteTapeMediaAction {Action} received for device {DeviceId}.",
                command.OperationType,
                command.TapeDeviceId);
            return Task.FromResult(tapeMediaControl.Execute(hub, command));
        });

        hub.On<UpdateTapeDeviceReadSettingsCommand, AgentCommandResult>(AgentClientMethods.UpdateTapeDeviceReadSettings, command =>
        {
            var changed = deviceStore.UpdateReadSettings(
                command.StableDeviceKey,
                command.AutoDetect,
                command.ReadBlockSizeBytes,
                command.ReadBufferSizeBytes);
            if (changed)
                logger.LogInformation(
                    "Read settings updated for device {Key}: autoDetect={Auto} block={Block} buffer={Buffer}.",
                    command.StableDeviceKey,
                    command.AutoDetect,
                    command.ReadBlockSizeBytes,
                    command.ReadBufferSizeBytes);
            return Task.FromResult(AgentCommandResult.Done);
        });
    }
}
