using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.Contracts;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Uploads one part of a file: hashes it for a checksummed session, PUTs it to its signed URL with
/// retry and stall detection, confirms it with the Api and saves the checkpoint.
/// Takes the multipart uploader's logger so the log category stays the same.
/// </summary>
internal sealed class TapeUploadPartUploader(
    Uri baseUri,
    AgentTokenCache tokens,
    AgentTapeUploadSessionApiClient sessionClient,
    TapeUploadCheckpointStore checkpointStore,
    TapeUploadPartSigner signer,
    TapeUploadProgress progress,
    SemaphoreSlim globalPartSemaphore,
    HttpClient partUploadHttpClient,
    ILogger logger)
{
    private const int MaxPartRetries = 10;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(120);

    public async Task UploadPartWithRetryAsync(
        UploadWorkItem workItem,
        StartUploadSessionResponse session,
        int partNumber,
        UploadCheckpoint checkpoint,
        Dictionary<int, string> allCompleted,
        ConcurrentDictionary<int, SignedPartDto> signedUrlCache,
        SemaphoreSlim perFileSemaphore,
        CancellationToken ct)
    {
        await perFileSemaphore.WaitAsync(ct);
        await globalPartSemaphore.WaitAsync(ct);
        try
        {
            var offset = (long)(partNumber - 1) * session.PartSizeBytes;
            var length = Math.Min(session.PartSizeBytes, workItem.FileSizeBytes - offset);
            // Storage checks the part against this before it keeps it (FUN-01).
            var checksum = IsChecksummed(session)
                ? await HashPartAsync(workItem.FilePath, offset, length, ct)
                : null;

            for (int attempt = 1; attempt <= MaxPartRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                // Reset in-flight counter for this attempt (covers retries too).
                progress.ResetPartAttempt(partNumber);
                long attemptBytes = 0;

                // Sliding-window stall CTS: each byte arrival resets the deadline to StallTimeout
                // from now, so a slow-but-active upload is never cancelled - only genuine silence
                // (no bytes for StallTimeout) triggers the stall path.
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stallCts.CancelAfter(StallTimeout);

                // Callback: called by ProgressStream on every network read.
                // Updates per-part in-flight bytes, the interval accumulator, and extends
                // the stall deadline so the timer only fires on true silence.
                void OnBytes(int n)
                {
                    attemptBytes += n;
                    progress.ReportPartAttemptBytes(partNumber, attemptBytes, n);
                    stallCts.CancelAfter(StallTimeout);
                }

                // Resolve signed URL before each attempt. Uses the batch-signed cache;
                // re-signs on-demand only if the cached URL is near expiry or missing.
                var signedPart = await signer.GetOrRefreshSignedUrlAsync(
                    session.UploadSessionId, partNumber, offset, length, checksum, signedUrlCache, ct);

                if (signedPart is null)
                {
                    progress.ResetPartAttempt(partNumber);
                    if (attempt < MaxPartRetries)
                    {
                        var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempt)) * (0.8 + Random.Shared.NextDouble() * 0.4));
                        logger.LogWarning(
                            "Part {Part} of file {FileId}: could not obtain signed URL on attempt {Attempt}/{Max}. Retrying in {Delay}s.",
                            partNumber, workItem.FileId, attempt, MaxPartRetries, delay.TotalSeconds);
                        await Task.Delay(delay, ct);
                    }
                    continue;
                }

                try
                {
                    var partStartMs = Environment.TickCount64;
                    var etag = await UploadPartOnceAsync(
                        workItem, partNumber, offset, length, signedPart.UploadUrl, checksum, OnBytes, stallCts.Token, ct);

                    if (etag is null)
                    {
                        progress.ResetPartAttempt(partNumber);
                        // Evict the cached URL on PUT failure - a 403 may mean the URL expired.
                        signedUrlCache.TryRemove(partNumber, out _);
                        if (attempt < MaxPartRetries)
                        {
                            var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempt)) * (0.8 + Random.Shared.NextDouble() * 0.4));
                            logger.LogWarning(
                                "Part {Part} of file {FileId} failed attempt {Attempt}/{Max}. Retrying in {Delay}s.",
                                partNumber, workItem.FileId, attempt, MaxPartRetries, delay.TotalSeconds);
                            await Task.Delay(delay, ct);
                        }
                        continue;
                    }

                    var currentToken = await GetOrRefreshTokenAsync(ct);
                    var partConfirmed = await sessionClient.CompletePartAsync(
                        baseUri, currentToken ?? string.Empty, session.UploadSessionId, partNumber,
                        new CompletePartRequest(etag, length, checksum), ct);

                    if (!partConfirmed)
                    {
                        progress.ResetPartAttempt(partNumber);
                        signedUrlCache.TryRemove(partNumber, out _);
                        if (attempt < MaxPartRetries)
                        {
                            var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempt)) * (0.8 + Random.Shared.NextDouble() * 0.4));
                            logger.LogWarning(
                                "Part {Part} of file {FileId}: CompletePartAsync failed on attempt {Attempt}/{Max}. Retrying in {Delay:F0}s.",
                                partNumber, workItem.FileId, attempt, MaxPartRetries, delay.TotalSeconds);
                            await Task.Delay(delay, ct);
                        }
                        continue;
                    }

                    // Move bytes from in-flight → completed.
                    progress.CompletePart(partNumber, length);

                    // Per-part throughput for the immediate push (excludes signing overhead
                    // on large parts, which is negligible).
                    var partElapsedSec = Math.Max(0.001, (Environment.TickCount64 - partStartMs) / 1000.0);
                    var partThroughput = (long)(length / partElapsedSec);

                    // Blend into the EWMA so the heartbeat starts from a good value.
                    progress.BlendPartThroughput(partThroughput);

                    // Save checkpoint.
                    allCompleted[partNumber] = etag;
                    checkpoint.CompletedParts = allCompleted
                        .Select(kv => new CheckpointPartDto { PartNumber = kv.Key, ETag = kv.Value })
                        .ToArray();
                    await checkpointStore.SaveAsync(checkpoint, ct);

                    logger.LogDebug(
                        "Part {Part}/{Total} completed for file {FileId}. ETag: {ETag}",
                        partNumber, session.TotalParts, workItem.FileId, etag);

                    return;
                }
                catch (OperationCanceledException)
                {
                    progress.RemovePartAttempt(partNumber);
                    throw;
                }
                catch (Exception ex)
                {
                    progress.ResetPartAttempt(partNumber);
                    logger.LogWarning(ex,
                        "Part {Part} of file {FileId} threw on attempt {Attempt}/{Max}.",
                        partNumber, workItem.FileId, attempt, MaxPartRetries);

                    if (attempt >= MaxPartRetries)
                        throw;

                    var delay = TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempt)) * (0.8 + Random.Shared.NextDouble() * 0.4));
                    await Task.Delay(delay, ct);
                }
            }
        }
        finally
        {
            globalPartSemaphore.Release();
            perFileSemaphore.Release();
        }
    }

    private async Task<string?> UploadPartOnceAsync(
        UploadWorkItem workItem,
        int partNumber,
        long offset,
        long length,
        string uploadUrl,
        string? checksumSha256,
        Action<int> onBytesRead,
        CancellationToken stallToken,
        CancellationToken ct)
    {
        await using var fs = new FileStream(
            workItem.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65536, options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        fs.Seek(offset, SeekOrigin.Begin);

        // ProgressStream reports each read to the caller so in-flight bytes stay current.
        // The caller's OnBytes callback also resets stallToken's deadline on every read,
        // so the token only fires when no bytes have moved for StallTimeout.
        using var progress = new ProgressStream(fs, length, onBytesRead);

        var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl);
        request.Content = new StreamContent(progress);
        request.Content.Headers.ContentLength = length;
        request.Content.Headers.ContentType   = new MediaTypeHeaderValue("application/octet-stream");
        // Sent only when the URL was signed with it; storage then refuses a part whose bytes differ.
        if (checksumSha256 is not null && uploadUrl.Contains(ChecksumHeader, StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation(ChecksumHeader, checksumSha256);

        try
        {
            using var response = await partUploadHttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, stallToken);

            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                var body = await response.Content.ReadAsStringAsync(stallToken);
                logger.LogWarning(
                    "Part {Part} of file {FileId} PUT returned 403. MinIO error: {Body}",
                    partNumber, workItem.FileId, body);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(stallToken);
                logger.LogWarning(
                    "Part {Part} of file {FileId} PUT returned {StatusCode}. Body: {Body}",
                    partNumber, workItem.FileId, (int)response.StatusCode, body);
                return null;
            }

            var rawEtag = response.Headers.ETag?.Tag
                          ?? (response.Headers.TryGetValues("ETag", out var vals) ? vals.FirstOrDefault() : null);
            // S3 CompleteMultipartUpload requires quoted ETags (e.g. "\"abc123\"").
            // Some S3-compatible providers return the value without surrounding quotes; normalise here.
            var etag = rawEtag is not null && !rawEtag.StartsWith('"')
                ? $"\"{rawEtag}\""
                : rawEtag;
            return etag;
        }
        catch (OperationCanceledException) when (stallToken.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Part {Part} upload stalled (no data for {Timeout}s).", partNumber, StallTimeout.TotalSeconds);
            return null;
        }
        catch (HttpRequestException hre) when (hre.InnerException is System.Security.Authentication.AuthenticationException)
        {
            logger.LogError(
                "TLS handshake failed uploading part {Part} of file {FileId} to {Scheme}://{Host}. " +
                "Verify that TapeObjectStorage:PublicEndpoint uses the correct scheme (http vs https).",
                partNumber, workItem.FileId,
                request.RequestUri?.Scheme, request.RequestUri?.Host);
            throw;
        }
    }

    // One token for all files of this agent (AgentTokenCache).
    private Task<string?> GetOrRefreshTokenAsync(CancellationToken ct) => tokens.GetAsync(ct);

    private const string ChecksumHeader = "x-amz-checksum-sha256";

    internal static bool IsChecksummed(StartUploadSessionResponse session) =>
        session.ChecksumAlgorithm == UploadChecksumAlgorithms.Sha256;

    /// <summary>Base64 SHA-256 of one part of the file, as S3 expects in <c>x-amz-checksum-sha256</c>.</summary>
    internal static async Task<string> HashPartAsync(string path, long offset, long length, CancellationToken ct)
    {
        await using var fs = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1 << 20, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        fs.Seek(offset, SeekOrigin.Begin);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        var left = length;
        while (left > 0)
        {
            var read = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
            if (read == 0)
                throw new EndOfStreamException($"{path} ended before part offset {offset} + {length}.");
            hash.AppendData(buffer, 0, read);
            left -= read;
        }
        return Convert.ToBase64String(hash.GetHashAndReset());
    }
}
