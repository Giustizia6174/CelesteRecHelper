namespace CelesteRecHelper.Core.Models;

/// <summary>A fixed snapshot. The worker never reads or changes the live route manifest.</summary>
public sealed record RouteMergeRequest
{
    public required Guid JobId { get; init; }
    public required Guid RouteId { get; init; }
    public required string MapName { get; init; }
    public string? MapSid { get; init; }
    public int AreaMode { get; init; }
    public DateTimeOffset? RouteCreatedAtUtc { get; init; }
    public required string OutputPath { get; init; }
    public bool Partial { get; init; }
    public int Crf { get; init; } = 20;
    public List<RouteMergeClip> Clips { get; init; } = [];
}

public sealed record RouteMergeClip
{
    public required Guid SegmentId { get; init; }
    public required int Sequence { get; init; }
    public required string FilePath { get; init; }
    public required double StartSeconds { get; init; }
    public required double EndSeconds { get; init; }
}

public sealed record RouteMergeResult(Guid JobId, Guid RouteId, string FilePath, bool Partial,
    int SegmentCount, double LogicalDurationSeconds, MediaProbeResult Probe);

public enum MergeReadiness { Ready, Recording, Empty, Unsaved, Uncut, InvalidReferences }
