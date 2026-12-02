using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Extensions;
using MezzoRecovery.Agent.TapeOperations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

/// <summary>
/// The answer a media action command gets back (ARC-04): a refusal is decided before anything runs,
/// so the API can tell the operator at once.
/// </summary>
public sealed class CommandAcknowledgementTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddAgentApp().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    private static ExecuteTapeMediaActionCommand Rewind(Guid deviceId, string path = "/dev/nst-fake") =>
        new(deviceId, path, "stable-key", TapeOperationTypes.Rewind);

    [Fact]
    public void MediaAction_WithoutADevicePath_IsRefusedAsInvalidPath()
    {
        var result = _services.GetRequiredService<TapeMediaControlService>().Execute(null!, Rewind(Guid.NewGuid(), path: " "));

        Assert.False(result.Accepted);
        Assert.Equal("InvalidPath", result.Reason);
    }

    [Fact]
    public void MediaAction_OnADriveWithAnOperation_IsRefusedAsDeviceBusy()
    {
        var deviceId = Guid.NewGuid();
        var state = _services.GetRequiredService<TapeOperationStateStore>();
        Assert.True(state.TryRegister(new TapeOperationStateStore.RunningOperation(
            deviceId, "stable-key", TapeOperationTypes.Read, Guid.NewGuid(), DateTimeOffset.UtcNow, 0, 0,
            new CancellationTokenSource())));

        var result = _services.GetRequiredService<TapeMediaControlService>().Execute(null!, Rewind(deviceId));

        Assert.False(result.Accepted);
        Assert.Equal("DeviceBusy", result.Reason);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public void Snapshot_CarriesTheRunIdOfARead()
    {
        var runId = Guid.NewGuid();
        var state = new TapeOperationStateStore();
        state.TryRegister(new TapeOperationStateStore.RunningOperation(
            Guid.NewGuid(), "stable-key", TapeOperationTypes.Read, Guid.NewGuid(), DateTimeOffset.UtcNow, 0, 0,
            new CancellationTokenSource()) { RunId = runId });

        Assert.Equal(runId, Assert.Single(state.BuildSnapshots()).RunId);
    }
}
