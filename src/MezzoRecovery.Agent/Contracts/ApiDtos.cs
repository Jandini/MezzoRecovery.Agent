using System.Text.Json.Serialization;

namespace MezzoRecovery.Agent.Contracts;

/// <summary>Local upload checkpoint, written to disk for restart recovery.</summary>
public sealed class UploadCheckpoint
{
    [JsonPropertyName("runId")]            public Guid                RunId             { get; set; }
    [JsonPropertyName("fileId")]           public Guid                FileId            { get; set; }
    [JsonPropertyName("uploadSessionId")]  public Guid                UploadSessionId   { get; set; }
    [JsonPropertyName("providerUploadId")] public string?             ProviderUploadId  { get; set; }
    [JsonPropertyName("filePath")]         public string              FilePath          { get; set; } = string.Empty;
    [JsonPropertyName("fileName")]         public string              FileName          { get; set; } = string.Empty;
    [JsonPropertyName("fileSizeBytes")]    public long                FileSizeBytes     { get; set; }
    [JsonPropertyName("partSizeBytes")]    public long                PartSizeBytes     { get; set; }
    [JsonPropertyName("completedParts")]   public CheckpointPartDto[] CompletedParts    { get; set; } = [];
    [JsonPropertyName("updatedAtUtc")]     public DateTimeOffset      UpdatedAtUtc      { get; set; }
}

public sealed class CheckpointPartDto
{
    [JsonPropertyName("partNumber")]    public int     PartNumber    { get; set; }
    [JsonPropertyName("etag")]          public string  ETag          { get; set; } = string.Empty;
    [JsonPropertyName("checksumSha256")] public string? ChecksumSha256 { get; set; }
}

public enum AgentTapeDeviceStatus
{
    Unknown = 0,
    Present = 1,
    Ready = 2,
    NoMedia = 3,
    Busy = 4,
    PermissionDenied = 5,
    Unavailable = 6,
    Error = 7,
    Removed = 8,
}

/// <summary>
/// Cartridge lifecycle status for the UI device card. Derived from drive flags,
/// active tape operation, and the loader's preflight history. See <c>TapeMediaLoader</c>.
/// </summary>
public enum TapeMediaStatus
{
    Unknown        = 0,
    NoMedia        = 1,
    Identifying    = 3,
    Ready          = 4,
    Error          = 5,
    Reading        = 6,
    FastForwarding = 7,
    Rewinding      = 8,
    Ejecting       = 9,
    Empty          = 10,
}

public static class TapeMediaStatusExtensions
{
    // True while the cartridge is mid-motion or being identified.
    // Used as a pre-flight gate so the agent rejects a new operation when the
    // hardware is already doing something.
    public static bool IsBusy(this TapeMediaStatus status) => status is
        TapeMediaStatus.Identifying
        or TapeMediaStatus.Reading
        or TapeMediaStatus.FastForwarding
        or TapeMediaStatus.Rewinding
        or TapeMediaStatus.Ejecting;
}

public sealed class AgentTapeDeviceDto
{
    [JsonPropertyName("stableDeviceKey")]
    public string StableDeviceKey { get; set; } = string.Empty;

    [JsonPropertyName("linuxDevicePath")]
    public string LinuxDevicePath { get; set; } = string.Empty;

    [JsonPropertyName("nonRewindingDevicePath")]
    public string? NonRewindingDevicePath { get; set; }

    [JsonPropertyName("rewindingDevicePath")]
    public string? RewindingDevicePath { get; set; }

    [JsonPropertyName("sysfsPath")]
    public string? SysfsPath { get; set; }

    [JsonPropertyName("scsiAddress")]
    public string? ScsiAddress { get; set; }

    [JsonPropertyName("vendor")]
    public string? Vendor { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("revision")]
    public string? Revision { get; set; }

    [JsonPropertyName("mtStatusLabels")]
    public string? MtStatusLabels { get; set; }

    /// <summary>
    /// Human-readable list of tape generations this drive supports (e.g. "LTO-4, LTO-5, LTO-6"
    /// or "DDS-3, DDS-4"), from the SCSI REPORT DENSITY SUPPORT command. Null when the drive
    /// could not be queried (e.g. not present/accessible).
    /// </summary>
    [JsonPropertyName("supportedTapeGenerations")]
    public string? SupportedTapeGenerations { get; set; }

