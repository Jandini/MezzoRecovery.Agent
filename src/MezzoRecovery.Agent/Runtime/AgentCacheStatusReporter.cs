using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Runtime;

/// <summary>
/// Holds the tape cache directory the Api configured and reports its free space.
/// Logs under the connection loop's category, as it did when this was part of the loop.
/// </summary>
public sealed class AgentCacheStatusReporter(ILogger<AgentConnectionLoop> logger)
{
    private volatile string? _tapeCacheDirectory = AgentPaths.DefaultCacheDirectory;

    public string? TapeCacheDirectory
    {
        get => _tapeCacheDirectory;
        set => _tapeCacheDirectory = value;
    }

    public async Task ReportCacheStatusAsync(HubConnection hub, CancellationToken ct)
    {
        try
        {
            var (freeBytes, error) = ProbeDirectory(_tapeCacheDirectory);
            await hub.InvokeAsync(AgentHubMethods.ReportCacheStatus, freeBytes, error, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Cache status report failed.");
        }
    }

    internal static (long? FreeBytes, string? Error) ProbeDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return (null, null);
        try
        {
            Directory.CreateDirectory(path);
            var fullPath = Path.GetFullPath(path);
            var drive = DriveInfo.GetDrives()
                .Where(d =>
                {
                    var name = d.Name.TrimEnd(Path.DirectorySeparatorChar);
                    return fullPath.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                           || fullPath == name;
                })
                .OrderByDescending(d => d.Name.Length)
                .FirstOrDefault();
            return drive is not null
                ? (drive.AvailableFreeSpace, null)
                : (null, $"No mounted drive found for path: {fullPath}");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }
}
