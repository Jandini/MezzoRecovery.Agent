using System.Collections.Concurrent;

namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>
/// Byte and throughput counters of one file upload.
///
/// Progress model:
///   GetUploadedBytes()          = completed-part bytes + bytes currently in-flight across all active part PUTs
///   ComputeThroughputSnapshot() = interval-based EWMA throughput; call from heartbeat timer (~1 s)
/// </summary>
internal sealed class TapeUploadProgress
{
    // Bytes from fully completed parts.
    private long _completedBytes;

    // Bytes uploaded in the CURRENT attempt for each in-flight part.
    // Key = partNumber (1-based). Reset to 0 at the start of each retry attempt.
    private readonly ConcurrentDictionary<int, long> _partAttemptBytes = new();

    // Accumulates bytes from ProgressStream callbacks between heartbeat snapshots.
    private long _bytesInCurrentInterval;
    private long _lastIntervalTickMs = Environment.TickCount64;

    // EWMA-smoothed throughput in bytes/second.
    // Written from part tasks and the heartbeat thread; use Interlocked for memory-fence correctness.
    private long _smoothedThroughput;

    /// <summary>
    /// Bytes uploaded so far: completed parts plus bytes actively streaming through open PUT requests.
    /// Safe to call from any thread.
    /// </summary>
    public long GetUploadedBytes()
    {
        var inFlight = 0L;
        foreach (var v in _partAttemptBytes.Values) inFlight += v;
        return Interlocked.Read(ref _completedBytes) + inFlight;
    }

    /// <summary>
    /// Computes current EWMA throughput from bytes accumulated since the last call.
    /// Must be called by ONE thread only (the heartbeat timer). Returns null when
    /// no data has flowed recently.
    /// </summary>
    public long? ComputeThroughputSnapshot()
    {
        var now        = Environment.TickCount64;
        var elapsedMs  = Math.Max(100L, now - _lastIntervalTickMs);
        _lastIntervalTickMs = now;

        var bytes       = Interlocked.Exchange(ref _bytesInCurrentInterval, 0);
        var instantRate = bytes * 1000L / elapsedMs;

        var smoothed = (long)(Interlocked.Read(ref _smoothedThroughput) * 0.7 + instantRate * 0.3);
        Interlocked.Exchange(ref _smoothedThroughput, smoothed);

        return smoothed > 100 ? smoothed : null;
    }

    /// <summary>Counts the parts a resumed session already holds.</summary>
    public void SeedCompletedBytes(long bytes) => Interlocked.Exchange(ref _completedBytes, bytes);

    /// <summary>Zeroes the in-flight bytes of a part: at the start of an attempt and after a failed one.</summary>
    public void ResetPartAttempt(int partNumber) => _partAttemptBytes[partNumber] = 0;

    /// <summary>Records a network read of <paramref name="bytesRead"/> bytes within the current attempt.</summary>
    public void ReportPartAttemptBytes(int partNumber, long attemptBytes, int bytesRead)
    {
        _partAttemptBytes[partNumber] = attemptBytes;
        Interlocked.Add(ref _bytesInCurrentInterval, bytesRead);
    }

    /// <summary>Drops the in-flight bytes of a part that was cancelled.</summary>
    public void RemovePartAttempt(int partNumber) => _partAttemptBytes.TryRemove(partNumber, out _);

    /// <summary>Moves a part's bytes from in-flight to completed.</summary>
    public void CompletePart(int partNumber, long length)
    {
        _partAttemptBytes.TryRemove(partNumber, out _);
        Interlocked.Add(ref _completedBytes, length);
    }

    /// <summary>Blends a finished part's rate into the EWMA so the heartbeat starts from a good value.</summary>
    public void BlendPartThroughput(long partThroughput) =>
        Interlocked.Exchange(ref _smoothedThroughput,
            (long)(Interlocked.Read(ref _smoothedThroughput) * 0.7 + partThroughput * 0.3));
}
