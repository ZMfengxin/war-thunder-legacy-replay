#nullable enable
namespace WTReplay.Core;

public enum ReplayState
{
    Recognized,
    UnknownVersion,
    Invalid,
    Ready,
    NeedsDownload,
    Unresolved
}

public sealed record ReplayEntry
{
    public string Id { get; init; } = "";
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Version { get; init; }
    public string? Map { get; init; }
    public string? Mission { get; init; }
    public DateTime? Date { get; init; }
    public uint Protocol { get; init; }
    public ReplayState State { get; init; }
    public string? Error { get; init; }
    public string? MatchedClientId { get; init; }
    public long? FileSize { get; init; }
    public DateTime? LastWriteTimeUtc { get; init; }
    public DateTime? CreatedTimeUtc { get; init; }
}

public sealed record ReplayImportResult(
    IReadOnlyList<ReplayEntry> Entries,
    int DuplicatePathCount,
    IReadOnlyList<ImportIssue> Issues);

public sealed record ImportIssue(string Path, string Message);

public sealed record InstalledClient
{
    public string Id { get; init; } = "";
    public string Path { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string? Version { get; init; }
    public string? BuildId { get; init; }
    public string Profile { get; init; } = "unknown";
    public string DisplayName { get; init; } = "";
    public string? MissingCoreResource { get; init; }
    public bool HasCoreResources { get; init; }
    public ClientFileStamp? ExecutableStamp { get; init; }
    public ClientFileStamp? ManifestStamp { get; init; }
}

public readonly record struct ClientFileStamp(long Length, DateTime LastWriteTimeUtc, DateTime CreatedTimeUtc);

public readonly record struct VersionIndexStats(int BuildCount, int AlternateCount, int RangeCount);

public sealed record BuildInstallIdentity(string BuildId, string GameVersion, string ProgramManifest,
    string ResourceManifest, string Profile, string ExecutableSha256, string ManifestSha256,
    string ProfileManifestSha256 = "");

public sealed record BuildSpec
{
    public DateOnly? SteamRecordedOn { get; init; }
    public string Id { get; init; } = "";
    public string GameVersion { get; init; } = "";
    public string ProgramManifest { get; init; } = "";
    public string ResourceManifest { get; init; } = "";
    public string Profile { get; init; } = "full";
    public string PlaybackStatus { get; init; } = "";
    public double? EstimatedDiskGiB { get; init; }
    public double? EstimatedDownloadGiB { get; init; }
}

public enum HistoricalBuildResolutionStatus
{
    Discovered,
    Verified,
    SteamRejected,
    RetryableFailure,
    NoVersionMetadata
}

public sealed record HistoricalBuildCandidate
{
    public string BuildId { get; init; } = "";
    public DateOnly RecordedOn { get; init; }
    public string ProgramManifest { get; init; } = "";
    public string ResourceManifest { get; init; } = "";
    public string SourceEvidence { get; init; } = "";
    public string? GameVersion { get; init; }
    public HistoricalBuildResolutionStatus Status { get; init; }
    public string? Detail { get; init; }
}

public enum CompatibilityEvidence
{
    ExactVersion,
    VerifiedSample,
    VerifiedRange
}

public sealed record ReplayAssignment
{
    public string ReplayId { get; init; } = "";
    public string? ClientId { get; init; }
    public string? BuildId { get; init; }
    public CompatibilityEvidence Evidence { get; init; }
    public bool HasPendingDownload { get; init; }
}

public sealed record PreparationPlan
{
    public IReadOnlyList<ReplayEntry> Replays { get; init; } = [];
    public IReadOnlyList<ReplayAssignment> Assignments { get; init; } = [];
    public IReadOnlyList<BuildSpec> Downloads { get; init; } = [];
    public IReadOnlyList<BuildSpec> PendingDownloads { get; init; } = [];
    public IReadOnlyList<ReplayEntry> Unresolved { get; init; } = [];
    public PlanSummary Summary { get; init; } = new();
}

public sealed record PlanSummary
{
    public int ReplayCount { get; init; }
    public int ReadyCount { get; init; }
    public int DownloadReplayCount { get; init; }
    public int PendingReplayCount { get; init; }
    public int UnresolvedCount { get; init; }
    public int DownloadCount { get; init; }
    public double? EstimatedDownloadGiB { get; init; }
    public double? EstimatedDiskGiB { get; init; }
    public bool IsMinimumDownloadCount { get; init; } = true;
}

public enum DownloadStage
{
    Queued,
    Preflight,
    WaitingForSteam,
    Downloading,
    Verifying,
    Installing,
    Ready,
    Paused,
    Failed,
    Cancelled,
    Uninstalled,
    Deleting,
    DeleteFailed,
    Deleted
}

public sealed record DownloadJob
{
    public string Id { get; init; } = "";
    public BuildSpec Build { get; init; } = new();
    public DownloadStage Stage { get; init; }
    public double? Progress { get; init; }
    public string Activity { get; init; } = "";
    public string Message { get; init; } = "";
    public string? Directory { get; init; }
    public string StorageRoot { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CancellationRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasPendingSteamTransfer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HistoryHidden { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PauseRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool DeletionRequested { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> DeletionRemainingPaths { get; init; } = [];
}
