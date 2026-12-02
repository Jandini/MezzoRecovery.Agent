using System.Text.Json;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.Runtime;
using Xunit;

namespace MezzoRecovery.Agent.Tests;

/// <summary>
/// SignalR serializes each hub argument by its runtime type. Under Native AOT a type missing from the
/// resolver fails only on a live connection, so every type the agent sends or receives is listed here.
/// </summary>
public sealed class HubPayloadTypeTests
{
    public static TheoryData<Type> PayloadTypes => new()
    {
        typeof(string), typeof(long), typeof(Guid),
        typeof(AgentConfigCommand), typeof(RefreshTapeDeviceCommand), typeof(StartTapeRunCommand),
        typeof(CancelTapeRunCommand), typeof(CancelTapeRunUploadsCommand), typeof(ResumeRunUploadsCommand),
        typeof(PauseTapeRunUploadCommand), typeof(ResumeTapeRunUploadCommand), typeof(StopTapeRunReadingCommand),
        typeof(ExecuteTapeMediaActionCommand), typeof(UpdateTapeDeviceReadSettingsCommand),
        typeof(TapeDeviceReport[]), typeof(ActiveOperationSnapshot[]), typeof(TapeMediaActionResultReport),
        typeof(TapePreflightResultReport), typeof(AgentFaultReport),
        typeof(TapeRunProgressReport), typeof(TapeRunCompletedReport),
        typeof(TapeOperationStartedReport), typeof(TapeOperationProgressReport), typeof(TapeOperationCompletedReport),
        typeof(TapeFileCreatedReport), typeof(TapeFileReadProgressReport), typeof(TapeFileReadCompletedReport),
        typeof(TapeFileHashCompletedReport), typeof(TapeFileUploadProgressReport),
    };

    [Theory]
    [MemberData(nameof(PayloadTypes))]
    public void HubResolverKnowsThePayloadType(Type type)
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = AgentConnectionLoop.HubJsonResolver };

        Assert.NotNull(options.TypeInfoResolver!.GetTypeInfo(type, options));
    }
}