    /// <summary>
    /// Human-readable generation of the currently loaded tape (e.g. "LTO-5"), decoded from the
    /// driver status register at the last successful preflight. Cleared when the medium changes.
    /// </summary>
    [JsonPropertyName("loadedTapeGeneration")]
    public string? LoadedTapeGeneration { get; set; }

    [JsonPropertyName("serialNumber")]
    public string? SerialNumber { get; set; }

    [JsonPropertyName("status")]
    public AgentTapeDeviceStatus Status { get; set; }

    [JsonPropertyName("isPresent")]
    public bool IsPresent { get; set; }

    [JsonPropertyName("isAccessible")]
    public bool IsAccessible { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("mediaStatus")]
    public TapeMediaStatus MediaStatus { get; set; }

    [JsonPropertyName("detectedBlockSizeBytes")]
    public int? DetectedBlockSizeBytes { get; set; }

    [JsonPropertyName("detectedBlockBufferSizeBytes")]
    public int? DetectedBlockBufferSizeBytes { get; set; }

    [JsonPropertyName("lastPreflightAt")]
    public DateTimeOffset? LastPreflightAt { get; set; }

    [JsonPropertyName("preflightError")]
    public string? PreflightError { get; set; }

    // User-configured per-drive read preferences. Pushed by the API after ReportTapeDevices
    // and on every UpdateTapeDeviceReadSettings command; never sent agent->API.
    [JsonPropertyName("autoDetectReadSettings")]
    public bool AutoDetectReadSettings { get; set; } = true;

    [JsonPropertyName("readBlockSizeBytes")]
    public int ReadBlockSizeBytes { get; set; }

    [JsonPropertyName("readBufferSizeBytes")]
    public int ReadBufferSizeBytes { get; set; } = 65536;
}

public sealed class AgentTapePreflightResultDto
{
    [JsonPropertyName("stableDeviceKey")]    public string StableDeviceKey    { get; set; } = string.Empty;
    [JsonPropertyName("linuxDevicePath")]    public string LinuxDevicePath    { get; set; } = string.Empty;
    [JsonPropertyName("preflightSucceeded")] public bool   PreflightSucceeded { get; set; }
    [JsonPropertyName("isEmpty")]            public bool   IsEmpty            { get; set; }
    [JsonPropertyName("blockSize")]          public int?   BlockSize          { get; set; }
    [JsonPropertyName("blockBufferSize")]    public int?   BlockBufferSize    { get; set; }
    /// <summary>
    /// All blocks returned by <see cref="IPreflightService"/> (up to InitialBlockCount).
    /// Detectors that need only the first block read <c>PreflightBlocks[0]</c>;
    /// future detectors may inspect further blocks.
    /// </summary>
    [JsonPropertyName("preflightBlocks")]    public byte[][]? PreflightBlocks { get; set; }
    [JsonPropertyName("errorMessage")]       public string? ErrorMessage      { get; set; }
    [JsonPropertyName("detectedAt")]         public DateTimeOffset DetectedAt { get; set; }

    /// <summary>
    /// Human-readable generation of the tape just read (e.g. "LTO-5"), decoded from the
    /// drive's density code obtained from the physical medium during preflight.
    /// </summary>
    [JsonPropertyName("tapeGeneration")]     public string? TapeGeneration    { get; set; }
}

/// <summary>
/// The agent's own JSON types: local files and the hub messages not yet in MezzoRecovery.Contracts.
/// The SignalR connection chains it with <see cref="AgentProtocolJsonContext"/>.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(UploadCheckpoint))]
[JsonSerializable(typeof(CheckpointPartDto))]
[JsonSerializable(typeof(CheckpointPartDto[]))]
[JsonSerializable(typeof(AgentConfigFile))]
[JsonSerializable(typeof(AgentCredentialFile))]
[JsonSerializable(typeof(AgentTapeDeviceDto))]
[JsonSerializable(typeof(AgentTapeDeviceDto[]))]
[JsonSerializable(typeof(TapeMediaStatus))]
[JsonSerializable(typeof(AgentTapePreflightResultDto))]
[JsonSerializable(typeof(byte[][]))]
internal partial class AgentJsonContext : JsonSerializerContext;
