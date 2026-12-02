using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Holds a clone's tape read between blocks while the cache disk has less than
/// <paramref name="pauseBelowBytes"/> free, and lets it go on once the free space is back above that
/// plus <see cref="ResumeMarginBytes"/> (FUN-02). Uploaded files are not deleted (BUG-03), so space
/// comes back when the operator frees it. The tape keeps its position while the read is held.
/// Used as <c>TapeToImageRequest.ReadGate</c>, which the clone awaits from one thread before each read.
/// </summary>
internal sealed class CacheSpaceGate(
    string directory,
    long pauseBelowBytes,
    Func<string?, Task> onPausedChanged,
    ILogger logger,
    Func<string, long?> freeBytes,
    TimeSpan checkInterval,
    TimeSpan pollInterval)
{
    public const long ResumeMarginBytes = 1_073_741_824L;

    private long _nextCheckAt;

    public bool IsPaused { get; private set; }

    public async ValueTask WaitAsync(CancellationToken ct)
    {
        if (pauseBelowBytes <= 0)
            return;

        // Called once per block: look at the disk only every checkInterval.
        var now = Environment.TickCount64;
        if (now < _nextCheckAt)
            return;
        _nextCheckAt = now + (long)checkInterval.TotalMilliseconds;

        var free = freeBytes(directory);
        if (free is null || free >= pauseBelowBytes)
            return;

        IsPaused = true;
        logger.LogWarning(
            "Cache {Directory} has {Free} bytes free, below {Threshold}; holding the tape read until space is freed.",
            directory, free, pauseBelowBytes);
        await onPausedChanged(TapeRunPauseReasons.CacheLow);

        try
        {
            while (true)
            {
                await Task.Delay(pollInterval, ct);
                free = freeBytes(directory);
                if (free is null || free >= pauseBelowBytes + ResumeMarginBytes)
                    break;
            }
        }
        finally
        {
            IsPaused = false;
        }

        logger.LogInformation("Cache {Directory} has {Free} bytes free again; reading the tape.", directory, free);
        await onPausedChanged(null);
    }
}
