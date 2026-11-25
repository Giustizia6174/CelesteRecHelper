namespace CelesteRecHelper.Core.Models;

/// <summary>Immutable worker input for a saved replay, optionally followed by a handoff recording.</summary>
public sealed record SegmentCutRequest
{
    public required Guid RouteId { get; init; }
    public required Guid SaveRequestId { get; init; }
    public required Guid SourceMediaId { get; init; }
    public required Guid ObsSessionId { get; init; }
    public required string SourcePath { get; init; }
    public required string OutputDirectory { get; init; }
    public required string MapName { get; init; }
    public string? MapSid { get; init; }
    public int AreaMode { get; init; }
    public DateTimeOffset? RouteCreatedAtUtc { get; init; }
    public required long ClockFrequency { get; init; }
    public required long SaveRequestedAtTimestamp { get; init; }
    public RecordingCutSource? Recording { get; init; }
    public List<SegmentCutItem> Segments { get; init; } = [];
}

public sealed record RecordingCutSource
{
    public required Guid MediaId { get; init; }
    public required string FilePath { get; init; }
    public required long StartedAtTimestamp { get; init; }
}

public sealed record SegmentCutPart
{
    public required Guid SourceMediaId { get; init; }
    public required long StartTimestamp { get; init; }
    public required long EndTimestamp { get; init; }
    public required string FilePath { get; init; }
    public required MediaProbeResult Probe { get; init; }
    public required double StartSeconds { get; init; }
    public required double EndSeconds { get; init; }
}

public sealed record SegmentCutItem
{
    public required Guid SegmentId { get; init; }
    public required int Sequence { get; init; }
    public required long StartTimestamp { get; init; }
    public required long EndTimestamp { get; init; }
}

public sealed record SegmentCutResult
{
    public required Guid RouteId { get; init; }
    public required Guid SaveRequestId { get; init; }
    public required Guid SourceMediaId { get; init; }
    public required Guid ObsSessionId { get; init; }
    public required string SourcePath { get; init; }
    public Guid? RecordingMediaId { get; init; }
    public OverlapEvidence? Seam { get; init; }
    public MediaProbeResult? SourceProbe { get; init; }
    public List<SegmentCutItemResult> Segments { get; init; } = [];
}

public sealed record SegmentCutItemResult
{
    public required Guid SegmentId { get; init; }
    public required int Sequence { get; init; }
    public bool Succeeded { get; init; }
    public List<SegmentCutPart> Parts { get; init; } = [];
    public string? FilePath { get; init; }
    public MediaProbeResult? Probe { get; init; }
    public double? StartSeconds { get; init; }
    public double? EndSeconds { get; init; }
    public string? Error { get; init; }
}
