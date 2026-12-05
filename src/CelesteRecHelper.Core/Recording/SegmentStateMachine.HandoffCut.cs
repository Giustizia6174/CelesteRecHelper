using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

public sealed partial class SegmentStateMachine
{
    private SegmentCutRequest CreateHandoffCutRequest(Guid requestId)
    {
        var request = GetRequest(requestId);
        var handoff = route.Handoffs.Single(h => h.SaveRequestId == requestId);
        if (handoff.Status != HandoffStatus.Captured || request.Status != SaveRequestStatus.Saved ||
            handoff.Recording is null || handoff.SegmentId is null)
            throw new InvalidOperationException("Both handoff sources must be finalized before cutting.");
        var segment = route.CaptureSegments.Single(s => s.Id == handoff.SegmentId);
        var replay = route.Media.SingleOrDefault(m => m.Id == handoff.ReplayMediaId);
        var recording = route.Media.SingleOrDefault(m => m.Id == handoff.RecordingMediaId);
        if (segment.Status != SegmentStatus.Saved || segment.SliceStatus == SegmentSliceStatus.Succeeded ||
            replay is not { Kind: MediaKind.ReplayBuffer } || recording is not { Kind: MediaKind.Recording })
            throw new InvalidOperationException("The handoff has no pending segment or its raw sources are missing.");
        return new SegmentCutRequest
        {
            RouteId = route.RouteId, SaveRequestId = request.Id, SourceMediaId = replay.Id,
            ObsSessionId = session.Id, SourcePath = replay.FilePath, OutputDirectory = session.OutputDirectory,
            MapName = route.MapName, MapSid = route.MapSid, AreaMode = route.AreaMode,
            RouteCreatedAtUtc = route.CreatedAtUtc, ClockFrequency = session.Clock.Frequency,
            SaveRequestedAtTimestamp = request.RequestedAtTimestamp,
            Recording = new RecordingCutSource
            {
                MediaId = recording.Id, FilePath = recording.FilePath,
                StartedAtTimestamp = handoff.Recording.Start.StartedAtTimestamp
            },
            Segments = [new SegmentCutItem
            {
                SegmentId = segment.Id, Sequence = segment.Sequence,
                StartTimestamp = segment.StartTimestamp, EndTimestamp = segment.EndTimestamp
            }]
        };
    }

    private SegmentCutApplyResult ApplyHandoffCutResult(SegmentCutResult result)
    {
        var input = CreateHandoffCutRequest(result.SaveRequestId);
        var segment = route.CaptureSegments.Single(s => s.Id == input.Segments[0].SegmentId);
        if (result.RouteId != route.RouteId || result.ObsSessionId != session.Id ||
            result.SourceMediaId != input.SourceMediaId || result.RecordingMediaId != input.Recording!.MediaId ||
            !PathComparer.Equals(Path.GetFullPath(result.SourcePath), Path.GetFullPath(input.SourcePath)) ||
            result.Segments.Count != 1 || result.Segments[0].SegmentId != segment.Id ||
            result.Segments[0].Sequence != input.Segments[0].Sequence)
            throw new ArgumentException("The cut result does not identify this handoff.", nameof(result));
        var item = result.Segments[0];
        if (!item.Succeeded)
        {
            OnCutFailed(result.SaveRequestId, item.Error ?? "The long segment could not be cut.");
            return new SegmentCutApplyResult(null, null);
        }
        if (item.Parts.Count is < 1 or > 2 || item.Parts[0].SourceMediaId != input.SourceMediaId ||
            item.Parts.Count == 1 && segment.EndTimestamp > input.SaveRequestedAtTimestamp ||
            item.Parts.Count == 2 && (item.Parts[1].SourceMediaId != input.Recording.MediaId ||
                result.Seam?.Status != OverlapStatus.Verified))
            throw new ArgumentException("The long segment requires ordered sources and a verified seam.", nameof(result));
        var next = segment.StartTimestamp;
        var outputs = new HashSet<string>(PathComparer);
        foreach (var part in item.Parts)
        {
            if (part.StartTimestamp != next || part.EndTimestamp <= part.StartTimestamp ||
                !Path.IsPathFullyQualified(part.FilePath) || !outputs.Add(Path.GetFullPath(part.FilePath)) ||
                PathComparer.Equals(Path.GetFullPath(part.FilePath), Path.GetFullPath(input.SourcePath)) ||
                PathComparer.Equals(Path.GetFullPath(part.FilePath), Path.GetFullPath(input.Recording.FilePath)) ||
                !PathComparer.Equals(Path.GetFullPath(part.Probe.FilePath), Path.GetFullPath(part.FilePath)) ||
                part.Probe.FileSizeBytes <= 0 || !double.IsFinite(part.Probe.DurationSeconds) || part.Probe.DurationSeconds <= 0 ||
                !double.IsFinite(part.StartSeconds) || !double.IsFinite(part.EndSeconds) ||
                part.StartSeconds < 0 || part.EndSeconds <= part.StartSeconds || part.EndSeconds > part.Probe.DurationSeconds + 0.1 ||
                Math.Abs(part.EndSeconds - part.StartSeconds - (part.EndTimestamp - part.StartTimestamp) / (double)session.Clock.Frequency) > 0.01 ||
                route.Media.Any(m => PathComparer.Equals(Path.GetFullPath(m.FilePath), Path.GetFullPath(part.FilePath)) &&
                    (m.Kind != MediaKind.SegmentClip || m.ObsSessionId != session.Id)))
                throw new ArgumentException("A handoff cut has invalid coverage, media bounds, or output paths.", nameof(result));
            next = part.EndTimestamp;
        }
        if (next != segment.EndTimestamp)
            throw new ArgumentException("The long segment cut does not cover the whole confirmed interval.", nameof(result));
        var references = new List<MediaReference>();
        foreach (var part in item.Parts)
        {
            var media = route.Media.SingleOrDefault(m => PathComparer.Equals(Path.GetFullPath(m.FilePath), Path.GetFullPath(part.FilePath)));
            if (media is null)
            {
                media = new MediaAsset
                {
                    ObsSessionId = session.Id, FilePath = Path.GetFullPath(part.FilePath), Kind = MediaKind.SegmentClip,
                    SaveRequestId = result.SaveRequestId, Probe = part.Probe
                };
                route.Media.Add(media);
            }
            references.Add(new MediaReference
            {
                MediaId = media.Id, StartTimestamp = part.StartTimestamp, EndTimestamp = part.EndTimestamp,
                StartSeconds = part.StartSeconds, EndSeconds = part.EndSeconds
            });
        }
        segment.Media.Clear();
        segment.Media.AddRange(references);
        segment.SliceStatus = SegmentSliceStatus.Succeeded;
        segment.SliceFailureReason = null;
        route.Handoffs.Single(h => h.SaveRequestId == result.SaveRequestId).Seam = result.Seam;
        RefreshCompositeSegments();
        return new SegmentCutApplyResult(null, null);
    }
}
