using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.Contracts;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Obtains the pre-signed part URLs of an upload session: all missing parts in one call up front,
/// and a single part again when its URL is missing or close to expiry.
/// Takes the multipart uploader's logger so the log category stays the same.
/// </summary>
internal sealed class TapeUploadPartSigner(
    Uri baseUri,
    AgentTokenCache tokens,
    AgentTapeUploadSessionApiClient sessionClient,
    ILogger logger)
{
    // Pre-signed URLs are batch-obtained before the upload loop starts, eliminating
    // one API round-trip per part while a concurrency slot is held.
    // ConcurrentDictionary because multiple part tasks access it simultaneously.
    private static readonly TimeSpan SignedUrlRefreshBuffer = TimeSpan.FromMinutes(5);

    public async Task<ConcurrentDictionary<int, SignedPartDto>> BatchSignPartsAsync(
        StartUploadSessionResponse session,
        UploadWorkItem workItem,
        List<int> partNumbers,
        CancellationToken ct)
    {
        var cache = new ConcurrentDictionary<int, SignedPartDto>();

        var currentToken = await GetOrRefreshTokenAsync(ct);
        if (currentToken is null) return cache;

        var partsToSign = partNumbers
            .Select(pn =>
            {
                var offset = (long)(pn - 1) * session.PartSizeBytes;
                var length = Math.Min(session.PartSizeBytes, workItem.FileSizeBytes - offset);
                return new PartToSignDto(pn, offset, length);
            })
            .ToArray();

        var signResp = await sessionClient.SignPartsAsync(
            baseUri, currentToken, session.UploadSessionId,
            new SignPartsRequest(partsToSign),
            ct);

        if (signResp is null)
        {
            logger.LogWarning(
                "Batch sign failed for session {SessionId}. Parts will be signed individually on demand.",
                session.UploadSessionId);
            return cache;
        }

        foreach (var part in signResp.Parts)
            cache[part.PartNumber] = part;

        logger.LogDebug(
            "Batch-signed {Count} parts for file {FileId}.",
            signResp.Parts.Length, workItem.FileId);

        return cache;
    }

    public async Task<SignedPartDto?> GetOrRefreshSignedUrlAsync(
        Guid uploadSessionId,
        int partNumber,
        long offset,
        long length,
        string? checksumSha256,
        ConcurrentDictionary<int, SignedPartDto> cache,
        CancellationToken ct)
    {
        if (cache.TryGetValue(partNumber, out var cached) &&
            cached.ExpiresAt - DateTimeOffset.UtcNow > SignedUrlRefreshBuffer)
            return cached;

        var currentToken = await GetOrRefreshTokenAsync(ct);
        if (currentToken is null) return null;

        var resp = await sessionClient.SignPartsAsync(
            baseUri, currentToken, uploadSessionId,
            new SignPartsRequest([new PartToSignDto(partNumber, offset, length, checksumSha256)]),
            ct);

        if (resp is null || resp.Parts.Length == 0)
        {
            logger.LogWarning("Failed to sign part {Part} for session {SessionId}.", partNumber, uploadSessionId);
            return null;
        }

        cache[partNumber] = resp.Parts[0];
        return resp.Parts[0];
    }

    // One token for all files of this agent (AgentTokenCache).
    private Task<string?> GetOrRefreshTokenAsync(CancellationToken ct) => tokens.GetAsync(ct);
}
