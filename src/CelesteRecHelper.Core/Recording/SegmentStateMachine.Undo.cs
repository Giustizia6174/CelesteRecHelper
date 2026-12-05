using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

public enum UndoSegmentStatus { Undone, NoEndPoint, NoActiveLife, GameplayUnavailable, HandoffInProgress, RouteClosed }
public sealed record UndoSegmentResult(UndoSegmentStatus Status, Guid? SegmentId = null);

public sealed partial class SegmentStateMachine
{
    /// <summary>Retracts only the latest boundary in the current life. Acquisition records keep their IDs
    /// so pending saves and cuts can finish without adopting a different request or recapturing old footage.</summary>
    public UndoSegmentResult OnUndo(long timestamp, bool gameplayAvailable)
    {
        AdvanceGameplayTime(timestamp);
        if (route.Status != RouteStatus.Recording) return new(UndoSegmentStatus.RouteClosed);
        if (!gameplayAvailable) return new(UndoSegmentStatus.GameplayUnavailable);
        if (route.CurrentLife is not { } life) return new(UndoSegmentStatus.NoActiveLife);
        var segment = route.Segments.LastOrDefault();
        if (segment is null || segment.LifeId != life.Id || segment.ObsSessionId != session.Id ||
            segment.EndTimestamp != life.PendingStartTimestamp) return new(UndoSegmentStatus.NoEndPoint);
        route.Segments.Remove(segment);
        if (segment.SourceSegmentIds.Count == 0)
        {
            route.RetainedSegments.Add(segment);
            life.PendingSegmentIds.Insert(0, segment.Id);
        }
        else life.PendingSegmentIds.InsertRange(0, segment.SourceSegmentIds);
        life.PendingStartTimestamp = segment.StartTimestamp;
        RefreshCompositeSegments();
        return new(UndoSegmentStatus.Undone, segment.Id);
    }

    public bool HasCaptureConsumer(Guid id) => route.Segments.Any(s => s.Id == id || s.SourceSegmentIds.Contains(id)) ||
        route.CurrentLife?.PendingSegmentIds.Contains(id) == true;

    public long PendingCaptureStartTimestamp => route.CurrentLife is { } life
        ? life.PendingSegmentIds.Count > 0
            ? route.RetainedSegments.Single(s => s.Id == life.PendingSegmentIds[^1]).EndTimestamp
            : life.PendingStartTimestamp
        : 0;

    /// <summary>Updates logical readiness and references after an acquisition callback. Raw sources stay
    /// on their acquisition records until each cut is validated; composites expose exact ordered clips.</summary>
    public void RefreshCompositeSegments()
    {
        var retained = route.RetainedSegments.ToDictionary(s => s.Id);
        foreach (var segment in route.Segments.Where(s => s.SourceSegmentIds.Count > 0))
        {
            var sources = segment.SourceSegmentIds.Select(id => retained[id]).ToArray();
            segment.Status = sources.Any(s => s.Status == SegmentStatus.SaveFailed) ? SegmentStatus.SaveFailed :
                sources.All(s => s.Status == SegmentStatus.Saved) ? SegmentStatus.Saved : SegmentStatus.Recorded;
            segment.FailureReason = sources.FirstOrDefault(s => s.Status == SegmentStatus.SaveFailed)?.FailureReason;
            segment.SliceStatus = sources.Any(s => s.SliceStatus == SegmentSliceStatus.Failed) ? SegmentSliceStatus.Failed :
                sources.All(s => s.SliceStatus == SegmentSliceStatus.Succeeded) ? SegmentSliceStatus.Succeeded : SegmentSliceStatus.Pending;
            segment.SliceFailureReason = sources.FirstOrDefault(s => s.SliceStatus == SegmentSliceStatus.Failed)?.SliceFailureReason;
            segment.Media.Clear();
            if (segment.SliceStatus == SegmentSliceStatus.Succeeded)
                segment.Media.AddRange(sources.SelectMany(s => s.Media));
        }
        if (route.CurrentLife is { PendingSegmentIds.Count: > 0 } life)
        {
            life.PendingMedia.Clear();
            life.PendingMedia.AddRange(life.PendingSegmentIds.SelectMany(id => retained[id].Media));
        }
    }

    /// <summary>Release only settled acquisitions that have no logical or current-life consumer.
    /// The caller persists the removed references before deleting files. Uncertain work is retained.</summary>
    public void ReleaseUnusedCaptures()
    {
        var used = route.Segments.SelectMany(s => s.SourceSegmentIds)
            .Concat(route.CurrentLife?.PendingSegmentIds ?? []).ToHashSet();
        foreach (var source in route.RetainedSegments.Where(s => !used.Contains(s.Id)).ToArray())
        {
            var handoff = route.Handoffs.SingleOrDefault(h => h.SegmentId == source.Id);
            if (handoff is not null && handoff.Status is not (HandoffStatus.Captured or HandoffStatus.Failed or HandoffStatus.Interrupted)) continue;
            var request = (source.SaveRequestId ?? handoff?.SaveRequestId) is { } requestId
                ? route.SaveRequests.Single(r => r.Id == requestId) : null;
            // A dispatched save or cut retains its stable identity until its callback settles.
            if (request?.Status == SaveRequestStatus.Pending ||
                source.Status == SegmentStatus.Saved && source.SliceStatus == SegmentSliceStatus.Pending) continue;
            // Failed/unknown sources may still appear on disk. Mark them discarded but keep the request
            // and media as recovery evidence; only verified cuts may release their raw media.

            if (request is not null && source.SliceStatus != SegmentSliceStatus.Succeeded)
                request.PreserveSourceMedia = true;
            route.RetainedSegments.Remove(source);
            if (handoff is not null)
            {
                handoff.SegmentId = null;
                if (source.SliceStatus == SegmentSliceStatus.Succeeded) handoff.Status = HandoffStatus.Discarded;
                else
                {
                    handoff.Status = HandoffStatus.Failed;
                    handoff.FailureReason ??= source.SliceFailureReason ?? source.FailureReason ??
                        "Discarded logical boundary; unverified source files were retained.";
                }
            }
            if (request is not null && !route.CaptureSegments.Any(s => s.SaveRequestId == request.Id))
                request.Discarded = true;
        }
    }
}
