using MezzoRecovery.Agent.TapeOperations;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MezzoRecovery.Agent.Tests.TapeOperations;

public sealed class RunReportOutboxTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("mra-outbox-").FullName;

    // Never started, so every send finds it disconnected.
    private static readonly HubConnection OfflineHub = new HubConnectionBuilder().WithUrl("http://localhost:1/hub").Build();

    [Fact]
    public async Task AReportThatCannotBeSentIsKeptAcrossARestart()
    {
        var outbox = NewOutbox();
        var report = new TapeRunCompletedReport(Guid.NewGuid(), true, null, null);

        await outbox.SendAsync(OfflineHub, report);

        Assert.Equal(1, outbox.PendingCount);
        var restarted = NewOutbox();
        Assert.Equal(1, restarted.PendingCount);
    }

    [Fact]
    public async Task ANewReportForTheSameRunReplacesTheQueuedOne()
    {
        var outbox = NewOutbox();
        var runId = Guid.NewGuid();

        await outbox.SendAsync(OfflineHub, new TapeRunCompletedReport(runId, false, "UnexpectedError", null));
        await outbox.SendAsync(OfflineHub, new TapeRunCompletedReport(runId, false, "Cancelled", null));
        await outbox.SendAsync(OfflineHub, new TapeRunCompletedReport(Guid.NewGuid(), true, null, null));

        Assert.Equal(2, NewOutbox().PendingCount);
    }

    [Fact]
    public void AnUnreadableLineIsSkipped()
    {
        File.WriteAllLines(Path.Combine(_directory, RunReportOutbox.FileName), ["not json", ""]);

        Assert.Equal(0, NewOutbox().PendingCount);
    }

    private RunReportOutbox NewOutbox()
    {
        var outbox = new RunReportOutbox(NullLogger<RunReportOutbox>.Instance);
        outbox.Load(_directory);
        return outbox;
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
