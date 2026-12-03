namespace MezzoRecovery.Agent.TapeOperations;

/// <summary>Work item enqueued by the tape run producer (hasher / clone runner).</summary>
internal sealed record UploadWorkItem(
    Guid FileId,
    Guid RunId,
    string FilePath,
    long FileSizeBytes,
    Guid? ExistingUploadSessionId = null);
