using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class RouteResumeTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    private static readonly RouteIdentity Identity = new(2, "Celeste/1-ForsakenCity", 0);
    private static readonly ResumePoint Point = new("3", 120f, 64f);

    private RouteManifest EndedRouteWithSegments(int count)
    {
        var route = workspace.NewRoute() with { CurrentLife = null };
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        machine.OnGameplayStable(100);
        for (var i = 1; i <= count; i++) machine.OnEndKey(100 + i * 100, true);
        machine.OnExit(100 + count * 100 + 50);
        return route;
    }

    private static ObsSession NewSession(RouteManifest route) =>
        route.ObsSessions[0] with { Id = Guid.NewGuid(), Clock = new RecordingClock(), EndedAtUtc = null };

    [Fact]
    public void SaveAndQuitMakesARouteWithConfirmedSegmentsResumable()
    {
        var route = EndedRouteWithSegments(2);
        Assert.True(RouteResume.MarkResumable(route, Point));
        Assert.Equal(RouteStatus.Resumable, route.Status);
        Assert.Equal(Point, route.ResumePoint);
    }

    [Fact]
    public void EmptyOrStillRecordingRoutesAreNotMadeResumable()
    {
        Assert.False(RouteResume.MarkResumable(EndedRouteWithSegments(0), Point));
        var recording = workspace.NewRoute();
        Assert.False(RouteResume.MarkResumable(recording, Point));
        Assert.Equal(RouteStatus.Recording, recording.Status);
    }

    [Fact]
    public void ContinuingTheSameSaveMapAndRespawnRejoinsTheRoute()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        var result = RouteResume.Find([route], Identity, Point with { RespawnX = 120.5f }, fromSaveData: true);
        Assert.Equal(ResumeDecision.Resume, result.Decision);
        Assert.Same(route, result.Route);
    }

    [Theory]
    [InlineData(false, 2, "Celeste/1-ForsakenCity", 0, "3", 120f, ResumeDecision.NoCandidate)]   // new chapter start
    [InlineData(true, 1, "Celeste/1-ForsakenCity", 0, "3", 120f, ResumeDecision.NoCandidate)]    // other save slot
    [InlineData(true, 2, "Celeste/2-OldSite", 0, "3", 120f, ResumeDecision.NoCandidate)]         // other map
    [InlineData(true, 2, "Celeste/1-ForsakenCity", 1, "3", 120f, ResumeDecision.NoCandidate)]    // B side
    [InlineData(true, 2, "Celeste/1-ForsakenCity", 0, "4", 120f, ResumeDecision.RespawnMismatch)] // other room
    [InlineData(true, 2, "Celeste/1-ForsakenCity", 0, "3", 300f, ResumeDecision.RespawnMismatch)] // moved respawn
    public void OnlyAnExactContinueOfTheSavedSessionResumes(bool fromSave, int slot, string sid, int mode,
        string level, float x, ResumeDecision expected)
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        var result = RouteResume.Find([route], new RouteIdentity(slot, sid, mode), new ResumePoint(level, x, 64f), fromSave);
        Assert.Equal(expected, result.Decision);
        if (expected == ResumeDecision.RespawnMismatch) Assert.Same(route, result.Route);
    }

    [Fact]
    public void TwoMatchingResumableRoutesAreAmbiguousAndNeitherIsJoined()
    {
        var a = EndedRouteWithSegments(1);
        var b = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(a, Point);
        RouteResume.MarkResumable(b, Point);
        Assert.Equal(ResumeDecision.Ambiguous, RouteResume.Find([a, b], Identity, Point, true).Decision);
    }

    [Fact]
    public void ResumeRecordsANewSessionAndMergesBothSessionsInCaptureOrder()
    {
        var route = EndedRouteWithSegments(2);
        RouteResume.MarkResumable(route, Point);
        var first = route.ObsSessions[0];
        var second = NewSession(route);
        RouteResume.Reopen(route, second);
        Assert.Equal(RouteStatus.Recording, route.Status);
        Assert.Null(route.ResumePoint);
        Assert.Equal(2, route.ObsSessions.Count);

        // The new process clock restarts near zero; it is independent of the first session's timestamps.
        var machine = new SegmentStateMachine(route, second.Id);
        Assert.True(machine.OnGameplayStable(10));
        machine.OnEndKey(60, true);
        machine.OnEndKey(90, true);
        Assert.Equal(4, route.Segments.Count);
        Assert.Equal([1, 2, 3, 4], route.Segments.Select(s => s.Sequence));
        Assert.All(route.Segments.Take(2), s => Assert.Equal(first.Id, s.ObsSessionId));
        Assert.All(route.Segments.Skip(2), s => Assert.Equal(second.Id, s.ObsSessionId));
        machine.OnCompleted(120); // completion adds the final segment (90 -> 120)
        Assert.Equal(RouteStatus.Completed, route.Status);
        Assert.Equal(5, route.Segments.Count);

        // Give every segment a validated clip and check the merge snapshot spans both sessions in order.
        foreach (var segment in route.Segments)
        {
            var clip = new MediaAsset
            {
                ObsSessionId = segment.ObsSessionId, Kind = MediaKind.SegmentClip,
                FilePath = Path.Combine(workspace.VideoDirectory, $"{segment.Sequence:000}.mkv")
            };
            route.Media.Add(clip);
            segment.Status = SegmentStatus.Saved;
            segment.SliceStatus = SegmentSliceStatus.Succeeded;
            segment.Media.Add(new MediaReference
            {
                MediaId = clip.Id, StartTimestamp = segment.StartTimestamp, EndTimestamp = segment.EndTimestamp,
                StartSeconds = 0.5, EndSeconds = 1.5
            });
        }
        Assert.Equal(MergeReadiness.Ready, RouteMergeJobs.Check(route));
        workspace.Store.Save(route);
        var job = new RouteMergeJobs(workspace.Store).Create(workspace.Store.Load(route.RouteId), 20);
        var request = AtomicJsonFile.Read<RouteMergeRequest>(job.RequestPath!);
        Assert.Equal(["001", "002", "003", "004", "005"], request.Clips.Select(c => Path.GetFileNameWithoutExtension(c.FilePath)));
        Assert.False(request.Partial);
    }

    [Fact]
    public void AResumableRouteSurvivesRestartAndIsNotTreatedAsACrash()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        workspace.Store.Save(route);
        var report = new StartupRecovery(workspace.Store).Recover();
        Assert.DoesNotContain(route.RouteId, report.InterruptedRoutes);
        var loaded = workspace.Store.Load(route.RouteId);
        Assert.Equal(RouteStatus.Resumable, loaded.Status);
        Assert.Equal(Point, loaded.ResumePoint);
        Assert.Equal(ResumeDecision.Resume, RouteResume.Find([loaded], Identity, Point, true).Decision);
    }

    [Fact]
    public void AResumableRouteCanBeMergedAsPartialAndClosedWhenNotContinued()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        Assert.NotEqual(MergeReadiness.Recording, RouteMergeJobs.Check(route));
        Assert.True(RouteResume.Close(route));
        Assert.Equal(RouteStatus.Ended, route.Status);
        Assert.Null(route.ResumePoint);
        Assert.False(RouteResume.Close(route));
        Assert.Throws<InvalidOperationException>(() => RouteResume.Reopen(route, NewSession(route)));
    }

    [Fact]
    public void ReopeningRequiresADistinctSession()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        Assert.Throws<InvalidOperationException>(() => RouteResume.Reopen(route, route.ObsSessions[0]));
        Assert.Equal(RouteStatus.Resumable, route.Status);
    }

    [Fact]
    public void RoomsWithoutARespawnPointMatchOnlyEachOther()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, new ResumePoint("3", null, null));
        Assert.Equal(ResumeDecision.Resume, RouteResume.Find([route], Identity, new ResumePoint("3", null, null), true).Decision);
        Assert.Equal(ResumeDecision.RespawnMismatch, RouteResume.Find([route], Identity, Point, true).Decision);
    }

    [Fact]
    public void StartPlanRejoinsOneRouteAndClosesOtherResumableRoutesOfTheSameSlot()
    {
        var match = EndedRouteWithSegments(1);
        var otherMap = EndedRouteWithSegments(1) with { MapSid = "Celeste/2-OldSite" };
        var otherSlot = EndedRouteWithSegments(1) with { SaveSlot = 1 };
        foreach (var r in new[] { match, otherMap, otherSlot }) RouteResume.MarkResumable(r, Point);
        var plan = RouteResume.PlanStart([match, otherMap, otherSlot], Identity, Point, fromSaveData: true);
        Assert.Equal(ResumeDecision.Resume, plan.Decision);
        Assert.Same(match, plan.Resume);
        Assert.Equal([otherMap], plan.Close);

        var fresh = RouteResume.PlanStart([match, otherMap], Identity, Point, fromSaveData: false);
        Assert.Null(fresh.Resume);
        Assert.Equal(2, fresh.Close.Count);
    }

    [Fact]
    public void DebugModeWithoutASaveSlotNeverResumesOrClosesRoutes()
    {
        var route = EndedRouteWithSegments(1) with { SaveSlot = -1 };
        RouteResume.MarkResumable(route, Point);
        var plan = RouteResume.PlanStart([route], Identity with { SaveSlot = -1 }, Point, true);
        Assert.Null(plan.Resume);
        Assert.Empty(plan.Close);
    }

    [Fact]
    public void RoutesWithUnresolvedSavesOrHandoffsAreNotResumable()
    {
        var route = EndedRouteWithSegments(1);
        route.SaveRequests.Add(new ReplaySaveRequest
        {
            ObsSessionId = route.ObsSessions[0].Id, ExpectedDirectory = workspace.VideoDirectory,
            RequestedAtTimestamp = 500, RequestedAtUtc = DateTimeOffset.UtcNow, DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(10)
        });
        Assert.False(RouteResume.MarkResumable(route, Point));
        Assert.Equal(RouteStatus.Ended, route.Status);

        var withHandoff = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(withHandoff, Point);
        withHandoff.Handoffs.Add(new LongSegmentHandoff
        {
            ObsSessionId = withHandoff.ObsSessions[0].Id, LifeId = Guid.NewGuid(), StartTimestamp = 0,
            RequestedAtTimestamp = 0, Status = HandoffStatus.Interrupted
        });
        Assert.Equal(ResumeDecision.NoCandidate, RouteResume.Find([withHandoff], Identity, Point, true).Decision);
    }

    [Fact]
    public void RevertRestoresResumabilityWhenCaptureNeverStarted()
    {
        var route = EndedRouteWithSegments(1);
        RouteResume.MarkResumable(route, Point);
        var session = NewSession(route);
        RouteResume.Reopen(route, session);
        RouteResume.Revert(route, session.Id, Point);
        Assert.Equal(RouteStatus.Resumable, route.Status);
        Assert.Equal(Point, route.ResumePoint);
        Assert.Single(route.ObsSessions);

        // Once something was recorded with the new session it is kept; the route then ends normally instead.
        RouteResume.Reopen(route, session);
        var machine = new SegmentStateMachine(route, session.Id);
        machine.OnGameplayStable(5);
        machine.OnEndKey(20, true);
        RouteResume.Revert(route, session.Id, Point);
        Assert.Equal(RouteStatus.Recording, route.Status);
        Assert.Equal(2, route.ObsSessions.Count);
    }
}
