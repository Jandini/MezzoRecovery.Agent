using System.Collections.Concurrent;
using System.Security.Cryptography;
using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Devices;
using MezzoRecovery.Tape.Models;
using MezzoRecovery.Tape.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Executes a tape run (Read or Clone) dispatched by a <see cref="StartTapeRunCommand"/>.
///
/// One run at a time per device. The runner:
///   1. Validates device state.
///   2. Runs a preflight step using cached device data.
///   3. Runs <c>ITapeCloneService</c> (Clone) or <c>ITapeVerifyService</c> (Read).
///   4. Reports run / operation / file lifecycle events to the API over AgentHub.
///   5. Forwards completed .tic files to <see cref="TapeFileHasher"/> (Clone only).
/// </summary>
public sealed class TapeRunRunner(
    ITapeCloneService cloneService,
    ITapeVerifyService verifyService,
    IPreflightService preflightService,
    TapeDeviceLockManager locks,
    TapeOperationStateStore state,
    AgentDeviceStateStore deviceStore,
    DeviceReportPublisher publisher,
    TapeMediaLoader mediaLoader,
    TapeFileHasher hasher,
    RunReportOutbox reports,
    IOptions<TapeOperationOptions> options,
    ILogger<TapeRunRunner> logger)
{
    // Lets CancelTapeRun map RunId → DeviceId without the device ever knowing.
    private readonly ConcurrentDictionary<Guid, Guid> _runToDevice = new();

    /// <summary>
    /// Checks the drive and starts the run in the background. The answer goes back to the API as the
    /// command's result (ARC-04). A refusal is also kept as a completion report, so an API that missed the
    /// answer still learns the outcome. A start for a run that is already running here is accepted again.
    /// </summary>
    public AgentCommandResult Start(HubConnection hub, StartTapeRunCommand command)
    {
        if (_runToDevice.ContainsKey(command.RunId))
            return AgentCommandResult.Done;

        if (CheckCanStart(command) is { } refused)
        {
            logger.LogWarning("StartTapeRun {RunId} refused: {Message}", command.RunId, refused.Message);
            _ = SendRunCompletedAsync(hub, command.RunId, false, refused.Reason, refused.Message, CancellationToken.None);
            return refused;
        }

        _ = RunAsync(hub, command);
        return AgentCommandResult.Done;
    }

    private AgentCommandResult? CheckCanStart(StartTapeRunCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.NonRewindingDevicePath))
            return AgentCommandResult.Refused("InvalidPath", "Non-rewinding device path is required.");

        if (state.Get(command.TapeDeviceId) is not null)
            return AgentCommandResult.Refused("DeviceBusy", "Device already has an operation in progress.");

        var snapshot = deviceStore.GetByStableKey(command.StableDeviceKey);
        if (snapshot is null)
            return null;
        if (snapshot.Status == AgentTapeDeviceStatus.Busy || snapshot.MediaStatus.IsBusy())
            return AgentCommandResult.Refused("DeviceBusy", "Device is busy with another operation.");
        if (snapshot.Status == AgentTapeDeviceStatus.NoMedia || snapshot.MediaStatus == TapeMediaStatus.NoMedia)
            return AgentCommandResult.Refused("NoMedia", "No tape media loaded.");
        return null;
    }

    /// <summary>
    /// Cancels the run whose ID matches <paramref name="runId"/>. Safe to call from
    /// any thread; no-op if the run is not active.
    /// </summary>
    public void RequestCancel(Guid runId)
    {
        if (_runToDevice.TryGetValue(runId, out var deviceId))
        {
            if (state.RequestStop(deviceId))
                logger.LogInformation("Cancel requested for run {RunId} (device {DeviceId}).", runId, deviceId);
        }
        else
        {
            logger.LogInformation("CancelTapeRun {RunId}: run not active.", runId);
        }
    }

    /// <summary>
    /// Signals the reading phase of the run to stop while allowing the upload phase
    /// to drain and complete naturally. Safe to call from any thread; no-op if the
    /// run is not active.
    /// </summary>
    public void RequestStopReading(Guid runId)
    {
        if (_runToDevice.TryGetValue(runId, out var deviceId))
        {
            if (state.RequestStopReading(deviceId))
                logger.LogInformation("Stop reading requested for run {RunId} (device {DeviceId}).", runId, deviceId);
        }
        else
        {
            logger.LogInformation("StopTapeRunReading {RunId}: run not active.", runId);
        }
    }

    // ── Main run ───────────────────────────────────────────────────────────────

    private async Task RunAsync(HubConnection hub, StartTapeRunCommand command)
    {
        // Start checked the drive; a second operation that slipped in since is caught by TryRegister below.
        var snapshot = deviceStore.GetByStableKey(command.StableDeviceKey);

        using var deviceLock = await locks.AcquireAsync(command.StableDeviceKey, CancellationToken.None);

        var startedAt          = DateTimeOffset.UtcNow;
        var cts                = new CancellationTokenSource();
        var effectiveBlockSize = command.BlockSizeBytes
            ?? (command.AutoDetect ? snapshot?.DetectedBlockSizeBytes : snapshot?.ReadBlockSizeBytes)
            ?? 0;
        var effectiveBufferSize = command.BufferSizeBytes
            ?? (command.AutoDetect ? snapshot?.DetectedBlockBufferSizeBytes : snapshot?.ReadBufferSizeBytes)
            ?? 65536;

        var opType = command.RunType.Equals("Clone", StringComparison.OrdinalIgnoreCase)
            ? TapeOperationTypes.Clone
            : TapeOperationTypes.Read;

        var runOp = new TapeOperationStateStore.RunningOperation(
            command.TapeDeviceId,
            command.StableDeviceKey,
            opType,
            requestedByUserId: Guid.Empty,
            startedAt,
            effectiveBlockSize,
            effectiveBufferSize,
            cts)
        {
            RunId = command.RunId,
        };

        if (!state.TryRegister(runOp))
        {
            await SendRunCompletedAsync(hub, command.RunId, false, "DeviceBusy",
                "Race: another operation registered first.", CancellationToken.None);
            return;
        }

        _runToDevice[command.RunId] = command.TapeDeviceId;

        // Re-derive MediaStatus now that the operation is registered so PublishCurrentAsync
        // sends Busy+Reading rather than Busy+Ready (same fix as TapeMediaControlService).
        var prePublish = deviceStore.GetByStableKey(command.StableDeviceKey);
        if (prePublish is not null)
            mediaLoader.Observe(hub, prePublish, flags: null, AgentTapeDeviceStatus.Busy);

        deviceStore.UpdateStatus(command.StableDeviceKey, AgentTapeDeviceStatus.Busy, "BUSY");
        await publisher.PublishCurrentAsync(hub, CancellationToken.None);

        var cacheRunId = command.RunId;
        var fileReporter = new TapeFileReporter(command, cacheRunId, hasher, logger);

        try
        {
            // ── Step 1: Preflight ──────────────────────────────────────────────
            if (!await RunPreflightStepAsync(hub, command, runOp.ReadingToken))
                return;

            // ── Step 2: Clone / Read ───────────────────────────────────────────
            var mainOpId = command.CloneOperationId ?? command.ReadOperationId;
            if (mainOpId.HasValue)
                await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationStarted,
                    new TapeOperationStartedReport(mainOpId.Value, DateTimeOffset.UtcNow));

            TapeCloneResult result;
            if (opType == TapeOperationTypes.Clone)
            {
                result = await RunCloneAsync(hub, command, runOp, fileReporter, cacheRunId, effectiveBlockSize, effectiveBufferSize, runOp.ReadingToken);
            }
            else
            {
                result = await RunReadAsync(hub, command, runOp, fileReporter, effectiveBlockSize, effectiveBufferSize, runOp.ReadingToken);
            }

            if (mainOpId.HasValue)
                await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationCompleted,
                    new TapeOperationCompletedReport(
                        mainOpId.Value,
                        result.IsSuccess,
                        result.IsSuccess ? null : result.FailureReason.ToString(),
                        result.IsSuccess ? null : result.ErrorMessage));

            if (result.IsSuccess)
                await fileReporter.OnReadFinishedAsync(hub, result.FinalStats, DateTimeOffset.UtcNow);
            else
            {
                var summary = result.ErrorMessage ?? result.FailureReason.ToString();
                RecordReadError(command, summary);
                await fileReporter.OnReadFailedAsync(hub, summary, DateTimeOffset.UtcNow);
            }

            await SendRunCompletedAsync(hub, command.RunId, result.IsSuccess,
                result.IsSuccess ? null : result.FailureReason.ToString(),
                result.IsSuccess ? null : result.ErrorMessage,
                CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await fileReporter.OnReadAbortedAsync(hub, DateTimeOffset.UtcNow);
            await SendRunCompletedAsync(hub, command.RunId, false, "Cancelled",
                "Run was cancelled.", CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tape run {RunId} failed unexpectedly.", command.RunId);
            RecordReadError(command, ex.Message);
            await fileReporter.OnReadFailedAsync(hub, ex.Message, DateTimeOffset.UtcNow);
            await SendRunCompletedAsync(hub, command.RunId, false, "UnexpectedError",
                ex.Message, CancellationToken.None);
        }
        finally
        {
            await fileReporter.DisposeAsync();
            _runToDevice.TryRemove(command.RunId, out _);
            state.Remove(command.TapeDeviceId);
            // Clear both device status and media status immediately after the op is de-registered.
            // The post-run probe can briefly observe the kernel still holding the device (MTIOCGET
            // BUSY) and write Busy back into the cache, overwriting the API's CompleteAsync clear
            // and leaving the UX stuck until the next poller cycle. Pre-emptively setting Unknown
            // here ensures the poller's change-detection guard suppresses a no-op re-publish even
            // if the kernel hasn't fully released the device by the time the probe fires.
            deviceStore.UpdateStatus(command.StableDeviceKey, AgentTapeDeviceStatus.Unknown, "POST_RUN");
            deviceStore.UpdateMediaStatus(command.StableDeviceKey, TapeMediaStatus.Unknown);
            runOp.ReadingCts.Dispose();
            cts.Dispose();

            try
            {
                // Probe and publish just this device immediately so the UX reflects the
                // completed state without waiting for the next scheduled full discovery sweep.
                await publisher.PublishDeviceStateRefreshAsync(hub, command.StableDeviceKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Post-run device report failed for run {RunId}.", command.RunId);
            }
        }
    }

    // ── Preflight step ─────────────────────────────────────────────────────────

    /// <summary>
    /// Confirms the tape in the drive is the one identified before the run (FUN-03). False when the
    /// run was refused and its completion already sent.
    /// </summary>
    private async Task<bool> RunPreflightStepAsync(HubConnection hub, StartTapeRunCommand command, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationStarted,
            new TapeOperationStartedReport(command.PreflightOperationId, now));

        if (command.ExpectedHeaderSha256 is { Length: > 0 } expected)
        {
            var (reason, message) = await CheckMediumAsync(command, expected, ct);
            if (reason is not null)
            {
                logger.LogWarning("Run {RunId} refused: {Message}", command.RunId, message);
                await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationCompleted,
                    new TapeOperationCompletedReport(command.PreflightOperationId, false, reason, message));
                await SendRunCompletedAsync(hub, command.RunId, false, reason, message, CancellationToken.None);
                return false;
            }
        }

        // The clone and read services rewind on their own, so the check above costs one extra
        // rewind and is skipped when the API sends no header hash (an older API, or a tape
        // identified without a header).
        // We do NOT report a media detection here: a "Started" detection would
        // cause RecordDetectionAsync to null out the device's CurrentTapeMediaId,
        // which erases tape metadata (format, label, etc.) from the card for the
        // entire duration of the read. The tape is already identified from the
        // preceding standalone preflight; the operation lifecycle events below are
        // sufficient for run tracking.

        await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationCompleted,
            new TapeOperationCompletedReport(
                command.PreflightOperationId, true, null, null));
        return true;
    }

    // Reads the first block with the drive's read settings, as identification did, and compares
    // the SHA-256 of its first 64 KiB (the header the API kept) with the expected one.
    private async Task<(string? Reason, string? Message)> CheckMediumAsync(
        StartTapeRunCommand command, string expected, CancellationToken ct)
    {
        var device = deviceStore.GetByStableKey(command.StableDeviceKey);
        var request = new PreflightRequest
        {
            TapeDevicePath = command.NonRewindingDevicePath,
            AutoDetect = device?.AutoDetectReadSettings ?? true,
            InitialBufferSizeBytes = device is { ReadBufferSizeBytes: > 0 }
                ? device.ReadBufferSizeBytes
                : (device?.DetectedBlockBufferSizeBytes ?? 0),
            FixedBlockSizeBytes = device is { AutoDetectReadSettings: false } ? device.ReadBlockSizeBytes : 0,
            InitialBlockCount = 1,
            RewindBeforeStart = true,
            DriveVendor = device?.Vendor,
        };

        var result = await preflightService.RunAsync(request, ct);
        if (!result.IsReadable || result.PreflightBlocks.Count == 0 || result.PreflightBlocks[0].Length == 0)
            return ("ReadError", $"Could not read the first block to confirm the tape: {result.ErrorMessage ?? "no data"}.");

        return HeaderMatches(result.PreflightBlocks[0], expected)
            ? (null, null)
            : (TapeRunFailureReasons.WrongMedium,
               "The tape in the drive is not the identified medium. Identify the tape again before starting a run.");
    }

    /// <summary>
    /// True when the first 64 KiB of the first block (the header the API kept at identification)
    /// hash to <paramref name="expectedSha256Hex"/>.
    /// </summary>
    internal static bool HeaderMatches(byte[] firstBlock, string expectedSha256Hex)
    {
        var header = firstBlock.AsSpan(0, Math.Min(firstBlock.Length, 64 * 1024));
        return Convert.ToHexString(SHA256.HashData(header)).Equals(expectedSha256Hex, StringComparison.OrdinalIgnoreCase);
    }

    // Used when the API sends no threshold (an API older than FUN-02).
    private const long DefaultPauseReadingBelowFreeBytes = 5L * 1_073_741_824L;

    // ── Clone run ──────────────────────────────────────────────────────────────

    private async Task<TapeCloneResult> RunCloneAsync(
        HubConnection hub,
        StartTapeRunCommand command,
        TapeOperationStateStore.RunningOperation op,
        TapeFileReporter fileReporter,
        Guid cacheRunId,
        int effectiveBlockSize,
        int effectiveBufferSize,
        CancellationToken ct)
    {
        var cacheDir = command.CacheDirectory ?? AgentPaths.DefaultCacheDirectory;
        var runDir   = TapeRunCacheLayout.GetRunDirectory(cacheDir, cacheRunId);
        Directory.CreateDirectory(runDir);

        effectiveBufferSize = Math.Max(512, effectiveBufferSize);

        TapeCloneStats? lastStats = null;
        var cacheGate = new CacheSpaceGate(
            runDir,
            command.PauseReadingBelowFreeBytes ?? DefaultPauseReadingBelowFreeBytes,
            async reason =>
            {
                op.ReadingPausedReason = reason;
                if (lastStats is { } stats)
                    await ReportProgressAsync(hub, command, op, stats, TapeOperationTypes.Clone);
            },
            logger,
            path => Runtime.AgentConnectionLoop.ProbeDirectory(path).FreeBytes,
            checkInterval: TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromSeconds(10));

        var request = new TapeToImageRequest
        {
            TapeDevicePath    = command.NonRewindingDevicePath,
            ImageFilePath     = runDir,
            SplitByFile       = true,
            Force             = true,   // allow retry of same run
            ReadGate          = cacheGate.WaitAsync,
            TapeBlockSizeBytes = effectiveBlockSize,
            BufferSizeBytes   = effectiveBufferSize,
            RewindAfterComplete = true,
            EjectAfterComplete  = false,
            OnSegmentClosed = (segmentIndex, filemarkAfter, _) =>
            {
                fileReporter.OnSegmentClosed(hub, segmentIndex, filemarkAfter);
                return ValueTask.CompletedTask;
            },
        };

        var staleCleared = 0;
        var progress = new Progress<TapeCloneProgress>(p =>
        {
            if (ct.IsCancellationRequested) return;

            UpdateOpStats(op, p.Stats);
            UpdateDevicePhase(hub, command, p.Phase, p.Stats);
            lastStats = p.Stats;

            if ((p.Stats.BytesProcessed > 0 || p.Stats.BlocksProcessed > 0)
                && Interlocked.Exchange(ref staleCleared, 1) == 0)
                ClearStalePreflightError(hub, command);

            _ = ReportProgressAsync(hub, command, op, p.Stats, TapeOperationTypes.Clone);
            fileReporter.OnProgress(hub, p.Stats, DateTimeOffset.UtcNow);
        });

        return await cloneService.CloneToImageAsync(request, progress, ct);
    }

    // ── Read-only (verify) run ─────────────────────────────────────────────────

    private async Task<TapeCloneResult> RunReadAsync(
        HubConnection hub,
        StartTapeRunCommand command,
        TapeOperationStateStore.RunningOperation op,
        TapeFileReporter fileReporter,
        int effectiveBlockSize,
        int effectiveBufferSize,
        CancellationToken ct)
    {
        effectiveBufferSize = Math.Max(512, effectiveBufferSize);

        var request = new TapeVerifyRequest
        {
            TapeDevicePath         = command.NonRewindingDevicePath,
            TapeBlockSizeBytes     = effectiveBlockSize,
            BufferSizeBytes        = effectiveBufferSize,
            ProgressIntervalSeconds = Math.Max(0, options.Value.ProgressReportIntervalSeconds),
            RewindAfterComplete    = true,
            EjectAfterComplete     = false,
        };

        var staleCleared = 0;
        var progress = new Progress<TapeCloneProgress>(p =>
        {
            if (ct.IsCancellationRequested) return;

            UpdateOpStats(op, p.Stats);
            UpdateDevicePhase(hub, command, p.Phase, p.Stats);

            if ((p.Stats.BytesProcessed > 0 || p.Stats.BlocksProcessed > 0)
                && Interlocked.Exchange(ref staleCleared, 1) == 0)
                ClearStalePreflightError(hub, command);

            _ = ReportProgressAsync(hub, command, op, p.Stats, TapeOperationTypes.Read);
            fileReporter.OnProgress(hub, p.Stats, DateTimeOffset.UtcNow);
        });

        return await verifyService.VerifyTapeAsync(request, progress, ct);
    }

    // ── Progress helpers ───────────────────────────────────────────────────────

    private static void UpdateOpStats(
        TapeOperationStateStore.RunningOperation op, TapeCloneStats s)
    {
        op.LastBytesRead       = ToLong(s.BytesProcessed);
        op.LastBlocksRead      = ToLong(s.BlocksProcessed);
        op.LastFilemarksRead   = ToLong(s.FileMarksEncountered);
        op.LastThroughputMbps  = s.BytesPerSecond / 1_000_000.0;
        op.LastThroughputGbph  = s.BytesPerSecond * 3600.0 / 1_000_000_000.0;
        op.LastElapsedSeconds  = (long)s.Elapsed.TotalSeconds;
        op.LastProgressAt      = DateTimeOffset.UtcNow;
    }

    private void UpdateDevicePhase(
        HubConnection hub,
        StartTapeRunCommand command,
        TapeClonePhase phase,
        TapeCloneStats stats)
    {
        var rewinding = phase == TapeClonePhase.Rewinding;
        if (!state.SetRewindActiveByStableKey(command.StableDeviceKey, rewinding))
            return;

        var newMedia = rewinding ? TapeMediaStatus.Rewinding : TapeMediaStatus.Reading;
        if (deviceStore.UpdateMediaStatus(command.StableDeviceKey, newMedia))
            _ = publisher.PublishCurrentAsync(hub, CancellationToken.None);
    }

    private void ClearStalePreflightError(HubConnection hub, StartTapeRunCommand command)
    {
        // Preserve the existing detected sizes when the command does not specify them
        // (auto-detect runs). Passing null would wipe DetectedBlockBufferSizeBytes and
        // cause TapeMediaLoader.Compute to return Identifying instead of Ready after
        // the run ends or is cancelled.
        var existing   = deviceStore.GetByStableKey(command.StableDeviceKey);
        var blockSize  = command.BlockSizeBytes  > 0 ? command.BlockSizeBytes  : existing?.DetectedBlockSizeBytes;
        var bufferSize = command.BufferSizeBytes > 0 ? command.BufferSizeBytes : existing?.DetectedBlockBufferSizeBytes;
        if (deviceStore.UpdatePreflightResult(
                command.StableDeviceKey,
                blockSize,
                bufferSize,
                null,
                DateTimeOffset.UtcNow))
            _ = publisher.PublishCurrentAsync(hub, CancellationToken.None);
    }

    private async Task ReportProgressAsync(
        HubConnection hub,
        StartTapeRunCommand command,
        TapeOperationStateStore.RunningOperation op,
        TapeCloneStats stats,
        string operationType)
    {
        var throughput = (long)stats.BytesPerSecond;

        await HubSendAsync(hub, AgentHubMethods.ReportTapeRunProgress,
            new TapeRunProgressReport(
                RunId:                       command.RunId,
                BytesRead:                   op.LastBytesRead,
                BlocksRead:                  op.LastBlocksRead,
                FilemarksRead:               op.LastFilemarksRead,
                TapeFilesCreated:            Math.Max(0, stats.CurrentFileNumber - 1),
                CurrentBlock:                op.LastBlocksRead,
                CurrentFileIndex:            stats.CurrentFileNumber,
                CurrentOperationType:        operationType,
                ReadThroughputBytesPerSecond: throughput > 0 && op.ReadingPausedReason is null ? throughput : null,
                UploadThroughputBytesPerSecond: null,
                ReadingPausedReason: op.ReadingPausedReason));

        var mainOpId = command.CloneOperationId ?? command.ReadOperationId;
        if (mainOpId.HasValue)
            await HubSendAsync(hub, AgentHubMethods.ReportTapeOperationProgress,
                new TapeOperationProgressReport(
                    mainOpId.Value,
                    op.LastBytesRead,
                    op.LastBlocksRead,
                    Math.Max(0, stats.CurrentFileNumber - 1),
                    CurrentBlock:             op.LastBlocksRead,
                    CurrentFileIndex:         stats.CurrentFileNumber,
                    ThroughputBytesPerSecond: throughput > 0 ? throughput : null));
    }

    private void RecordReadError(StartTapeRunCommand command, string? error)
    {
        var message = string.IsNullOrWhiteSpace(error) ? "Tape run failed." : error;
        var existing = deviceStore.GetByStableKey(command.StableDeviceKey);
        if (deviceStore.UpdatePreflightResult(
                command.StableDeviceKey,
                existing?.DetectedBlockSizeBytes,
                existing?.DetectedBlockBufferSizeBytes,
                message,
                DateTimeOffset.UtcNow))
            logger.LogDebug("Recorded read error on device {Key}.", command.StableDeviceKey);
    }

    // ── Hub helpers ────────────────────────────────────────────────────────────

    // Kept in the outbox until the Api confirms it (BUG-04); the token is not used, a report is never dropped.
    private Task SendRunCompletedAsync(
        HubConnection hub,
        Guid runId, bool succeeded,
        string? reason, string? message,
        CancellationToken ct) =>
        reports.SendAsync(hub, new TapeRunCompletedReport(runId, succeeded, reason, message));

    private static Task HubSendAsync<T>(HubConnection hub, string method, T payload) =>
        HubSendCoreAsync(hub, method, payload, CancellationToken.None);

    private static async Task HubSendCoreAsync<T>(
        HubConnection hub, string method, T payload, CancellationToken ct)
    {
        try   { await hub.SendAsync(method, payload, ct); }
        catch (Exception) { /* best-effort: hub may be reconnecting */ }
    }

    private static long ToLong(ulong value) =>
        value > (ulong)long.MaxValue ? long.MaxValue : (long)value;
}
