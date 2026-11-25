using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

/// <summary>The caller must persist clip references before removing any original replay or recording source.</summary>
public static class SegmentCutFiles
{
    public static int RemoveUnusedReplays(SegmentStateMachine machine, Action<RouteManifest> persist)
    {
        var route = machine.Route;
        var removed = 0;
        foreach (var source in route.Media.Where(media => media.Kind is MediaKind.ReplayBuffer or MediaKind.Recording).ToArray())
        {
            var handoff = route.Handoffs.SingleOrDefault(h => h.ReplayMediaId == source.Id || h.RecordingMediaId == source.Id);
            if (handoff is not null && handoff.Status is not (HandoffStatus.Captured or HandoffStatus.Discarded)) continue;
            var segments = route.Segments.Where(segment => handoff is not null
                ? segment.Id == handoff.SegmentId : source.SaveRequestId is not null && segment.SaveRequestId == source.SaveRequestId).ToArray();
            if ((segments.Length == 0 && handoff?.Status != HandoffStatus.Discarded) || segments.Any(segment => segment.SliceStatus != SegmentSliceStatus.Succeeded) ||
                route.Segments.Any(segment => segment.Media.Any(reference => reference.MediaId == source.Id)) ||
                route.CurrentLife?.PendingMedia.Any(reference => reference.MediaId == source.Id) == true)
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
}
