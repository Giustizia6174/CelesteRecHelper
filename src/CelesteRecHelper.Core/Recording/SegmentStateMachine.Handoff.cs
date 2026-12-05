using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Recording;

public sealed partial class SegmentStateMachine
{
    public LongSegmentHandoff? ActiveHandoff => route.Handoffs.LastOrDefault(h =>
        h.ObsSessionId == session.Id && h.Status is not (HandoffStatus.Captured or HandoffStatus.Discarded or HandoffStatus.Failed or HandoffStatus.Interrupted));

    public LongSegmentHandoff? TryBeginHandoff(long timestamp, double thresholdSeconds)
    {
        if (!double.IsFinite(thresholdSeconds) || thresholdSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(thresholdSeconds));
        if (route.Status != RouteStatus.Recording || route.CurrentLife is not { } life || ActiveHandoff is not null ||
            timestamp < PendingCaptureStartTimestamp ||
            (timestamp - PendingCaptureStartTimestamp) / (double)session.Clock.Frequency < thresholdSeconds) return null;
        var handoff = new LongSegmentHandoff
        {
            ObsSessionId = session.Id, LifeId = life.Id, StartTimestamp = PendingCaptureStartTimestamp,
            RequestedAtTimestamp = timestamp
        };
        route.Handoffs.Add(handoff);
        return handoff;
    }

    public void BeginHandoffSave(LongSegmentHandoff handoff, ReplaySaveRequest request)
    {
        ValidateSaveRequest(request);
        if (ActiveHandoff != handoff || handoff.SaveRequestId is not null ||
            handoff.Status != HandoffStatus.AwaitingReplay || handoff.RecordingStarted is null ||
            request.RequestedAtTimestamp < handoff.RecordingStarted.StartedAtTimestamp)
            throw new InvalidOperationException("The replay save must belong to the active handoff.");
        handoff.Status = HandoffStatus.SavingReplay;
        handoff.SaveRequestId = request.Id;
        route.SaveRequests.Add(request);
    }

    public void CompleteHandoff(LongSegmentHandoff handoff, SavedRecording? recording)
    {
        if (recording is not null && handoff.RecordingMediaId is null)
        {
            handoff.Recording = recording;
            var asset = new MediaAsset
            {
                ObsSessionId = session.Id, Kind = MediaKind.Recording, FilePath = recording.FilePath,
                RecordStartedAtTimestamp = recording.Start.StartedAtTimestamp
            };
            route.Media.Add(asset);
            handoff.RecordingMediaId = asset.Id;
        }
        if (handoff.FailureReason is not null) { handoff.Status = HandoffStatus.Failed; return; }
        if (handoff.DiscardRequested || handoff.SegmentId is null)
        {
            handoff.Status = HandoffStatus.Discarded;
            return;
        }
        if (handoff.ReplayMediaId is null || recording is null)
            throw new InvalidOperationException("A confirmed handoff must retain both completed source files.");
        var segment = route.CaptureSegments.Single(s => s.Id == handoff.SegmentId);
        var request = GetRequest(handoff.SaveRequestId!.Value);
        // Raw coverage overlaps; the handoff cutter publishes ordered, non-overlapping clip references.
        var replayEnd = Math.Min(segment.EndTimestamp, request.RequestedAtTimestamp);
        segment.Media.Add(new MediaReference
        {
            MediaId = handoff.ReplayMediaId!.Value, StartTimestamp = segment.StartTimestamp, EndTimestamp = replayEnd
        });
        var recordStart = Math.Max(segment.StartTimestamp, recording.Start.StartedAtTimestamp);
        if (segment.EndTimestamp > recordStart)
            segment.Media.Add(new MediaReference
            {
                MediaId = handoff.RecordingMediaId!.Value, StartTimestamp = recordStart, EndTimestamp = segment.EndTimestamp
            });
        segment.SaveRequestId = request.Id;
        segment.Status = SegmentStatus.Saved;
        handoff.Status = HandoffStatus.Captured;
        RefreshCompositeSegments();
    }

    private void DiscardActiveHandoff(long timestamp)
    {
        if (ActiveHandoff is not { SegmentId: null } handoff) return;
        handoff.DiscardRequested = true;
        handoff.EndTimestamp = timestamp;
    }

    private void ValidateSaveRequest(ReplaySaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id == Guid.Empty || request.ObsSessionId != session.Id || request.Status != SaveRequestStatus.Pending ||
            request.RequestedAtTimestamp < 0 || request.DeadlineUtc < request.RequestedAtUtc || request.ExistingFiles is null ||
            !Path.IsPathFullyQualified(request.ExpectedDirectory) ||
            !PathComparer.Equals(Path.GetFullPath(request.ExpectedDirectory), Path.GetFullPath(session.OutputDirectory)))
            throw new ArgumentException("The replay request does not describe this session's output.", nameof(request));
        if (route.SaveRequests.Any(r => r.Id == request.Id || r.Status == SaveRequestStatus.Pending))
            throw new InvalidOperationException("A replay save is already pending, or the request ID was reused.");
    }
}
