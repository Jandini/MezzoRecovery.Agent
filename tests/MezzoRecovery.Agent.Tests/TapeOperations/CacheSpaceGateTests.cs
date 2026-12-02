using MezzoRecovery.Agent.TapeOperations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

/// <summary>FUN-02: a clone holds its tape read while the cache is low and goes on once space is freed.</summary>
public sealed class CacheSpaceGateTests
{
    private const long GiB = 1_073_741_824L;

    [Fact]
    public async Task EnoughSpacePassesWithoutPausing()
    {
        var changes = new List<string?>();
        var gate = Gate(5 * GiB, () => 50 * GiB, changes);

        await gate.WaitAsync(CancellationToken.None);

        Assert.Empty(changes);
    }

    [Fact]
    public async Task LowSpaceHoldsUntilFreedPastTheMargin()
    {
        var changes = new List<string?>();
        var free = 4 * GiB;
        var gate = Gate(5 * GiB, () => free, changes);

        var wait = gate.WaitAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        Assert.True(gate.IsPaused);

        // Back above the threshold but not past the margin: still held.
        free = 5 * GiB + 1;
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        free = 6 * GiB;
        await wait.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(gate.IsPaused);
        Assert.Equal([TapeRunPauseReasons.CacheLow, null], changes);
    }

    [Fact]
    public async Task CancellingWhileHeldStopsTheRead()
    {
        var gate = Gate(5 * GiB, () => 1 * GiB, []);
        using var cts = new CancellationTokenSource();

        var wait = gate.WaitAsync(cts.Token).AsTask();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(gate.IsPaused);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task AZeroThresholdNeverPauses(long threshold)
    {
        var changes = new List<string?>();
        var gate = Gate(threshold, () => 0, changes);

        await gate.WaitAsync(CancellationToken.None);

        Assert.Empty(changes);
    }

    [Fact]
    public async Task AnUnknownFreeSpaceDoesNotPause()
    {
        var changes = new List<string?>();
        var gate = Gate(5 * GiB, () => null, changes);

        await gate.WaitAsync(CancellationToken.None);

        Assert.Empty(changes);
    }

    private static CacheSpaceGate Gate(long threshold, Func<long?> free, List<string?> changes) =>
        new("/cache/run",
            threshold,
            reason => { lock (changes) changes.Add(reason); return Task.CompletedTask; },
            NullLogger.Instance,
            _ => free(),
            checkInterval: TimeSpan.Zero,
            pollInterval: TimeSpan.FromMilliseconds(5));
}
