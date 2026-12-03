using System.Text.Json.Serialization.Metadata;
using System.Reflection;
using MezzoRecovery.Agent.Api;
using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Devices;
using MezzoRecovery.Agent.Identity;
using MezzoRecovery.Agent.TapeOperations;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MezzoRecovery.Agent.Runtime;

public sealed class AgentConnectionLoop(
    string configPath,
    string credentialPath,
    DeviceReportPublisher reportPublisher,
    TapeDeviceStatusPoller statusPoller,
    DeviceDiscoveryOptions discoveryOptions,
    RunReportOutbox runReports,
    TapeFileHasher fileHasher,
    TapeFileUploader fileUploader,
    AgentCacheStatusReporter cacheStatus,
    ScsiTapeRescanner scsiRescanner,
    AgentCommandHandlers commandHandlers,
    AgentReconnectResume resume,
    ILogger? logger = null)
{
    /// <summary>Every hub payload type, protocol and agent-local. Native AOT has no reflection fallback.</summary>
    internal static readonly IJsonTypeInfoResolver HubJsonResolver =
        JsonTypeInfoResolver.Combine(AgentProtocolJsonContext.Default, AgentJsonContext.Default);

    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    public async Task RunAsync(CancellationToken ct)
    {
        using var _lock = new ProcessLock(AgentPaths.DefaultLockPath);

        var cfg = await AgentConfigLoader.LoadAsync(configPath, ct);
        runReports.Load(Path.GetDirectoryName(Path.GetFullPath(credentialPath))!);
        var baseUri = new Uri(cfg.ApiBaseUrl.TrimEnd('/') + "/");
        var cred = await CredentialStore.TryLoadAsync(credentialPath, ct);
        if (cred is null)
        {
            _logger.LogError("No credentials at {Path}. Run 'mra enroll' first.", credentialPath);
            return;
        }

        // Initialise the uploader with credentials (once - hub updated on each connect).
        fileUploader.Initialize(baseUri, cred.AgentId, cred.ClientSecret,
            cacheDirectory: cacheStatus.TapeCacheDirectory ?? AgentPaths.DefaultCacheDirectory);

        // Start background workers. They run for the lifetime of the process.
        ObserveWorker(fileHasher.StartAsync(ct), "hasher");
        ObserveWorker(fileUploader.StartAsync(ct), "uploader");

        AgentApiClient api = null!;
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                     ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                     ?? "0.0.0";
        var hostname = Environment.MachineName;
        var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
        var hubUri = new Uri(baseUri, AgentHubMethods.HubPath.TrimStart('/'));
        var info = new AgentRuntimeInfo(baseUri, cred, hostname, os, arch, version);

        var failureBackoff = TimeSpan.FromSeconds(2);
        const int maxFailureBackoffSeconds = 120;

        while (!ct.IsCancellationRequested)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            api = new AgentApiClient(http);
            HubConnection? hub = null;
            try
            {
                hub = new HubConnectionBuilder()
                    .WithUrl(hubUri, opts =>
                    {
                        opts.AccessTokenProvider = async () =>
                        {
                            var tokenResp = await api.GetTokenAsync(
                                baseUri,
                                new AgentTokenRequest(cred.AgentId, cred.ClientSecret),
                                CancellationToken.None);
                            return tokenResp?.AccessToken;
                        };
                    })
                    .AddJsonProtocol(opts =>
                    {
                        opts.PayloadSerializerOptions.TypeInfoResolver = HubJsonResolver;
                    })
                    .WithAutomaticReconnect(new UnboundedRetryPolicy())
                    .Build();

                var reconnectAttempts = 0;

                hub.Reconnecting += error =>
                {
                    var attempt = Interlocked.Increment(ref reconnectAttempts);
                    _logger.LogWarning(error, "SignalR reconnecting (attempt {Attempt}).", attempt);
                    return Task.CompletedTask;
                };
                hub.Reconnected += async connectionId =>
                {
                    Interlocked.Exchange(ref reconnectAttempts, 0);
                    _logger.LogInformation("SignalR reconnected (ConnectionId={Id}). Re-registering with server.", connectionId);
                    await resume.ResumeAfterReconnectAsync(hub!, info);
                };

                commandHandlers.Register(hub, info, ct);

                var disconnectTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hub.Closed += _ =>
                {
                    disconnectTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                await hub.StartAsync(ct);
                failureBackoff = TimeSpan.FromSeconds(2);

                // Wire hub reference into background workers immediately after connect.
                fileHasher.SetHub(hub);
                fileUploader.SetHub(hub);

                _logger.LogInformation("Connected to MezzoRecovery (agent {AgentId}).", cred.AgentId);
                await hub.InvokeAsync(AgentHubMethods.RegisterRuntime, hostname, os, arch, version, ct);
                await cacheStatus.ReportCacheStatusAsync(hub, ct);
                await reportPublisher.PublishFullDiscoveryAsync(hub, ct);
                // Completion reports that did not get through go first, so the Api has the outcome
                // before it reconciles the runs against the active operations (BUG-04).
                await runReports.FlushAsync(hub);
                await reportPublisher.PublishActiveOperationsAsync(hub, ct);
                await resume.ResumePendingUploadsAsync(baseUri, cred, ct);
                var startupRescan = RescanOnStartupAsync(hub, ct);

                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var heartbeatTask = HeartbeatLoopAsync(hub, hostname, os, arch, version, heartbeatCts.Token);
                var deviceRefreshTask = discoveryOptions.Enabled
                    ? DeviceRefreshLoopAsync(hub, heartbeatCts.Token)
                    : Task.CompletedTask;
                var statusPollerTask = discoveryOptions.Enabled
                    ? statusPoller.RunAsync(hub, heartbeatCts.Token)
                    : Task.CompletedTask;

                await disconnectTcs.Task.WaitAsync(ct);

                await heartbeatCts.CancelAsync();
                try { await heartbeatTask; }
                catch (OperationCanceledException) { }
                try { await deviceRefreshTask; }
                catch (OperationCanceledException) { }
                try { await statusPollerTask; }
                catch (OperationCanceledException) { }

                await hub.StopAsync(CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (AgentAuthException ex)
            {
                // 401 from the token endpoint means credentials are invalid/revoked - not a transient
                // network error. Jump immediately to max backoff so a misconfigured agent does not
                // hammer the token endpoint every 2-4 seconds on every process restart.
                failureBackoff = TimeSpan.FromSeconds(maxFailureBackoffSeconds);
                _logger.LogError(ex, "Agent authentication rejected. Backing off {Delay}. Stop the agent and re-enroll to fix.", failureBackoff);
                try
                {
                    await Task.Delay(failureBackoff, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Agent run loop error; backing off {Delay}.", failureBackoff);
                try
                {
                    await Task.Delay(failureBackoff, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                failureBackoff = TimeSpan.FromSeconds(Math.Min(maxFailureBackoffSeconds, failureBackoff.TotalSeconds * 2));
            }
            finally
            {
                if (hub is not null)
                    await hub.DisposeAsync();
            }
        }
    }

    private async Task RescanOnStartupAsync(HubConnection hub, CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Post-startup SCSI rescan started.");
            scsiRescanner.Rescan();
            _logger.LogInformation("Post-startup SCSI scan completed. Re-discovering devices.");
            await reportPublisher.PublishFullDiscoveryAsync(hub, ct);
        }
        catch (OperationCanceledException)
        {
            // shutdown before rescan completed
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Post-startup SCSI rescan failed.");
        }
    }

    private async Task HeartbeatLoopAsync(
        HubConnection connection,
        string hostname,
        string os,
        string arch,
        string version,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                try
                {
                    await connection.InvokeAsync(AgentHubMethods.Heartbeat, hostname, os, arch, version, ct);
                    await cacheStatus.ReportCacheStatusAsync(connection, ct);
                    // Retries a completion report the Api failed on while the connection stayed up.
                    await runReports.FlushAsync(connection);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Heartbeat send failed (connection may be reconnecting).");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task DeviceRefreshLoopAsync(HubConnection connection, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(10, discoveryOptions.RefreshIntervalSeconds));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                await reportPublisher.PublishFullDiscoveryAsync(connection, ct, suppressIfUnchanged: true);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private void ObserveWorker(Task task, string name)
    {
        _ = task.ContinueWith(t =>
        {
            if (t.IsFaulted)
                _logger.LogError(t.Exception, "Background worker '{Name}' faulted unexpectedly.", name);
            else if (t.IsCanceled)
                _logger.LogDebug("Background worker '{Name}' was cancelled.", name);
        }, TaskScheduler.Default);
    }

    private sealed class UnboundedRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            var seconds = Math.Min(60.0, Math.Pow(2, retryContext.PreviousRetryCount));
            return TimeSpan.FromSeconds(seconds);
        }
    }
}
