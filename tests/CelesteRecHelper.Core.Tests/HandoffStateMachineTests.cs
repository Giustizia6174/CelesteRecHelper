using System.Text.Json.Nodes;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class HandoffStateMachineTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    private SegmentStateMachine Machine()
    {
        var route = workspace.NewRoute() with { CurrentLife = null };
        route.ObsSessions[0] = route.ObsSessions[0] with { Clock = new RecordingClock { Frequency = 1000 } };
        return new SegmentStateMachine(route, route.ObsSessions[0].Id);
    }

    [Fact]
    public void ThresholdUsesTheUnconfirmedIntervalAndDoesNotInventAnEndPoint()
    {
        var machine = Machine();
        Assert.Null(machine.TryBeginHandoff(1000, 5));
        machine.OnGameplayStable(1000);
        machine.OnEndKey(3000, true);
        Assert.Null(machine.TryBeginHandoff(7999, 5));
        var handoff = machine.TryBeginHandoff(8000, 5)!;
        Assert.Equal(3000, handoff.StartTimestamp);
        Assert.Single(machine.Route.Segments);
        Assert.Empty(machine.Route.SaveRequests);
        Assert.Null(machine.TryBeginHandoff(9000, 5));
        var result = machine.OnEndKey(10000, true);
        Assert.Equal(handoff.Id, machine.Route.Segments[1].HandoffId);
        Assert.Equal(result.SaveCommand!.SegmentId, handoff.SegmentId);
        Assert.Equal(10000, machine.Route.CurrentLife!.PendingStartTimestamp);
    }

    [Fact]
    public void DeathDiscardsOnlyAnUnconfirmedHandoffAndRespawnHasItsOwnOrigin()
    {
        var machine = Machine();
        machine.OnGameplayStable(1000);
        var oldLife = machine.Route.CurrentLife!.Id;
        var first = machine.TryBeginHandoff(6000, 5)!;
        machine.OnDeath(6100);
        Assert.True(first.DiscardRequested);
        Assert.Equal(6100, first.EndTimestamp);
        machine.CompleteHandoff(first, null);
        machine.OnGameplayStable(7000);
        Assert.NotEqual(oldLife, machine.Route.CurrentLife!.Id);
        Assert.Null(machine.TryBeginHandoff(11999, 5));
        Assert.Equal(7000, machine.TryBeginHandoff(12000, 5)!.StartTimestamp);
        Assert.Empty(machine.Route.Segments);
    }

    [Fact]
    public void ConfirmationBeforeDeathOrExitPreservesTheHandoff()
    {
        var machine = Machine();
        machine.OnGameplayStable(1000);
        var handoff = machine.TryBeginHandoff(6000, 5)!;
        machine.OnEndKey(6100, true);
        machine.OnDeath(6200);
        machine.OnExit(6300);
        Assert.False(handoff.DiscardRequested);
        Assert.Equal(6100, handoff.EndTimestamp);
        Assert.Single(machine.Route.Segments);
    }

    [Fact]
    public void HandoffStateRoundTripsAndOldManifestsWithoutHandoffsStillLoad()
    {
        var machine = Machine();
        machine.OnGameplayStable(1000);
        var handoff = machine.TryBeginHandoff(6000, 5)!;
        handoff.RecordingStarted = new RecordingStarted(6001, 6002, DateTimeOffset.UtcNow);
        handoff.Status = HandoffStatus.Overlapping;
        machine.Route.ObsSessions[0].RecordingWasActive = true;
        workspace.Store.Save(machine.Route);
        var loaded = workspace.Store.Load(machine.Route.RouteId);
        var restored = Assert.Single(loaded.Handoffs);
        Assert.Equal(handoff.Id, restored.Id);
        Assert.Equal(handoff.Status, restored.Status);
        Assert.Equal(handoff.StartTimestamp, restored.StartTimestamp);
        Assert.Equal(handoff.RequestedAtUtc, restored.RequestedAtUtc);
        Assert.Equal(handoff.RecordingStarted, restored.RecordingStarted);
        Assert.Equal(handoff.ExistingRecordingFiles, restored.ExistingRecordingFiles);
        var path = workspace.Store.GetManifestPath(loaded.RouteId);
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        document.AsObject().Remove("handoffs");
        File.WriteAllText(path, document.ToJsonString());
        Assert.Empty(workspace.Store.Load(loaded.RouteId).Handoffs);
    }

    [Theory]
    [InlineData(HandoffStatus.Discarded, false, true)]
    [InlineData(HandoffStatus.Failed, false, true)]
    [InlineData(HandoffStatus.Starting, false, false)]
    [InlineData(HandoffStatus.Interrupted, false, false)]
    [InlineData(HandoffStatus.Failed, true, false)]
    public void EmptyRouteCleanupKeepsUncertainHandoffsButRemovesFinishedEmptyOnes(
        HandoffStatus status, bool attemptedStop, bool mayDelete)
    {
        var machine = Machine();
        machine.OnGameplayStable(1000);
        var handoff = machine.TryBeginHandoff(6000, 5)!;
        machine.OnExit(6100);
        handoff.Status = status;
        handoff.StopAttempted = attemptedStop;
        machine.Route.ObsSessions[0].ReplayBufferWasActive = false;
        machine.Route.ObsSessions[0].EndedAtUtc = DateTimeOffset.UtcNow;
        workspace.Store.Save(machine.Route);
        Assert.Equal(mayDelete, workspace.Store.DeleteIfEmptyClosedRoute(machine.Route.RouteId));
    }

    [Fact]
    public void StartupRecoveryRetainsInterruptedHandoffFactsWithoutCreatingSegments()
    {
        var machine = Machine();
        machine.OnGameplayStable(1000);
        var handoff = machine.TryBeginHandoff(6000, 5)!;
        handoff.RecordingStarted = new RecordingStarted(6001, 6002, DateTimeOffset.UtcNow);
        handoff.Status = HandoffStatus.Overlapping;
        machine.Route.ObsSessions[0].RecordingWasActive = true;
        workspace.Store.Save(machine.Route);
        var report = new StartupRecovery(workspace.Store).Recover();
        var loaded = workspace.Store.Load(machine.Route.RouteId);
        Assert.True(report.OutputsMayStillBeActive);
        Assert.Equal(RouteStatus.Interrupted, loaded.Status);
        Assert.Equal(HandoffStatus.Interrupted, Assert.Single(loaded.Handoffs).Status);
        Assert.Equal(handoff.RecordingStarted, loaded.Handoffs[0].RecordingStarted);
        Assert.Empty(loaded.Segments);
        Assert.Null(loaded.CurrentLife);
    }
}
