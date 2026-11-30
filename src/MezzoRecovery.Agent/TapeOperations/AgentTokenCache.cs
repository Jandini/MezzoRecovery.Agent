using MezzoRecovery.Agent.Api;
using MezzoRecovery.Contracts.AgentProtocol;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// One agent JWT shared by every file upload, fetched again a minute before it expires. Before,
/// each file's uploader fetched its own token, one <c>api/agent/token</c> call per file, which the
/// Api's per-address token limit can reject during a run of small files.
/// </summary>
internal sealed class AgentTokenCache(AgentApiClient apiClient, Uri baseUri, Guid agentId, string clientSecret)
{
    private static readonly TimeSpan RefreshBuffer = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    /// <summary>A valid token, or null when the Api did not issue one (the caller retries later).</summary>
    public async Task<string?> GetAsync(CancellationToken ct)
    {
        if (_token is { } cached && DateTimeOffset.UtcNow < _expiresAt - RefreshBuffer)
            return cached;

        await _lock.WaitAsync(ct);
        try
        {
            if (_token is { } fresh && DateTimeOffset.UtcNow < _expiresAt - RefreshBuffer)
                return fresh;

            var resp = await apiClient.GetTokenAsync(baseUri, new AgentTokenRequest(agentId, clientSecret), ct);
            if (resp is null) return null;

            _token = resp.AccessToken;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(resp.ExpiresInSeconds);
            return _token;
        }
        finally
        {
            _lock.Release();
        }
    }
}
