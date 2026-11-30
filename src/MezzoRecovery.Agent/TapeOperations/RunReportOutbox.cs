using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Run completion reports, kept until the Api confirms them (BUG-04). A report is written to a file
/// first, then sent with InvokeAsync, which waits for the server. One that fails to send stays queued
/// and goes out after the next connect or reconnect, before the active-operations snapshot, so the
/// Api learns the outcome before it reconciles, or with the next heartbeat. The Api ignores a report for a run already finished,
/// so a report sent twice is harmless.
/// </summary>
public sealed class RunReportOutbox(ILogger<RunReportOutbox> logger)
{
    public const string FileName = "run-reports.jsonl";

    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    // The Api answers a run it does not know or own without an error, so a HubException is a server
    // fault, often transient. A report that keeps failing is dropped so it cannot block the queue.
    private const int MaxServerErrors = 5;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly List<TapeRunCompletedReport> _pending = [];
    private readonly Dictionary<Guid, int> _serverErrors = [];
    private string? _path;

    public int PendingCount => _pending.Count;

    /// <summary>Keeps reports in <paramref name="directory"/> and loads any left by a previous agent process.</summary>
    public void Load(string directory)
    {
        _lock.Wait();
        try
        {
            _path = Path.Combine(directory, FileName);
            if (!File.Exists(_path)) return;

            foreach (var line in File.ReadLines(_path).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                try
                {
                    var report = JsonSerializer.Deserialize(line, AgentProtocolJsonContext.Default.TapeRunCompletedReport);
                    if (report is not null && _pending.All(p => p.RunId != report.RunId))
                        _pending.Add(report);
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Skipping an unreadable run report in {Path}.", _path);
                }
            }

            if (_pending.Count > 0)
                logger.LogInformation("{Count} run report(s) from before the restart are waiting to be sent.", _pending.Count);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not read pending run reports from {Path}.", _path);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Queues the report and tries to send everything queued.</summary>
    public async Task SendAsync(HubConnection hub, TapeRunCompletedReport report)
    {
        await _lock.WaitAsync();
        try
        {
            _pending.RemoveAll(p => p.RunId == report.RunId);
            _pending.Add(report);
            Save();
        }
        finally
        {
            _lock.Release();
        }

        await FlushAsync(hub);
    }

    /// <summary>Sends queued reports in order until one fails; the rest wait for the next flush.</summary>
    public async Task FlushAsync(HubConnection hub)
    {
        await _lock.WaitAsync();
        try
        {
            while (_pending.Count > 0 && hub.State == HubConnectionState.Connected)
            {
                var report = _pending[0];
                try
                {
                    using var timeout = new CancellationTokenSource(SendTimeout);
                    await hub.InvokeAsync(AgentHubMethods.ReportTapeRunCompleted, report, timeout.Token);
                }
                catch (HubException ex)
                {
                    var errors = _serverErrors[report.RunId] = _serverErrors.GetValueOrDefault(report.RunId) + 1;
                    if (errors < MaxServerErrors)
                    {
                        logger.LogWarning(ex, "The Api failed on the completion report of run {RunId} ({Errors} of {Max}); it is sent again with the next heartbeat.",
                            report.RunId, errors, MaxServerErrors);
                        return;
                    }

                    logger.LogError(ex, "The Api failed on the completion report of run {RunId} {Max} times; dropping it.", report.RunId, MaxServerErrors);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Completion report of run {RunId} not delivered; it is sent after the next reconnect.", report.RunId);
                    return;
                }

                _pending.RemoveAt(0);
                _serverErrors.Remove(report.RunId);
                Save();
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    // Writes the queue to a temporary file and moves it over the old one, so a crash leaves one or the other.
    private void Save()
    {
        if (_path is null) return;
        try
        {
            if (_pending.Count == 0)
            {
                File.Delete(_path);
                return;
            }

            var temp = _path + ".tmp";
            File.WriteAllLines(temp, _pending.Select(r => JsonSerializer.Serialize(r, AgentProtocolJsonContext.Default.TapeRunCompletedReport)));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not save pending run reports to {Path}; they are kept in memory only.", _path);
        }
    }
}
