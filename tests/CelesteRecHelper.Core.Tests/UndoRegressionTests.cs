using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class UndoRegressionTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();
    private SegmentStateMachine NewMachine()
    {
        var route = workspace.NewRoute();
        route.ObsSessions[0] = route.ObsSessions[0] with { Clock = new RecordingClock { Frequency = 1000 } };
        return new SegmentStateMachine(route, route.ObsSessions[0].Id);
    }

    [Fact]
    public void RepeatedUndoAndReconfirmationPreserveOrderedContinuousAcquisitions()
    {
        var machine = NewMachine();
        var route = machine.Route;
        machine.OnEndKey(200, true);
        machine.OnEndKey(300, true);
        var initial = route.Segments.Select(s => s.Id).ToArray();
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(310, true).Status);
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(320, true).Status);
        Assert.Equal(UndoSegmentStatus.NoEndPoint, machine.OnUndo(330, true).Status);
        Assert.Equal(initial, route.CurrentLife!.PendingSegmentIds);
        Assert.Equal(100, route.CurrentLife.PendingStartTimestamp);
        Assert.Equal(300, machine.PendingCaptureStartTimestamp);
        machine.OnEndKey(400, true);
        var composite = Assert.Single(route.Segments);
        Assert.Equal((100L, 400L), (composite.StartTimestamp, composite.EndTimestamp));
        Assert.Equal(initial, composite.SourceSegmentIds.Take(2));
        Assert.Equal(3, composite.SourceSegmentIds.Count);
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(410, true).Status);
        machine.OnEndKey(500, true);
        composite = Assert.Single(route.Segments);
        var captures = composite.SourceSegmentIds.Select(id => route.RetainedSegments.Single(s => s.Id == id)).ToArray();
        Assert.Equal(new[] { (100L, 200L), (200L, 300L), (300L, 400L), (400L, 500L) },
            captures.Select(s => (s.StartTimestamp, s.EndTimestamp)));
        Assert.Equal(new[] { 1, 2, 3, 4 }, captures.Select(s => s.Sequence));
        workspace.Store.Save(route);
        Assert.Equal(composite.SourceSegmentIds, Assert.Single(workspace.Store.Load(route.RouteId).Segments).SourceSegmentIds);
    }

    [Theory]
    [InlineData(HandoffStatus.Starting)]
    [InlineData(HandoffStatus.Overlapping)]
    [InlineData(HandoffStatus.AwaitingReplay)]
    [InlineData(HandoffStatus.SavingReplay)]
    [InlineData(HandoffStatus.Recording)]
    [InlineData(HandoffStatus.Stopping)]
    public void UndoDuringHandoffKeepsTheAcquisitionOriginAndReconfirmationBindsTheSameHandoff(HandoffStatus status)
    {
        var machine = NewMachine();
        machine.OnEndKey(200, true);
        var prior = Assert.Single(machine.Route.Segments);
        var handoff = machine.TryBeginHandoff(300, 0)!;
        handoff.Status = status;
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(350, true).Status);
        Assert.Equal(100, machine.Route.CurrentLife!.PendingStartTimestamp);
        Assert.Equal(200, machine.PendingCaptureStartTimestamp);
        Assert.Equal(prior.Id, Assert.Single(machine.Route.CurrentLife.PendingSegmentIds));
        Assert.False(handoff.DiscardRequested);
        machine.OnEndKey(500, true);
        var composite = Assert.Single(machine.Route.Segments);
        Assert.Equal((100L, 500L), (composite.StartTimestamp, composite.EndTimestamp));
        var acquisition = machine.Route.RetainedSegments.Single(s => s.Id == handoff.SegmentId);
        Assert.Equal((200L, 500L), (acquisition.StartTimestamp, acquisition.EndTimestamp));
        Assert.Equal(handoff.Id, acquisition.HandoffId);
        Assert.Equal(new[] { prior.Id, acquisition.Id }, composite.SourceSegmentIds);
        machine.OnDeath(550);
        Assert.False(handoff.DiscardRequested);
    }

    [Theory]
    [InlineData(HandoffStatus.Starting)]
    [InlineData(HandoffStatus.Overlapping)]
    [InlineData(HandoffStatus.AwaitingReplay)]
    [InlineData(HandoffStatus.SavingReplay)]
    [InlineData(HandoffStatus.Recording)]
    [InlineData(HandoffStatus.Stopping)]
    public void DeathAfterUndoDuringAnUnconfirmedHandoffDiscardsItWithoutRestoringTheEndpoint(HandoffStatus status)
    {
        var machine = NewMachine();
        machine.OnEndKey(200, true);
        var handoff = machine.TryBeginHandoff(300, 0)!;
        handoff.Status = status;
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(350, true).Status);
        machine.OnDeath(400);
        Assert.True(handoff.DiscardRequested);
        Assert.Empty(machine.Route.Segments);
        Assert.Null(machine.Route.CurrentLife);
        machine.OnGameplayStable(500);
        Assert.Equal(UndoSegmentStatus.NoEndPoint, machine.OnUndo(550, true).Status);
        Assert.Equal(500, machine.PendingCaptureStartTimestamp);
    }

    [Fact]
    public void DeathPreventsUndoOfThePreviousLifeAndANewEndPointCanStillBeUndone()
    {
        var machine = NewMachine();
        machine.OnEndKey(200, true);
        var previous = Assert.Single(machine.Route.Segments);
        machine.OnDeath(210);
        machine.OnGameplayStable(300);
        Assert.Equal(UndoSegmentStatus.NoEndPoint, machine.OnUndo(310, true).Status);
        machine.OnEndKey(400, true);
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(410, true).Status);
        Assert.Same(previous, Assert.Single(machine.Route.Segments));
        Assert.Equal(300, machine.Route.CurrentLife!.PendingStartTimestamp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExitOrDeathAfterUndoKeepsConfirmedSegmentsButDropsRetractedUnsentCaptures(bool exit)
    {
        var machine = NewMachine();
        machine.OnEndKey(200, true);
        machine.OnEndKey(300, true);
        var first = machine.Route.Segments[0];
        var removed = machine.Route.Segments[1];
        machine.OnUndo(310, true);
        if (exit) machine.OnExit(320); else machine.OnDeath(320);
        machine.ReleaseUnusedCaptures();
        Assert.Same(first, Assert.Single(machine.Route.Segments));
        Assert.DoesNotContain(machine.Route.CaptureSegments, s => s.Id == removed.Id);
        Assert.Empty(machine.Route.SaveRequests);
    }

    [Fact]
    public void UnavailableGameplayAndClosedRoutesDoNotRetractBoundaries()
    {
        var machine = NewMachine();
        machine.OnEndKey(200, true);
        Assert.Equal(UndoSegmentStatus.GameplayUnavailable, machine.OnUndo(210, false).Status);
        Assert.Single(machine.Route.Segments);
        machine.OnExit(220);
        Assert.Equal(UndoSegmentStatus.RouteClosed, machine.OnUndo(230, true).Status);
        Assert.Single(machine.Route.Segments);
    }
}
