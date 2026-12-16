namespace Rook.Gh2.GraphRoots;

public sealed record ExecutionInputEntry(
    string NodeId,
    string Kind,
    string? Name,
    string? NickName,
    string DigestSha256,
    string SummaryJson);

public sealed record ExecutionRhinoRefEntry(
    string ParamId,
    string NodeId,
    string RhinoObjectGuid,
    bool ExistsInActiveDoc,
    string? ObjectType,
    string? GeometrySha256);

public sealed class BakedArtifactEntry
{
    public string ArtifactId { get; init; } = "";
    public string RhinoObjectGuid { get; init; } = "";
    public string SourceObjectId { get; init; } = "";
    public string SourceParamId { get; init; } = "";
    public string? BakeKey { get; init; }
    public string? TreePath { get; init; }
    public int? LeafIndex { get; init; }
    public string? Layer { get; init; }
    public string? Name { get; init; }
    public string? GeometryType { get; init; }
    public string? OutputGeometrySha256 { get; init; }
    public bool StampedUserString { get; init; }
    public string? StampError { get; init; }
    public int? StampUtf8Bytes { get; init; }
    public IReadOnlyList<string> ExternalArtifactRefs { get; init; } = [];
}

public sealed class ExecutionReceiptHeader
{
    public string ExecutionId { get; init; } = "";
    public string OperationId { get; init; } = "";
    public string? HostGenerationId { get; init; }
    public string Gh2DocIdentity { get; init; } = "";
    public string VersionId { get; init; } = "";
    public string VersionBasis { get; init; } = "canonical_live_graph";
    public string ExtractionSource { get; init; } = "live_rhino9";
    public string? SourceFilePath { get; init; }
    public string? SourceFileSha256 { get; init; }
    public long Epoch { get; init; }
    public long SolveGeneration { get; init; }
    public string? SolveId { get; init; }
    public string SolveState { get; init; } = "";
    public uint RhinoDocSerial { get; init; }
    public uint RhinoUndoSerial { get; init; }
    public string? BakeKey { get; init; }
    public string UpdateMode { get; init; } = "append";
    public string? Layer { get; init; }
    public string? Name { get; init; }
    public bool StampProvenance { get; init; } = true;
    public bool Changed { get; init; }
    public int BakedCount { get; init; }
    public int ReplacedCount { get; init; }
    public int RemovedCount { get; init; }
    public int UnchangedCount { get; init; }
    public int SkippedCount { get; init; }
    public string InputsDigestSha256 { get; init; } = "";
    public string CreatedUtc { get; init; } = "";
    public IReadOnlyList<string> TargetParamIds { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> StampWarnings { get; init; } = [];
}

public sealed class ExecutionReceipt
{
    public string ExecutionId { get; init; } = "";
    public string OperationId { get; init; } = "";
    public string? HostGenerationId { get; init; }
    public string Gh2DocIdentity { get; init; } = "";
    public string VersionId { get; init; } = "";
    public string VersionBasis { get; init; } = "canonical_live_graph";
    public string ExtractionSource { get; init; } = "live_rhino9";
    public string? SourceFilePath { get; init; }
    public string? SourceFileSha256 { get; init; }
    public long Epoch { get; init; }
    public long SolveGeneration { get; init; }
    public string? SolveId { get; init; }
    public string SolveState { get; init; } = "";
    public uint RhinoDocSerial { get; init; }
    public uint RhinoUndoSerial { get; init; }
    public string? BakeKey { get; init; }
    public string UpdateMode { get; init; } = "append";
    public string? Layer { get; init; }
    public string? Name { get; init; }
    public bool StampProvenance { get; init; } = true;
    public bool Changed { get; init; }
    public int BakedCount { get; init; }
    public int ReplacedCount { get; init; }
    public int RemovedCount { get; init; }
    public int UnchangedCount { get; init; }
    public int SkippedCount { get; init; }
    public string InputsDigestSha256 { get; init; } = "";
    public string CreatedUtc { get; init; } = "";
    public IReadOnlyList<string> TargetParamIds { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<string> StampWarnings { get; init; } = [];
    public IReadOnlyList<ExecutionInputEntry> Inputs { get; init; } = [];
    public IReadOnlyList<ExecutionRhinoRefEntry> RhinoRefs { get; init; } = [];
    public IReadOnlyList<string> DeletedRhinoGuids { get; init; } = [];
    public IReadOnlyList<BakedArtifactEntry> BakedArtifacts { get; init; } = [];
    public IReadOnlyList<string> PreservedArtifactIds { get; init; } = [];
    public IReadOnlyList<string> PreservedRhinoGuids { get; init; } = [];

    public ExecutionReceiptHeader ToHeader() => new()
    {
        ExecutionId = ExecutionId,
        OperationId = OperationId,
        HostGenerationId = HostGenerationId,
        Gh2DocIdentity = Gh2DocIdentity,
        VersionId = VersionId,
        VersionBasis = VersionBasis,
        ExtractionSource = ExtractionSource,
        SourceFilePath = SourceFilePath,
        SourceFileSha256 = SourceFileSha256,
        Epoch = Epoch,
        SolveGeneration = SolveGeneration,
        SolveId = SolveId,
        SolveState = SolveState,
        RhinoDocSerial = RhinoDocSerial,
        RhinoUndoSerial = RhinoUndoSerial,
        BakeKey = BakeKey,
        UpdateMode = UpdateMode,
        Layer = Layer,
        Name = Name,
        StampProvenance = StampProvenance,
        Changed = Changed,
        BakedCount = BakedCount,
        ReplacedCount = ReplacedCount,
        RemovedCount = RemovedCount,
        UnchangedCount = UnchangedCount,
        SkippedCount = SkippedCount,
        InputsDigestSha256 = InputsDigestSha256,
        CreatedUtc = CreatedUtc,
        TargetParamIds = TargetParamIds,
        Warnings = Warnings,
        StampWarnings = StampWarnings,
    };

    public CommittedExecutionSummary ToCommittedSummary() => new(
        ExecutionId,
        OperationId,
        Gh2DocIdentity,
        VersionId,
        VersionBasis,
        Epoch,
        SolveGeneration,
        RhinoDocSerial,
        RhinoUndoSerial,
        BakeKey,
        UpdateMode,
        BakedCount,
        ReplacedCount,
        RemovedCount,
        SkippedCount,
        InputsDigestSha256,
        CreatedUtc,
        UnchangedCount);
}

public sealed record CommittedExecutionSummary(
    string ExecutionId,
    string OperationId,
    string Gh2DocIdentity,
    string VersionId,
    string VersionBasis,
    long Epoch,
    long SolveGeneration,
    uint RhinoDocSerial,
    uint RhinoUndoSerial,
    string? BakeKey,
    string UpdateMode,
    int BakedCount,
    int ReplacedCount,
    int RemovedCount,
    int SkippedCount,
    string InputsDigestSha256,
    string CreatedUtc,
    int UnchangedCount = 0);
