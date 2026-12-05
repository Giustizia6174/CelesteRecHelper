using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

/// <summary>Counts media uses by live logical intervals, pending undo sources and unresolved work.</summary>
public static class MediaReferences
{
    public static IReadOnlyDictionary<Guid, int> Count(RouteManifest route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var counts = route.Media.ToDictionary(media => media.Id, _ => 0);
        void Add(IEnumerable<MediaReference> references)
        {
            foreach (var reference in references)
                if (counts.ContainsKey(reference.MediaId)) counts[reference.MediaId]++;
        }

        var composites = route.Segments.Where(segment => segment.SourceSegmentIds.Count > 0).ToArray();
        var usedByComposite = composites.SelectMany(segment => segment.SourceSegmentIds).ToHashSet();
        var pendingIds = route.CurrentLife?.PendingSegmentIds.ToHashSet() ?? [];
        foreach (var segment in route.Segments) Add(segment.Media);

        foreach (var source in route.RetainedSegments)
        {
            var hasCompleteComposite = composites.Any(segment =>
                segment.SourceSegmentIds.Contains(source.Id) && segment.SliceStatus == SegmentSliceStatus.Succeeded);
            var pendingForLife = pendingIds.Contains(source.Id);
            var stillProcessingOrUncertain = source.Status != SegmentStatus.Saved ||
                source.SliceStatus != SegmentSliceStatus.Succeeded;
            if (pendingForLife || !hasCompleteComposite && (usedByComposite.Contains(source.Id) || stillProcessingOrUncertain))
                Add(source.Media);
        }

        // Older manifests predate PendingSegmentIds; keep their explicit references alive.
        if (route.CurrentLife is { PendingSegmentIds.Count: 0 } life) Add(life.PendingMedia);
        foreach (var handoff in route.Handoffs.Where(handoff =>
            handoff.Status is not (HandoffStatus.Captured or HandoffStatus.Discarded)))
        {
            if (handoff.ReplayMediaId is { } replay && counts.ContainsKey(replay)) counts[replay]++;
            if (handoff.RecordingMediaId is { } recording && counts.ContainsKey(recording)) counts[recording]++;
        }
        foreach (var media in route.Media.Where(m => m.Kind != MediaKind.SegmentClip &&
            route.SaveRequests.Any(r => r.Id == m.SaveRequestId && r.PreserveSourceMedia))) counts[media.Id]++;
        return counts;
    }

    public static bool IsPathReferenced(RouteManifest route, string path)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var counts = Count(route);
        var fullPath = Path.GetFullPath(path);
        return route.Media.Any(media => comparer.Equals(Path.GetFullPath(media.FilePath), fullPath) && counts[media.Id] > 0);
    }
}
