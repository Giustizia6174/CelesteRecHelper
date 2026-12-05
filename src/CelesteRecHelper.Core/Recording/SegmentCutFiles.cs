using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

/// <summary>The caller must persist clip references before removing any original replay or recording source.</summary>
public static class SegmentCutFiles
{
    public static int RemoveUnusedReplays(SegmentStateMachine machine, Action<RouteManifest> persist)
    {
        var route = machine.Route;
        ReleaseSettledCaptures(machine, persist);
        var removed = 0;
        foreach (var source in route.Media.Where(media => media.Kind is MediaKind.ReplayBuffer or MediaKind.Recording).ToArray())
        {
            var handoff = route.Handoffs.SingleOrDefault(h => h.ReplayMediaId == source.Id || h.RecordingMediaId == source.Id);
            if (handoff is not null && handoff.Status is not (HandoffStatus.Captured or HandoffStatus.Discarded)) continue;
            var segments = route.CaptureSegments.Where(segment => handoff is not null
                ? segment.Id == handoff.SegmentId : source.SaveRequestId is not null && segment.SaveRequestId == source.SaveRequestId).ToArray();
            if ((segments.Length == 0 && handoff?.Status != HandoffStatus.Discarded &&
                    !route.SaveRequests.Any(r => r.Id == source.SaveRequestId && r.Status == SaveRequestStatus.Saved && r.Discarded && !r.PreserveSourceMedia)) || segments.Any(segment => segment.SliceStatus != SegmentSliceStatus.Succeeded) ||
                MediaReferences.IsPathReferenced(route, source.FilePath))
                continue;
            try { File.Delete(source.FilePath); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            machine.RemoveMedia(source.Id);
            persist(route);
            removed++;
        }
        return removed;
    }

    public static int RemoveUnreferencedClips(SegmentStateMachine machine, Action<RouteManifest> persist)
    {
        ReleaseSettledCaptures(machine, persist);
        var removed = 0;
        foreach (var media in machine.Route.Media.Where(m => m.Kind == MediaKind.SegmentClip).ToArray())
        {
            if (MediaReferences.IsPathReferenced(machine.Route, media.FilePath)) continue;
            try { File.Delete(media.FilePath); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            machine.RemoveMedia(media.Id);
            persist(machine.Route);
            removed++;
        }
        return removed;
    }

    private static void ReleaseSettledCaptures(SegmentStateMachine machine, Action<RouteManifest> persist)
    {
        var route = machine.Route;
        var retainedCount = route.RetainedSegments.Count;
        machine.RefreshCompositeSegments();
        machine.ReleaseUnusedCaptures();
        if (route.RetainedSegments.Count != retainedCount) persist(route);
    }
}
