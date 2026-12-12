using System.Text.Json;
using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Persistence;

/// <summary>The game is the manifest writer; workers read immutable job snapshots later.</summary>
public sealed class ManifestStore
{
    public string RootDirectory { get; }
    public string RoutesDirectory => Path.Combine(RootDirectory, "routes");
    public string JobsDirectory => Path.Combine(RootDirectory, "jobs");
    public string ObsRecoveryPath => Path.Combine(RootDirectory, "obs-directory-recovery.json");

    public ManifestStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string GetManifestPath(Guid routeId) =>
        FindExistingManifestPath(routeId) ?? LegacyManifestPath(routeId);

    public RouteManifest Load(Guid routeId)
    {
        var route = AtomicJsonFile.Read<RouteManifest>(GetManifestPath(routeId));
        Validate(route);
        if (route.RouteId != routeId)
            throw new InvalidDataException("The manifest route ID does not match its directory.");
        return route;
    }

    public void Save(RouteManifest route)
    {
        Validate(route);
        route.UpdatedAtUtc = DateTimeOffset.UtcNow;
        var path = FindExistingManifestPath(route.RouteId) ?? NewManifestPath(route);
        AtomicJsonFile.Write(path, route);
    }

    /// <summary>Delete a closed route only when its OBS sessions stopped and it has no recoverable work or media.</summary>
    public bool DeleteIfEmptyClosedRoute(Guid routeId)
    {
        var manifestPath = GetManifestPath(routeId);
        if (!File.Exists(manifestPath)) return false;

        var route = Load(routeId);
        if (route.Status is not (RouteStatus.Ended or RouteStatus.Completed or RouteStatus.Resumable) || route.CurrentLife is not null ||
            route.Segments.Count != 0 || route.RetainedSegments.Count != 0 || route.SaveRequests.Count != 0 || route.Media.Count != 0 ||
            route.Handoffs.Any(h => h.Status is not (HandoffStatus.Captured or HandoffStatus.Discarded or HandoffStatus.Failed) ||
                h.Status == HandoffStatus.Failed && h.StopAttempted && h.Recording is null) ||
            route.ObsSessions.Count == 0 || route.ObsSessions.Any(session =>
                session.ReplayBufferWasActive || session.RecordingWasActive || session.EndedAtUtc is null))
            return false;

        Directory.Delete(Path.GetDirectoryName(manifestPath)!, recursive: true);
        return true;
    }

