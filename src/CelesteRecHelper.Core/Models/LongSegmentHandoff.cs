namespace CelesteRecHelper.Core.Models;

public enum HandoffStatus { Starting, Overlapping, AwaitingReplay, SavingReplay, Recording, Stopping, Captured, Discarded, Failed, Interrupted }

/// <summary>Durable acquisition intent and observed results, independent of player confirmation.
/// Raw sources intentionally overlap; precise media references are produced by the later cutter.</summary>
public sealed record LongSegmentHandoff
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ObsSessionId { get; init; }
    public required Guid LifeId { get; init; }
    public required long StartTimestamp { get; init; }
    public required long RequestedAtTimestamp { get; init; }
    public HandoffStatus Status { get; set; } = HandoffStatus.Starting;
    public DateTimeOffset RequestedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<string> ExistingRecordingFiles { get; set; } = [];
    public RecordingStarted? RecordingStarted { get; set; }
    public SavedRecording? Recording { get; set; }
    public Guid? SaveRequestId { get; set; }
    public Guid? ReplayMediaId { get; set; }
    public Guid? RecordingMediaId { get; set; }
    public Guid? SegmentId { get; set; }
    public long? EndTimestamp { get; set; }
    public bool DiscardRequested { get; set; }
    public bool StopAttempted { get; set; }
    public string? FailureReason { get; set; }
    public OverlapEvidence? Seam { get; set; }
}
