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
        if (route.Status is not (RouteStatus.Ended or RouteStatus.Completed) || route.CurrentLife is not null ||
            route.Segments.Count != 0 || route.SaveRequests.Count != 0 || route.Media.Count != 0 ||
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
        if (route.ObsSessions is null || route.Segments is null || route.Media is null || route.SaveRequests is null || route.Handoffs is null)
            throw new InvalidDataException("Manifest collections cannot be null.");
        if (route.Handoffs.Any(h => h is null) || route.ObsSessions.Any(s => s is null || s.Clock is null || s.Clock.Frequency <= 0) ||
            route.Segments.Any(s => s is null || s.Media is null || s.EndTimestamp < s.StartTimestamp) ||
            route.Media.Any(m => m is null || !Path.IsPathFullyQualified(m.FilePath)) ||
            route.SaveRequests.Any(r => r is null || r.ExistingFiles is null ||
                !Path.IsPathFullyQualified(r.ExpectedDirectory) || r.DeadlineUtc < r.RequestedAtUtc) ||
            route.CurrentLife is { PendingMedia: null })
            throw new InvalidDataException("The manifest contains invalid clock, interval, path, or collection data.");

        var sessionIds = route.ObsSessions.Select(s => s.Id).ToHashSet();
        var mediaById = route.Media.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        var requestIds = route.SaveRequests.Select(r => r.Id).ToHashSet();
        if (sessionIds.Count != route.ObsSessions.Count || mediaById.Count != route.Media.Count ||
            requestIds.Count != route.SaveRequests.Count ||
            route.Segments.Select(s => s.Id).Distinct().Count() != route.Segments.Count ||
            sessionIds.Contains(Guid.Empty) || mediaById.ContainsKey(Guid.Empty) || requestIds.Contains(Guid.Empty))
            throw new InvalidDataException("Manifest identifiers must be non-empty and unique.");

        var handoffIds = route.Handoffs.Select(h => h.Id).ToHashSet();
        if (handoffIds.Count != route.Handoffs.Count || handoffIds.Contains(Guid.Empty) ||
            route.Handoffs.Any(h => !sessionIds.Contains(h.ObsSessionId) || h.LifeId == Guid.Empty ||
                h.StartTimestamp < 0 || h.RequestedAtTimestamp < h.StartTimestamp || h.ExistingRecordingFiles is null ||
                h.EndTimestamp is { } end && end < h.StartTimestamp ||
                h.SaveRequestId is { } save && !requestIds.Contains(save) ||
                h.ReplayMediaId is { } replay && !mediaById.ContainsKey(replay) ||
                h.RecordingMediaId is { } recording && !mediaById.ContainsKey(recording) ||
                h.SegmentId is { } segment && !route.Segments.Any(s => s.Id == segment && s.HandoffId == h.Id)))
            throw new InvalidDataException("A handoff contains invalid timing or foreign references.");

        if (route.Media.Any(m => !sessionIds.Contains(m.ObsSessionId) ||
                (m.SaveRequestId is { } requestId && !requestIds.Contains(requestId))) ||
            route.SaveRequests.Any(r => !sessionIds.Contains(r.ObsSessionId)) ||
            route.Segments.Any(s => s.Id == Guid.Empty || s.LifeId == Guid.Empty ||
                !sessionIds.Contains(s.ObsSessionId) || (s.HandoffId is { } handoff && !handoffIds.Contains(handoff)) ||
                (s.SaveRequestId is { } requestId && !requestIds.Contains(requestId)) ||
                !ValidReferences(s.Media, s.ObsSessionId)) ||
            (route.CurrentLife is { } life && (life.Id == Guid.Empty || !sessionIds.Contains(life.ObsSessionId) ||
                life.PendingStartTimestamp < life.StartedAtTimestamp || !ValidReferences(life.PendingMedia, life.ObsSessionId))))
            throw new InvalidDataException("A manifest interval or reference does not belong to the recorded session.");

        bool ValidReferences(List<MediaReference> references, Guid sessionId) => references.All(reference =>
            reference is not null && reference.EndTimestamp >= reference.StartTimestamp &&
            ((reference.StartSeconds is null && reference.EndSeconds is null) ||
                (reference.StartSeconds is { } start && reference.EndSeconds is { } end &&
                    double.IsFinite(start) && double.IsFinite(end) && start >= 0 && end > start)) &&
            mediaById.TryGetValue(reference.MediaId, out var media) && media.ObsSessionId == sessionId);
    }
}
