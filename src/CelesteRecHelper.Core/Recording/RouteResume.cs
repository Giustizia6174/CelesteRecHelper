using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

public enum ResumeDecision { Resume, NoCandidate, RespawnMismatch, Ambiguous }

public sealed record ResumeResult(ResumeDecision Decision, RouteManifest? Route = null);

/// <summary>What to do when a route starts: rejoin at most one route, and close every other resumable route of the
/// same save slot (the game keeps only one saved session per slot, so they can never be continued).</summary>
public sealed record ResumePlan(ResumeDecision Decision, RouteManifest? Resume, IReadOnlyList<RouteManifest> Close);

/// <summary>
/// Save-and-quit keeps a route open as Resumable. Continuing the same save slot and map from the saved session
/// rejoins it with a fresh OBS session; anything else starts a new route. Timestamps never cross sessions:
/// every segment and media item stays tied to the OBS session (and clock) it was captured in.
/// </summary>
public static class RouteResume
{
    /// <summary>Respawn points are game pixels; the saved and restored positions should match exactly.</summary>
    public const float RespawnTolerance = 1f;

    /// <summary>Mark a route resumable at save-and-quit. Only routes with confirmed content are worth resuming.</summary>
    public static bool MarkResumable(RouteManifest route, ResumePoint point)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(point);
        if (route.Status != RouteStatus.Ended || route.CurrentLife is not null || route.Segments.Count == 0 ||
            !IsSettled(route)) return false;
        route.Status = RouteStatus.Resumable;
        route.ResumePoint = point;
        return true;
    }

    /// <summary>Choose the route to rejoin when the game continues a saved session. Only a continue from the
    /// saved session (fromSaveData) qualifies; a new chapter start always gets a new route.</summary>
    public static ResumeResult Find(IEnumerable<RouteManifest> routes, RouteIdentity identity, ResumePoint point, bool fromSaveData)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(point);
        if (!fromSaveData) return new(ResumeDecision.NoCandidate);
        if (identity.SaveSlot < 0) return new(ResumeDecision.NoCandidate); // debug mode has no save file
        var candidates = routes.Where(r => r.Status == RouteStatus.Resumable && IsSettled(r) && r.SaveSlot == identity.SaveSlot &&
            r.MapSid == identity.MapSid && r.AreaMode == identity.AreaMode).ToList();
        if (candidates.Count == 0) return new(ResumeDecision.NoCandidate);
        var matching = candidates.Where(r => r.ResumePoint is { } saved && Matches(saved, point)).ToList();
        return matching.Count switch
        {
            0 => new(ResumeDecision.RespawnMismatch, candidates.OrderByDescending(r => r.UpdatedAtUtc).First()),
            1 => new(ResumeDecision.Resume, matching[0]),
            _ => new(ResumeDecision.Ambiguous)
        };
    }

    public static ResumePlan PlanStart(IEnumerable<RouteManifest> routes, RouteIdentity identity, ResumePoint point, bool fromSaveData)
    {
        var all = routes.ToList();
        var found = Find(all, identity, point, fromSaveData);
        var resume = found.Decision == ResumeDecision.Resume ? found.Route : null;
        var close = identity.SaveSlot < 0 ? [] : all.Where(r => r.Status == RouteStatus.Resumable &&
            r.SaveSlot == identity.SaveSlot && !ReferenceEquals(r, resume)).ToList();
        return new(found.Decision, resume, close);
    }

    /// <summary>Undo a <see cref="Reopen"/> when capture could not start, so the route can still be resumed later.
    /// The added session is removed only if nothing was recorded with it.</summary>
    public static void Revert(RouteManifest route, Guid sessionId, ResumePoint point)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.AllSegments.Any(s => s.ObsSessionId == sessionId) || route.Media.Any(m => m.ObsSessionId == sessionId) ||
            route.SaveRequests.Any(r => r.ObsSessionId == sessionId) || route.Handoffs.Any(h => h.ObsSessionId == sessionId))
            return; // something was captured; keep the session and let the route end normally
        route.ObsSessions.RemoveAll(s => s.Id == sessionId);
        route.CurrentLife = null;
        route.Status = RouteStatus.Resumable;
        route.ResumePoint = point;
    }

    /// <summary>No save request or long-segment handoff is still unresolved; a new session can safely start.</summary>
    public static bool IsSettled(RouteManifest route) =>
        route.SaveRequests.All(r => r.Status != SaveRequestStatus.Pending) &&
        route.Handoffs.All(h => h.Status is HandoffStatus.Captured or HandoffStatus.Discarded or HandoffStatus.Failed);

    /// <summary>Reopen a resumable route with a new OBS session. The caller persists and then starts capture.</summary>
    public static void Reopen(RouteManifest route, ObsSession session)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(session);
        if (route.Status != RouteStatus.Resumable)
            throw new InvalidOperationException("Only a resumable route can be reopened.");
        if (route.ObsSessions.Any(s => s.Id == session.Id))
            throw new InvalidOperationException("Each resume must use a new OBS session.");
        route.ObsSessions.Add(session);
        route.Status = RouteStatus.Recording;
        route.ResumePoint = null;
        route.LastFailure = null;
        route.UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>A route that was resumable but is not continued (a different start, another map) is closed.</summary>
    public static bool Close(RouteManifest route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.Status != RouteStatus.Resumable) return false;
        route.Status = RouteStatus.Ended;
        route.ResumePoint = null;
        return true;
    }

    private static bool Matches(ResumePoint saved, ResumePoint now) =>
        saved.Level == now.Level &&
        (saved.RespawnX, saved.RespawnY, now.RespawnX, now.RespawnY) switch
        {
            (null, null, null, null) => true,
            ({ } sx, { } sy, { } nx, { } ny) => Math.Abs(sx - nx) <= RespawnTolerance && Math.Abs(sy - ny) <= RespawnTolerance,
            _ => false
        };
}
