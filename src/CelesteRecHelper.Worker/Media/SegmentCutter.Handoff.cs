using System.Globalization;
using CelesteRecHelper.Core.Media;
using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Worker.Media;

public sealed partial class SegmentCutter
{
    private async Task<SegmentCutResult> CutHandoffAsync(SegmentCutRequest request, string directory, CancellationToken ct)
    {
        var recording = request.Recording!;
        var probe = new MediaProbe(ffprobe);
        var replay = await probe.ProbeForStreamCopyAsync(request.SourcePath, ct).ConfigureAwait(false);
        var record = await probe.ProbeForStreamCopyAsync(recording.FilePath, ct).ConfigureAwait(false);
        OverlapEvidence? seam = null;
        if (request.Segments.Any(s => s.EndTimestamp > request.SaveRequestedAtTimestamp))
        {
            // Only a bounded overlap is compared. Static or repeated footage cannot establish a unique seam.
            var verifier = new HandoffVerifier(ffmpeg, ffprobe);
            var a = await verifier.ReadHashesAsync(replay.FilePath, Math.Max(0, replay.LastVideoFrameSeconds - 8), 9, ct).ConfigureAwait(false);
            var b = await verifier.ReadHashesAsync(record.FilePath, record.FirstVideoFrameSeconds, 9, ct).ConfigureAwait(false);
            seam = OverlapMatcher.Match(a, b);
        }
        var result = new SegmentCutResult
        {
            RouteId = request.RouteId, SaveRequestId = request.SaveRequestId, SourceMediaId = request.SourceMediaId,
            ObsSessionId = request.ObsSessionId, SourcePath = request.SourcePath, RecordingMediaId = recording.MediaId,
            SourceProbe = replay, Seam = seam
        };
        foreach (var item in request.Segments.OrderBy(s => s.Sequence))
        {
            var parts = new List<SegmentCutPart>();
            try
            {
                if (item.EndTimestamp <= request.SaveRequestedAtTimestamp)
                {
                    var bounds = SourceBounds(request, item, VideoEndSeconds(replay));
                    parts.Add(await CutPartAsync(replay, request.SourceMediaId, item.StartTimestamp, item.EndTimestamp,
                        bounds.Start, bounds.End, directory, item.Sequence, "a", ct).ConfigureAwait(false));
                }
                else
                {
                    if (seam is not { Status: OverlapStatus.Verified, ReplaySeamSeconds: { } replaySeam, RecordingSeamSeconds: { } recordSeam })
                        throw new InvalidDataException("The long segment seam needs review: " + seam?.Explanation);
                    var seamTimestamp = request.SaveRequestedAtTimestamp +
                        (long)Math.Round((replaySeam - VideoEndSeconds(replay)) * request.ClockFrequency);
                    if (seamTimestamp <= item.StartTimestamp || seamTimestamp >= item.EndTimestamp)
                        throw new InvalidDataException("The verified overlap is outside this confirmed segment.");
                    var start = replaySeam - (seamTimestamp - item.StartTimestamp) / (double)request.ClockFrequency;
                    var end = recordSeam + (item.EndTimestamp - seamTimestamp) / (double)request.ClockFrequency;
                    parts.Add(await CutPartAsync(replay, request.SourceMediaId, item.StartTimestamp, seamTimestamp,
                        start, replaySeam, directory, item.Sequence, "a", ct).ConfigureAwait(false));
                    parts.Add(await CutPartAsync(record, recording.MediaId, seamTimestamp, item.EndTimestamp,
                        recordSeam, end, directory, item.Sequence, "b", ct).ConfigureAwait(false));
                }
                result.Segments.Add(new SegmentCutItemResult
                {
                    SegmentId = item.SegmentId, Sequence = item.Sequence, Succeeded = true, Parts = parts
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                result.Segments.Add(new SegmentCutItemResult { SegmentId = item.SegmentId, Sequence = item.Sequence, Error = e.Message });
            }
        }
        return result;
    }

    private async Task<SegmentCutPart> CutPartAsync(MediaProbeResult source, Guid sourceId, long startTimestamp,
        long endTimestamp, double start, double end, string directory, int sequence, string suffix, CancellationToken ct)
    {
        if (start < source.FirstVideoFrameSeconds - 0.05 || end > source.DurationSeconds + 0.1 ||
            end > source.LastVideoFrameSeconds + FrameDuration(source) + 0.1 || end <= start)
            throw new InvalidDataException("A handoff source no longer covers the complete confirmed interval.");
        var keyframes = await KeyframesAsync(source.FilePath, ct).ConfigureAwait(false);
        var keyframe = keyframes.LastOrDefault(k => k.PresentationSeconds <= start + 0.000001)
            ?? throw new InvalidDataException("No preceding keyframe covers this handoff part.");
        var output = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture,
            $"{sequence:000}_{end - start:0.0}s_{suffix}{Path.GetExtension(source.FilePath)}"));
        var clip = await EnsureClipAsync(source.FilePath, output, (start, end), keyframe, source, ct).ConfigureAwait(false);
        var clipStart = clip.FirstVideoFrameSeconds + start - keyframe.PresentationSeconds;
        var clipEnd = clipStart + end - start;
        if (clipStart < -0.001 || clipEnd > clip.DurationSeconds + 0.1)
            throw new InvalidDataException("The handoff clip does not cover its exact media bounds.");
        return new SegmentCutPart
        {
            SourceMediaId = sourceId, StartTimestamp = startTimestamp, EndTimestamp = endTimestamp,
            FilePath = output, Probe = clip, StartSeconds = Math.Max(0, clipStart), EndSeconds = clipEnd
        };
    }
}
