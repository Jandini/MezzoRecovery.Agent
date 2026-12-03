using MezzoRecovery.Agent.Contracts;

namespace MezzoRecovery.Agent.Runtime;

/// <summary>What the agent tells the Api about itself, fixed for the lifetime of the process.</summary>
public sealed record AgentRuntimeInfo(
    Uri BaseUri,
    AgentCredentialFile Credential,
    string Hostname,
    string Os,
    string Arch,
    string Version);
