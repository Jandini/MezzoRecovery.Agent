using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Devices;
using MezzoRecovery.Agent.TapeOperations;
using MezzoRecovery.TapeDrive.Abstractions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Runtime;

/// <summary>
/// Brings the Api back in step after the hub connection was restored: registers again, resends
/// reports, and resumes pending uploads. The upload resume also runs on the first connect.
/// Logs under the connection loop's category, as it did when this was part of the loop.
/// </summary>
public sealed class AgentReconnectResume(
    DeviceReportPublisher reportPublisher,
    RunReportOutbox runReports,
    AgentDeviceStateStore deviceStore,
    TapeFileHasher fileHasher,
    TapeFileUploader fileUploader,
    AgentCacheStatusReporter cacheStatus,
    ScsiTapeRescanner scsiRescanner,
    ILogger<AgentConnectionLoop> logger)
{
    public async Task ResumeAfterReconnectAsync(HubConnection hub, AgentRuntimeInfo info)
    {
        // Update hub reference for background workers so they can report
        // again after the connection is restored.
        fileHasher.SetHub(hub);
        fileUploader.SetHub(hub);

        // Physical devices may have changed while we were disconnected -
        // rescan SCSI hosts before republishing so new/removed drives are detected.
        try
        {
            scsiRescanner.Rescan();
            logger.LogInformation("Post-reconnect SCSI scan completed.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Post-reconnect SCSI rescan failed.");
        }

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                await hub.InvokeAsync(AgentHubMethods.RegisterRuntime, info.Hostname, info.Os, info.Arch, info.Version, CancellationToken.None);
                await cacheStatus.ReportCacheStatusAsync(hub, CancellationToken.None);
                await reportPublisher.PublishFullDiscoveryAsync(hub, CancellationToken.None);
                await runReports.FlushAsync(hub);
                await reportPublisher.PublishActiveOperationsAsync(hub, CancellationToken.None);
                await ResumePendingUploadsAsync(info.BaseUri, info.Credential, CancellationToken.None);
                // Fire preflight for any tape that was loaded while we were offline -
                // we can't assume the same cartridge is still present.
                _ = TriggerReconnectPreflightAsync(hub);
                logger.LogInformation("Re-registration completed after reconnect.");
                return;
            }
            catch (Exception ex)
            {
                if (attempt == 5)
                    logger.LogError(ex, "Re-registration after reconnect failed after {Attempts} attempts - agent may appear offline.", attempt);
                else
                {
                    logger.LogWarning(ex, "Re-registration attempt {Attempt} failed, retrying in {Delay}s.", attempt, attempt * 2);
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), CancellationToken.None);
                }
            }
        }
    }

    private async Task TriggerReconnectPreflightAsync(HubConnection hub)
    {
        try
        {
            // Brief settling delay so PublishFullDiscoveryAsync store updates are visible.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            foreach (var device in deviceStore.Snapshot())
            {
                // Only devices with a tape loaded need preflight - we can't assume the
                // same cartridge is present as before the disconnect.
                if (device.MediaStatus is TapeMediaStatus.NoMedia or TapeMediaStatus.Unknown)
                    continue;
                // PublishDeviceStateRefreshAsync skips busy devices internally.
                await reportPublisher.PublishDeviceStateRefreshAsync(
                    hub, device.StableDeviceKey, CancellationToken.None, forcePreflight: true);
            }
            logger.LogInformation("Post-reconnect preflight complete.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Post-reconnect preflight trigger failed.");
        }
    }

    /// <summary>
    /// Fetches pending uploads from the server and re-enqueues any whose local
    /// .tic file still exists. Called on initial connect and every reconnect so
    /// orphaned uploads (from a crashed run or broken network window) are recovered.
    /// </summary>
    public async Task ResumePendingUploadsAsync(Uri baseUri, AgentCredentialFile cred, CancellationToken ct, Guid? runId = null)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var api = new AgentApiClient(http);

            var token = await api.GetTokenAsync(baseUri, new AgentTokenRequest(cred.AgentId, cred.ClientSecret), ct);
            if (token is null)
            {
                logger.LogWarning("ResumePendingUploads: could not obtain JWT; skipping.");
                return;
            }

            var pending = await api.GetPendingUploadsAsync(baseUri, token.AccessToken, ct, runId);
            if (pending is null || pending.Length == 0)
                return;

            logger.LogInformation(
                "ResumePendingUploads: {Count} pending upload(s) returned by server.", pending.Length);

            var cacheDir = cacheStatus.TapeCacheDirectory ?? AgentPaths.DefaultCacheDirectory;
            var enqueued = 0;
            foreach (var item in pending)
            {
                // Skip uploads that are paused - they will remain paused until explicitly resumed.
                if (item.IsPaused)
                {
                    logger.LogInformation(
                        "ResumePendingUploads: file {FileId} is paused; not re-enqueuing.", item.FileId);
                    continue;
                }

                var localPath = TapeRunCacheLayout.GetFilePath(cacheDir, item.RunId, item.TapeFileNumber);

                if (!File.Exists(localPath))
                {
                    // Only a file missing from its run directory is lost. A missing run directory may be
                    // an unmounted disk, a changed cache setting or one not received yet, so wait (BUG-11).
                    var runDir = TapeRunCacheLayout.GetRunDirectory(cacheDir, item.RunId);
                    if (!Directory.Exists(runDir))
                    {
                        logger.LogWarning(
                            "ResumePendingUploads: run directory {RunDir} not found; file {FileId} waits.",
                            runDir, item.FileId);
                        continue;
                    }

                    logger.LogWarning(
                        "ResumePendingUploads: local file not found for file {FileId} at {Path}; reporting the upload failed.",
                        item.FileId, localPath);
                    var reported = await api.ReportFileUploadFailedAsync(baseUri, token.AccessToken, item.RunId, item.FileId,
                        new FailUploadRequest("LocalFileMissing", $"The cached file {localPath} is gone, so it cannot be uploaded."), ct);
                    if (!reported)
                        logger.LogWarning("ResumePendingUploads: the Api did not accept the failure of file {FileId}.", item.FileId);
                    continue;
                }

                // Early-out: skip items already in an active upload slot.
                // The scheduler's TryAdd is the authoritative duplicate guard, but avoiding
                // unnecessary queue entries reduces churn when reconnects arrive mid-upload.
                if (fileUploader.IsActivelyUploading(item.FileId))
                {
                    logger.LogDebug(
                        "ResumePendingUploads: file {FileId} already uploading; skipping re-enqueue.",
                        item.FileId);
                    continue;
                }

                await fileUploader.Enqueue(new TapeFileUploader.WorkItem(
                    FileId:                    item.FileId,
                    RunId:                     item.RunId,
                    FilePath:                  localPath,
                    FileSizeBytes:             item.TotalBytes,
                    UploadOperationId:         null,
                    ExistingUploadSessionId:   item.UploadSessionId));
                enqueued++;
            }

            if (enqueued > 0)
                logger.LogInformation(
                    "ResumePendingUploads: {Enqueued}/{Total} upload(s) re-enqueued.",
                    enqueued, pending.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "ResumePendingUploads failed; uploads will retry on next reconnect.");
        }
    }
}
