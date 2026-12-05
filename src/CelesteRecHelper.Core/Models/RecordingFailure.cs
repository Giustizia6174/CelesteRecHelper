namespace CelesteRecHelper.Core.Models;

public enum RecordingFailureKind { ObsRejected, Authentication, Timeout, Disconnected, OutputStopped, Storage, Media, CoverageExpired, RecoveryPending, OwnershipUncertain, Unknown }
public enum RecordingFailureStage { Start, Save, Manifest, Stop, Buffer }
public sealed record RecordingFailure(RecordingFailureKind Kind, RecordingFailureStage Stage, string MessageKey,
    string Detail, int? ObsCode = null, string? ObsRequest = null, string? ObsComment = null);
public sealed record ReplaySaveSnapshot(Guid RouteId, RouteStatus RouteStatus, int RecordedSegments, int SavedSegments,
    int FailedSegments, bool SaveInFlight, bool ReplayBufferOwned, RecordingFailure? Failure,
    int CutSegments = 0, int PendingCuts = 0, int FailedCuts = 0,
    HandoffStatus? Handoff = null, int PendingLongSegments = 0, double? HandoffThresholdSeconds = null, RecordingFailure? StopFailure = null);

public enum ReplayRecoveryStatus
{
    Resumed, Recovered, WaitingForSave, BufferExpired, OwnershipUncertain,
    OutputInactive, Busy, NoFailure, Stopped, Failed
}
public sealed record ReplayRecoveryResult(ReplayRecoveryStatus Status, string Detail, RecordingFailure? Failure = null);