    public IEnumerable<Guid> EnumerateRouteIds()
    {
        var ids = new HashSet<Guid>();
        if (!Directory.Exists(RoutesDirectory)) return ids;

        // Keep recognizing the original routes/<guid>/manifest.json layout even if its JSON is damaged.
        foreach (var directory in Directory.EnumerateDirectories(RoutesDirectory).Order(StringComparer.Ordinal))
            if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var routeId) &&
                File.Exists(Path.Combine(directory, "manifest.json")))
                ids.Add(routeId);

        // New routes use a readable directory name; the manifest remains the source of the stable ID.
        foreach (var path in EnumerateManifestPaths())
        {
            try
            {
                var route = AtomicJsonFile.Read<RouteManifest>(path);
                if (route.RouteId != Guid.Empty) ids.Add(route.RouteId);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { }
        }
        return ids.OrderBy(id => id.ToString("N"), StringComparer.Ordinal);
    }

    public void SaveObsRecovery(ObsDirectoryRecoveryRecord record) => AtomicJsonFile.Write(ObsRecoveryPath, record);
    public ObsDirectoryRecoveryRecord? LoadObsRecovery() => File.Exists(ObsRecoveryPath)
        ? AtomicJsonFile.Read<ObsDirectoryRecoveryRecord>(ObsRecoveryPath) : null;
    public void ClearObsRecovery() => File.Delete(ObsRecoveryPath);

    public string GetJobDirectory(Guid jobId) => Path.Combine(JobsDirectory, jobId.ToString("N"));
    public string GetJobRequestPath(Guid jobId) => Path.Combine(GetJobDirectory(jobId), "request.json");
    public string GetJobResultPath(Guid jobId) => Path.Combine(GetJobDirectory(jobId), "result.json");

    public void SaveJobStatus(BackgroundJobStatus status) =>
        AtomicJsonFile.Write(Path.Combine(GetJobDirectory(status.JobId), "status.json"), status);

    public IEnumerable<string> EnumerateJobStatusPaths() => Directory.Exists(JobsDirectory)
        ? Directory.EnumerateFiles(JobsDirectory, "status.json", SearchOption.AllDirectories)
        : [];

    private string LegacyManifestPath(Guid routeId) =>
        Path.Combine(RoutesDirectory, routeId.ToString("N"), "manifest.json");

    private string? FindExistingManifestPath(Guid routeId)
    {
        var legacy = LegacyManifestPath(routeId);
        if (File.Exists(legacy)) return legacy;

        foreach (var path in EnumerateManifestPaths())
        {
            try
            {
                var route = AtomicJsonFile.Read<RouteManifest>(path);
                if (route.RouteId == routeId) return path;
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private string NewManifestPath(RouteManifest route)
    {
        var stem = RouteNaming.RouteStem(route);
        var directory = Path.Combine(RoutesDirectory, stem);
        var candidate = Path.Combine(directory, "manifest.json");
        if (!File.Exists(candidate)) return candidate;

        var disambiguated = Path.Combine(RoutesDirectory, $"{stem}_{route.RouteId:N}"[..(stem.Length + 1 + 8)], "manifest.json");
        return File.Exists(disambiguated)
            ? Path.Combine(RoutesDirectory, $"{stem}_{route.RouteId:N}", "manifest.json")
            : disambiguated;
    }

    private IEnumerable<string> EnumerateManifestPaths() => Directory.Exists(RoutesDirectory)
        ? Directory.EnumerateFiles(RoutesDirectory, "manifest.json", SearchOption.AllDirectories)
        : [];

    private static void Validate(RouteManifest route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.SchemaVersion != RouteManifest.CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported manifest schema: {route.SchemaVersion}.");
        if (route.RouteId == Guid.Empty || string.IsNullOrWhiteSpace(route.MapSid))
            throw new InvalidDataException("A route must have a non-empty ID and map SID.");
        if (route.ObsSessions is null || route.Segments is null || route.RetainedSegments is null ||
            route.Media is null || route.SaveRequests is null || route.Handoffs is null)
            throw new InvalidDataException("Manifest collections cannot be null.");

        var allSegments = route.AllSegments.ToArray();
        if (route.Handoffs.Any(h => h is null) || route.ObsSessions.Any(s => s is null || s.Clock is null || s.Clock.Frequency <= 0) ||
            allSegments.Any(s => s is null || s.Media is null || s.SourceSegmentIds is null || s.EndTimestamp < s.StartTimestamp) ||
            route.Media.Any(m => m is null || !Path.IsPathFullyQualified(m.FilePath)) ||
            route.SaveRequests.Any(r => r is null || r.ExistingFiles is null ||
                !Path.IsPathFullyQualified(r.ExpectedDirectory) || r.DeadlineUtc < r.RequestedAtUtc ||
                // In-flight work must retain its acquisition association until its callback settles.
                // A failed abandoned request remains as history and must protect unknown source footage.
                r.Discarded && r.Status != SaveRequestStatus.Saved &&
                    !(r.Status == SaveRequestStatus.Failed && r.PreserveSourceMedia)) ||
            route.CurrentLife is { PendingMedia: null } || route.CurrentLife is { PendingSegmentIds: null })
            throw new InvalidDataException("The manifest contains invalid clock, interval, path, or collection data.");

        var sessionIds = route.ObsSessions.Select(s => s.Id).ToHashSet();
        var mediaById = route.Media.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        var requestIds = route.SaveRequests.Select(r => r.Id).ToHashSet();
        var segmentIds = allSegments.Select(s => s.Id).ToHashSet();
        if (sessionIds.Count != route.ObsSessions.Count || mediaById.Count != route.Media.Count ||
            requestIds.Count != route.SaveRequests.Count || segmentIds.Count != allSegments.Length ||
            sessionIds.Contains(Guid.Empty) || mediaById.ContainsKey(Guid.Empty) || requestIds.Contains(Guid.Empty) ||
            segmentIds.Contains(Guid.Empty) || route.LastCaptureSequence < 0)
            throw new InvalidDataException("Manifest identifiers must be non-empty and unique.");

        var captures = route.CaptureSegments.ToArray();
        var sequencedCaptures = captures.Where(s => s.Sequence > 0).ToArray();
        if (captures.Any(s => s.Sequence < 0) || route.RetainedSegments.Any(s => s.Sequence <= 0) ||
            sequencedCaptures.Select(s => s.Sequence).Distinct().Count() != sequencedCaptures.Length ||
            sequencedCaptures.Any(s => s.Sequence > route.LastCaptureSequence) ||
            route.Segments.Any(s => s.SourceSegmentIds.Count > 0 && s.Sequence != 0) ||
            route.RetainedSegments.Any(s => s.SourceSegmentIds.Count > 0))
            throw new InvalidDataException("Capture sequence or logical source metadata is invalid.");

        var retainedById = route.RetainedSegments.Where(s => s.SourceSegmentIds.Count == 0).ToDictionary(s => s.Id);
        var sourceUseCounts = new Dictionary<Guid, int>();
        foreach (var composite in route.Segments.Where(s => s.SourceSegmentIds.Count > 0))
        {
            if (composite.SourceSegmentIds.Count < 2 || composite.SourceSegmentIds.Distinct().Count() != composite.SourceSegmentIds.Count)
                throw new InvalidDataException("A composite segment must contain distinct acquisition records.");
            var sources = new List<LogicalSegment>();
            foreach (var sourceId in composite.SourceSegmentIds)
            {
                if (!retainedById.TryGetValue(sourceId, out var source))
                    throw new InvalidDataException("A composite segment refers to a missing retained acquisition record.");
                sourceUseCounts[sourceId] = sourceUseCounts.GetValueOrDefault(sourceId) + 1;
                sources.Add(source);
            }
            if (sources[0].StartTimestamp != composite.StartTimestamp || sources[^1].EndTimestamp != composite.EndTimestamp ||
                sources.Any(source => source.LifeId != composite.LifeId || source.ObsSessionId != composite.ObsSessionId) ||
                sources.Zip(sources.Skip(1)).Any(pair => pair.First.EndTimestamp != pair.Second.StartTimestamp ||
                    pair.First.Sequence >= pair.Second.Sequence))
                throw new InvalidDataException("Composite source coverage must be ordered, contiguous, and from one life and OBS session.");
        }

        var handoffIds = route.Handoffs.Select(h => h.Id).ToHashSet();
        if (handoffIds.Count != route.Handoffs.Count || handoffIds.Contains(Guid.Empty) ||
            route.Handoffs.Any(h => !sessionIds.Contains(h.ObsSessionId) || h.LifeId == Guid.Empty ||
                h.StartTimestamp < 0 || h.RequestedAtTimestamp < h.StartTimestamp || h.ExistingRecordingFiles is null ||
                h.EndTimestamp is { } end && end < h.StartTimestamp ||
                h.SaveRequestId is { } save && !requestIds.Contains(save) ||
                h.ReplayMediaId is { } replay && !mediaById.ContainsKey(replay) ||
                h.RecordingMediaId is { } recording && !mediaById.ContainsKey(recording) ||
                h.SegmentId is { } segment && !captures.Any(s => s.Id == segment && s.HandoffId == h.Id)))
            throw new InvalidDataException("A handoff contains invalid timing or foreign references.");

        if (route.Media.Any(m => !sessionIds.Contains(m.ObsSessionId) ||
                (m.SaveRequestId is { } requestId && !requestIds.Contains(requestId))) ||
            route.SaveRequests.Any(r => !sessionIds.Contains(r.ObsSessionId)) ||
            allSegments.Any(s => s.Id == Guid.Empty || s.LifeId == Guid.Empty ||
                !sessionIds.Contains(s.ObsSessionId) || (s.HandoffId is { } handoff && !handoffIds.Contains(handoff)) ||
                (s.SaveRequestId is { } requestId && !requestIds.Contains(requestId)) ||
                !ValidReferences(s.Media, s.ObsSessionId)) ||
            (route.CurrentLife is { } life && (life.Id == Guid.Empty || !sessionIds.Contains(life.ObsSessionId) ||
                life.PendingStartTimestamp < life.StartedAtTimestamp || !ValidReferences(life.PendingMedia, life.ObsSessionId) ||
                life.PendingSegmentIds.Distinct().Count() != life.PendingSegmentIds.Count ||
                life.PendingSegmentIds.Any(id => !retainedById.TryGetValue(id, out var source) ||
                    source.LifeId != life.Id || source.ObsSessionId != life.ObsSessionId) ||
                life.PendingSegmentIds.Count > 0 && retainedById[life.PendingSegmentIds[0]].StartTimestamp != life.PendingStartTimestamp ||
                life.PendingSegmentIds.Select(id => retainedById[id]).Zip(life.PendingSegmentIds.Skip(1).Select(id => retainedById[id]))
                    .Any(pair => pair.First.EndTimestamp != pair.Second.StartTimestamp || pair.First.Sequence >= pair.Second.Sequence))))
            throw new InvalidDataException("A manifest interval or reference does not belong to the recorded session.");

        foreach (var id in sourceUseCounts.Keys.Concat(route.CurrentLife?.PendingSegmentIds ?? []).Distinct())
            sourceUseCounts[id] = sourceUseCounts.GetValueOrDefault(id) + (route.CurrentLife?.PendingSegmentIds.Contains(id) == true ? 1 : 0);
        if (sourceUseCounts.Values.Any(count => count > 1))
            throw new InvalidDataException("A retained acquisition record cannot feed multiple logical intervals.");

        bool ValidReferences(List<MediaReference> references, Guid sessionId) => references.All(reference =>
            reference is not null && reference.EndTimestamp >= reference.StartTimestamp &&
            ((reference.StartSeconds is null && reference.EndSeconds is null) ||
                (reference.StartSeconds is { } start && reference.EndSeconds is { } end &&
                    double.IsFinite(start) && double.IsFinite(end) && start >= 0 && end > start)) &&
            mediaById.TryGetValue(reference.MediaId, out var media) && media.ObsSessionId == sessionId);
    }
}
