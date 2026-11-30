using System.Net.Http.Json;
using System.Text.Json;
using MezzoRecovery.Agent.Contracts;

namespace MezzoRecovery.Agent.Api;

/// <summary>Thrown when the API rejects agent credentials with HTTP 401.</summary>
public sealed class AgentAuthException(string message) : Exception(message);

public sealed class AgentApiClient(HttpClient http)
{
    public async Task<AgentEnrollResponse?> EnrollAsync(
        Uri baseUri,
        AgentEnrollRequest request,
        CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/agent/enroll"))
        {
            Content = JsonContent.Create(request, AgentProtocolJsonContext.Default.AgentEnrollRequest),
        };
        using var resp = await http.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode)
            return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, AgentProtocolJsonContext.Default.AgentEnrollResponse, ct);
    }

    public async Task<AgentTokenResponse?> GetTokenAsync(Uri baseUri, AgentTokenRequest request, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/agent/token"))
        {
            Content = JsonContent.Create(request, AgentProtocolJsonContext.Default.AgentTokenRequest),
        };
        using var resp = await http.SendAsync(msg, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new AgentAuthException("Agent credentials rejected (401). Agent may be revoked, disabled, or have invalid credentials. Stop the agent service and re-enroll.");
        if (!resp.IsSuccessStatusCode)
            return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, AgentProtocolJsonContext.Default.AgentTokenResponse, ct);
    }

    public async Task<PendingUploadItem[]?> GetPendingUploadsAsync(
        Uri baseUri, string bearerToken, CancellationToken ct, Guid? runId = null)
    {
        var url = runId.HasValue
            ? $"api/agent/tape/uploads/pending?runId={runId:D}"
            : "api/agent/tape/uploads/pending";
        using var msg = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, url));
        msg.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await http.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode)
            return null;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, AgentProtocolJsonContext.Default.PendingUploadItemArray, ct);
    }

    /// <summary>Fails a file's upload without a session, for example when its local file is gone (BUG-11).</summary>
    public async Task<bool> ReportFileUploadFailedAsync(
        Uri baseUri, string bearerToken, Guid runId, Guid fileId, FailUploadRequest request, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Post,
            new Uri(baseUri, $"api/agent/tape/runs/{runId:D}/files/{fileId:D}/upload-failed"))
        {
            Content = JsonContent.Create(request, AgentProtocolJsonContext.Default.FailUploadRequest),
        };
        msg.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await http.SendAsync(msg, ct);
        return resp.IsSuccessStatusCode;
    }
}
