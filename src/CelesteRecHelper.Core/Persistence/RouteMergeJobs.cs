using System.Diagnostics;
using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Persistence;

public sealed class RouteMergeJobs(ManifestStore store)
{
    public static MergeReadiness Check(RouteManifest route)
    {
        if (route.Status == RouteStatus.Recording) return MergeReadiness.Recording;
        if (route.Segments.Count == 0) return MergeReadiness.Empty;
        if (route.Segments.Any(segment => segment.Status != SegmentStatus.Saved)) return MergeReadiness.Unsaved;
        if (route.Segments.Any(segment => segment.SliceStatus != SegmentSliceStatus.Succeeded)) return MergeReadiness.Uncut;
        foreach (var segment in route.Segments)
        {
            if (segment.Media.Count == 0) return MergeReadiness.InvalidReferences;
            var next = segment.StartTimestamp;
            foreach (var reference in segment.Media)
            {
                var media = route.Media.SingleOrDefault(asset => asset.Id == reference.MediaId);
                if (media is null || media.Kind != MediaKind.SegmentClip || media.ObsSessionId != segment.ObsSessionId ||
                    !Path.IsPathFullyQualified(media.FilePath) || reference.StartTimestamp != next ||
                    reference.EndTimestamp <= reference.StartTimestamp || reference.StartSeconds is not { } start ||
                    reference.EndSeconds is not { } end || !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start)
                    return MergeReadiness.InvalidReferences;
                next = reference.EndTimestamp;
            }
            if (next != segment.EndTimestamp) return MergeReadiness.InvalidReferences;
        }
        return route.ObsSessions.Count == 0 ? MergeReadiness.InvalidReferences : MergeReadiness.Ready;
    }

    public BackgroundJobStatus Create(RouteManifest route, int crf)
    {
        if (Check(route) != MergeReadiness.Ready) throw new InvalidOperationException($"Route cannot be merged: {Check(route)}.");
        if (crf is < 0 or > 51) throw new ArgumentOutOfRangeException(nameof(crf));
        var jobId = Guid.NewGuid();
        var partial = route.Status != RouteStatus.Completed;
        var stem = RouteNaming.RouteStem(route);
        var completedDirectory = Path.Combine(route.ObsSessions[^1].OutputDirectory, "CelesteRecHelper", "Completed");
        var outputPath = NextOutputPath(completedDirectory, stem, partial);
        var request = new RouteMergeRequest
        {
            JobId = jobId, RouteId = route.RouteId, MapName = route.MapName, MapSid = route.MapSid,
            AreaMode = route.AreaMode, RouteCreatedAtUtc = route.CreatedAtUtc, Partial = partial, Crf = crf,
            OutputPath = outputPath,
            // Capture sequence is global across resumed OBS sessions, so it orders the whole route correctly.
            Clips = route.Segments.OrderBy(segment => segment.Sequence)
                .SelectMany(segment => segment.Media.Select(reference => (segment, reference)))
                .Select((part, index) => new RouteMergeClip
                {
                    SegmentId = part.segment.Id, Sequence = index + 1,
                    FilePath = route.Media.Single(media => media.Id == part.reference.MediaId).FilePath,
                    StartSeconds = part.reference.StartSeconds!.Value, EndSeconds = part.reference.EndSeconds!.Value
                }).ToList()
        };
        var requestPath = store.GetJobRequestPath(jobId);
        AtomicJsonFile.Write(requestPath, request);
        var status = new BackgroundJobStatus
        {
            JobId = jobId, RouteId = route.RouteId, Kind = "route-merge", State = BackgroundJobState.Pending,
            RequestPath = requestPath, ResultPath = store.GetJobResultPath(jobId), TotalSegments = route.Segments.Count, Phase = "pending"
        };
        store.SaveJobStatus(status);
        return status;
    }

    private static string NextOutputPath(string directory, string stem, bool partial)
    {
        Directory.CreateDirectory(directory);
        var suffix = partial ? "_partial" : string.Empty;
        var baseName = stem + suffix;
        var candidate = Path.Combine(directory, baseName + ".mkv");
        for (var version = 2; File.Exists(candidate); version++)
            candidate = Path.Combine(directory, $"{baseName}-{version:00}.mkv");
        return candidate;
    }

    public static bool IsRunning(BackgroundJobStatus job)
    {
        if (job.State is not (BackgroundJobState.Pending or BackgroundJobState.Running) ||
            job.WorkerProcessId is not { } id || job.WorkerStartedAtUtc is not { } started) return false;
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited && Math.Abs((process.StartTime.ToUniversalTime() - started.UtcDateTime).TotalSeconds) < 1;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}
