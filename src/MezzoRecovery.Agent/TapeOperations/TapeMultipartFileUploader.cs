using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.Contracts;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Uploads a single .tic file to S3-compatible object storage using the multipart
/// upload session API. Handles resume, part-level retry, and stall detection.
/// This class runs the session: start or resume, work out the missing parts, complete or abort.
/// <see cref="TapeUploadPartSigner"/> signs the parts, <see cref="TapeUploadPartUploader"/> uploads
/// them and <see cref="TapeUploadProgress"/> holds the byte and throughput counters.
///
/// Progress is published solely by the scheduler's 1 Hz heartbeat loop - no fire-and-forget
/// callbacks are used so that all hub calls remain observable and cancellable.
/// </summary>
internal sealed class TapeMultipartFileUploader(
    Uri baseUri,
    AgentTokenCache tokens,
    AgentTapeUploadSessionApiClient sessionClient,
    TapeUploadCheckpointStore checkpointStore,
    TapeUploadPartSigner signer,
    TapeUploadPartUploader partUploader,
    TapeUploadProgress progress,
    ILogger<TapeMultipartFileUploader> logger,
    int maxConcurrentPartsPerFile = 4)
{
    private long _totalBytes;
    private bool _done;

    public Guid FileId { get; private set; }
    public Guid RunId  { get; private set; }
    public bool IsDone => _done;

    /// <summary>
    /// Bytes uploaded so far: completed parts plus bytes actively streaming through open PUT requests.
    /// Safe to call from any thread.
    /// </summary>
    public long GetUploadedBytes() => progress.GetUploadedBytes();

    public long GetTotalBytes() => _totalBytes;

    /// <summary>
    /// Computes current EWMA throughput from bytes accumulated since the last call.
    /// Must be called by ONE thread only (the heartbeat timer). Returns null when
    /// no data has flowed recently.
    /// </summary>
    public long? ComputeThroughputSnapshot() => progress.ComputeThroughputSnapshot();

    public async Task UploadAsync(UploadWorkItem workItem, CancellationToken runCt, CancellationToken globalCt)
    {
        FileId      = workItem.FileId;
        RunId       = workItem.RunId;
        _totalBytes = workItem.FileSizeBytes;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(runCt, globalCt);
        var ct = linkedCts.Token;

        // Seeds the token cache so the first part cycle doesn't need to fetch a token.
        var token = await GetOrRefreshTokenAsync(ct);
        if (token is null)
        {
            logger.LogError("Could not obtain API token for upload of file {FileId}.", workItem.FileId);
            return;
        }

        var sessionReq = new StartUploadSessionRequest(
            FileName:              Path.GetFileName(workItem.FilePath),
            TotalBytes:            workItem.FileSizeBytes,
            ContentType:           "application/octet-stream",
            PreferredPartSizeBytes: 67_108_864L,
            ChecksumAlgorithm:     UploadChecksumAlgorithms.Sha256);

        var session = await sessionClient.StartOrResumeSessionAsync(
            baseUri, token, workItem.RunId, workItem.FileId, sessionReq, ct);

        if (session is null)
        {
            logger.LogError(
                "Failed to start upload session for file {FileId} run {RunId} path {FilePath}.",
                workItem.FileId, workItem.RunId, workItem.FilePath);
            return;
        }

        logger.LogInformation(
            "Upload session {SessionId}: {TotalParts} parts of {PartSize} MB each for file {FileId}.",
            session.UploadSessionId, session.TotalParts, session.PartSizeBytes / 1_048_576, workItem.FileId);

        var checkpoint = await checkpointStore.LoadAsync(workItem.RunId, workItem.FileId, ct)
                         ?? new UploadCheckpoint
                         {
                             RunId           = workItem.RunId,
                             FileId          = workItem.FileId,
                             UploadSessionId = session.UploadSessionId,
                             FilePath        = workItem.FilePath,
                             FileName        = Path.GetFileName(workItem.FilePath),
                             FileSizeBytes   = workItem.FileSizeBytes,
                             PartSizeBytes   = session.PartSizeBytes,
                         };

        // Discard stale part ETags when the S3 session changed (e.g. after stop+resume).
        // Old ETags are invalid for the new session - merging them would make the agent
        // think all parts are done and call CompleteMultipartUpload with wrong ETags.
        // Check both the DB session GUID and the underlying S3 upload ID: a new S3 upload
        // can be created for the same DB session (same GUID) when a stopped run resumes.
        if (checkpoint.UploadSessionId != session.UploadSessionId
            || (session.ProviderUploadId is not null && checkpoint.ProviderUploadId != session.ProviderUploadId))
            checkpoint.CompletedParts = [];
        checkpoint.ProviderUploadId = session.ProviderUploadId;

        var serverCompleted = session.CompletedParts.ToDictionary(p => p.PartNumber, p => p.ETag);
        var localCompleted  = checkpoint.CompletedParts.ToDictionary(p => p.PartNumber, p => p.ETag);

        var allCompleted = new Dictionary<int, string>(localCompleted);
        foreach (var (pn, etag) in serverCompleted)
            allCompleted[pn] = etag;

        checkpoint.CompletedParts   = allCompleted.Select(kv => new CheckpointPartDto { PartNumber = kv.Key, ETag = kv.Value }).ToArray();
        checkpoint.UploadSessionId  = session.UploadSessionId;
        checkpoint.ProviderUploadId = session.ProviderUploadId;
        checkpoint.PartSizeBytes    = session.PartSizeBytes;

        // Seed the completed bytes from already-uploaded parts so GetUploadedBytes() is accurate from the start.
        // Each part counts at its real length: the last part is usually shorter (BUG-17(b)).
        var seedBytes = allCompleted.Keys.Sum(pn =>
            Math.Clamp(workItem.FileSizeBytes - (long)(pn - 1) * session.PartSizeBytes, 0, session.PartSizeBytes));
        progress.SeedCompletedBytes(seedBytes);

        var totalParts   = session.TotalParts;
        var missingParts = Enumerable.Range(1, totalParts).Where(p => !allCompleted.ContainsKey(p)).ToList();

        if (missingParts.Count == 0)
        {
            logger.LogInformation(
                "All {TotalParts} parts already completed for file {FileId}. Completing session.",
                totalParts, workItem.FileId);
        }
        else
        {
            logger.LogInformation(
                "Uploading {Missing}/{Total} missing parts for file {FileId}.",
                missingParts.Count, totalParts, workItem.FileId);

            // Batch-sign all missing parts in a single API call before starting concurrent
            // uploads, eliminating per-part sign latency while a concurrency slot is held.
            // A checksummed session (FUN-01) signs each part with its SHA-256, so each part is
            // hashed and signed just before its upload instead.
            var signedUrlCache = TapeUploadPartUploader.IsChecksummed(session)
                ? new ConcurrentDictionary<int, SignedPartDto>()
                : await signer.BatchSignPartsAsync(session, workItem, missingParts, ct);

            var perFileSemaphore = new SemaphoreSlim(maxConcurrentPartsPerFile);
            var partTasks = missingParts
                .Select(partNumber => partUploader.UploadPartWithRetryAsync(
                    workItem, session, partNumber, checkpoint, allCompleted,
                    signedUrlCache, perFileSemaphore, ct))
                .ToList();

            try
            {
                await Task.WhenAll(partTasks);
            }
            catch (OperationCanceledException) when (runCt.IsCancellationRequested && !globalCt.IsCancellationRequested)
            {
                logger.LogInformation("Upload for file {FileId} stopped by run cancellation. Aborting session.", workItem.FileId);
                await AbortSessionSilentlyAsync(session.UploadSessionId, workItem.FileId);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var failedCount = partTasks.Count(t => t.IsFaulted);
                logger.LogError(ex,
                    "Upload failed: {Failed}/{Total} part task(s) faulted for file {FileId}.",
                    failedCount, partTasks.Count, workItem.FileId);

                // Tell the server so the record shows Failed instead of staying Uploading.
                var reportToken = await GetOrRefreshTokenAsync(CancellationToken.None);
                if (reportToken is not null)
                {
                    await sessionClient.ReportFailedAsync(
                        baseUri, reportToken, session.UploadSessionId,
                        new FailUploadRequest("PartUploadFailed", ex.Message),
                        CancellationToken.None);
                }
                return;
            }

            // Defensive check: all part tasks completed without throwing but allCompleted
            // is short - indicates a logic bug rather than a transient failure.
            if (allCompleted.Count != totalParts)
            {
                logger.LogError(
                    "Upload incomplete after WhenAll: {Completed}/{Total} parts for file {FileId}. " +
                    "This is a bug - some part tasks succeeded without recording completion.",
                    allCompleted.Count, totalParts, workItem.FileId);
                return;
            }
        }

        var finalToken = await GetOrRefreshTokenAsync(ct) ?? token;
        var result = await sessionClient.CompleteSessionAsync(baseUri, finalToken, session.UploadSessionId, ct);
        if (result is not null)
        {
            logger.LogInformation(
                "Upload completed for file {FileId}. Object: {ObjectKey} Size: {Size} bytes.",
                workItem.FileId, result.ObjectKey, result.TotalBytes);
            checkpointStore.Delete(workItem.RunId, workItem.FileId);
        }
        else
        {
            logger.LogError("CompleteSession call failed for upload session {SessionId}.", session.UploadSessionId);
        }

        _done = true;
    }

    private async Task AbortSessionSilentlyAsync(Guid uploadSessionId, Guid fileId)
    {
        try
        {
            var token = await GetOrRefreshTokenAsync(CancellationToken.None);
            if (token is not null)
                await sessionClient.AbortSessionAsync(baseUri, token, uploadSessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to abort upload session for file {FileId}.", fileId);
        }
    }

    // One token for all files of this agent (AgentTokenCache).
    private Task<string?> GetOrRefreshTokenAsync(CancellationToken ct) => tokens.GetAsync(ct);
}
