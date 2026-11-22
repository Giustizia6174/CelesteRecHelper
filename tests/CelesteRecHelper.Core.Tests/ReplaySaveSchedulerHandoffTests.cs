using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed partial class ReplaySaveSchedulerTests
{
    private static async Task BeginLongAsync(Rig rig)
    {
        await rig.Scheduler.OnGameplayStableAsync(Now - Stopwatch.Frequency);
        await rig.Scheduler.TickAsync(Now);
    }

    [Fact]
    public async Task HandoffPersistsIntentWaitsForRunningAndOverlapAndSavesWithoutConfirmation()
    {
        workspace.CreateVideo("existing.mkv");
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        rig.Output.HoldRecordStart = true;
        await BeginLongAsync(rig);
        var start = await rig.Output.NextRecordStartAsync();
        var intent = Assert.Single(start.Handoffs);
        Assert.Equal(HandoffStatus.Starting, intent.Status);
        Assert.Contains(workspace.CreateVideo("existing.mkv"), intent.ExistingRecordingFiles);
        Assert.Empty(start.Segments);
        Assert.DoesNotContain("SaveReplayBuffer", rig.Output.Commands);
        rig.Output.ReleaseRecordStart();
        var saving = await rig.Output.NextSaveAsync();
        var handoff = Assert.Single(saving.Handoffs);
        var request = Assert.Single(saving.SaveRequests);
        Assert.Equal(HandoffStatus.SavingReplay, handoff.Status);
        Assert.True(saving.ObsSessions[0].RecordingWasActive);
        Assert.NotNull(handoff.RecordingStarted);
        Assert.True((request.RequestedAtTimestamp - handoff.RecordingStarted!.StartedAtTimestamp) /
            (double)Stopwatch.Frequency >= 2);
        Assert.Empty(saving.Segments);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var captured = workspace.Store.Load(rig.Route.RouteId);
        Assert.Empty(captured.Segments);
        Assert.Equal(HandoffStatus.Recording, captured.Handoffs[0].Status);
        Assert.Equal(0, rig.Scheduler.Snapshot.SavedSegments);
        Assert.True(rig.Output.RecordingActive);
        await rig.Scheduler.OnDeathAsync(Now);
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(workspace.Store.Load(rig.Route.RouteId).Media);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmOrCompleteKeepsRawSourcesAndDefersTheShortOnlyCutter(bool completed)
    {
        var cuts = 0;
        await using var rig = await StartAsync(handoffSeconds: 0.01, cut: (_, _) =>
        {
            Interlocked.Increment(ref cuts);
            throw new InvalidOperationException("Long handoffs must not be sent to the short-only cutter.");
        });
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync();
        var end = Now;
        if (completed) await rig.Scheduler.OnCompletedAsync(end);
        else await rig.Scheduler.OnEndKeyAsync(end, true);
        var stopping = await rig.Output.NextRecordStopAsync();
        Assert.Equal(HandoffStatus.Stopping, stopping.Handoffs[0].Status);
        Assert.Equal(end, stopping.Handoffs[0].EndTimestamp);
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        var segment = Assert.Single(route.Segments);
        Assert.Equal(end, segment.EndTimestamp);
        Assert.Equal(SegmentStatus.Saved, segment.Status);
        Assert.Equal(SegmentSliceStatus.Pending, segment.SliceStatus);
        Assert.Equal(HandoffStatus.Captured, route.Handoffs[0].Status);
        Assert.Equal(2, route.Media.Count);
        Assert.All(route.Media, media => Assert.True(File.Exists(media.FilePath)));
        Assert.False(route.ObsSessions[0].RecordingWasActive);
        Assert.Equal(0, cuts);
        Assert.Throws<InvalidOperationException>(() => new SegmentStateMachine(route, route.ObsSessions[0].Id)
            .CreateCutRequest(route.SaveRequests[0].Id));
        var recovery = await new SegmentCutRecovery(workspace.Store).RecoverAsync((_, _) =>
            throw new InvalidOperationException("Long sources must stay intact during short-cut recovery."));
        Assert.Equal(0, recovery.FailedSegments);
        Assert.Equal(2, workspace.Store.Load(route.RouteId).Media.Count);
        if (completed)
        {
            Assert.Equal(RouteStatus.Completed, route.Status);
            var commands = rig.Output.Commands.ToArray();
            Assert.True(Array.IndexOf(commands, "StopRecord") < Array.IndexOf(commands, "StopReplayBuffer"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeathOrExitDuringStartingDoesNotSaveAndStillStopsTheOwnedRecording(bool exit)
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        rig.Output.HoldRecordStart = true;
        await BeginLongAsync(rig);
        await rig.Output.NextRecordStartAsync();
        if (exit) await rig.Scheduler.OnExitAsync(Now).WaitAsync(TimeSpan.FromSeconds(1));
        else await rig.Scheduler.OnDeathAsync(Now).WaitAsync(TimeSpan.FromSeconds(1));
        rig.Output.ReleaseRecordStart();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(HandoffStatus.Discarded, route.Handoffs[0].Status);
        Assert.Empty(route.Segments);
        Assert.Empty(route.Media);
        Assert.False(rig.Output.RecordingActive);
        Assert.False(File.Exists(rig.Output.RecordingPath));
        Assert.DoesNotContain("SaveReplayBuffer", rig.Output.Commands);
        if (exit)
        {
            Assert.Equal(RouteStatus.Ended, route.Status);
            Assert.False(rig.Output.ReplayActive);
        }
        else
        {
            Assert.True(rig.Output.ReplayActive);
            await rig.Scheduler.OnGameplayStableAsync(Now);
            Assert.NotEqual(route.Handoffs[0].LifeId, workspace.Store.Load(route.RouteId).CurrentLife!.Id);
        }
    }

    [Fact]
    public async Task ConfirmationDuringStartingKeepsItsOriginalEndTimeAndWaitsForSources()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        rig.Output.HoldRecordStart = true;
        await BeginLongAsync(rig);
        await rig.Output.NextRecordStartAsync();
        var end = Now;
        await rig.Scheduler.OnEndKeyAsync(end, true).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, rig.Scheduler.Snapshot.SavedSegments);
        rig.Output.ReleaseRecordStart();
        await rig.Output.NextSaveAsync();
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(end, Assert.Single(route.Segments).EndTimestamp);
        Assert.Equal(SegmentStatus.Saved, route.Segments[0].Status);
        Assert.Equal(HandoffStatus.Captured, route.Handoffs[0].Status);
        Assert.Single(route.SaveRequests);
    }

    [Fact]
    public async Task DeathDuringReplaySaveDrainsItBeforeStoppingAndDeletingOnlyUnconfirmedSources()
    {
        var unrelated = workspace.CreateVideo("unrelated.mkv");
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        await rig.Scheduler.OnDeathAsync(Now).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain("StopRecord", rig.Output.Commands);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Empty(route.Media);
        Assert.Equal(HandoffStatus.Discarded, route.Handoffs[0].Status);
        Assert.Equal(SaveRequestStatus.Saved, Assert.Single(route.SaveRequests).Status);
        Assert.True(File.Exists(unrelated));
        Assert.False(File.Exists(route.SaveRequests[0].OutputPath));
        Assert.False(File.Exists(rig.Output.RecordingPath));
    }

    [Fact]
    public async Task HandoffAndLaterConfirmedShortSegmentsUseOneSerialSaveQueue()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        rig.Output.ReleaseSave();
        var second = await rig.Output.NextSaveAsync();
        Assert.Equal(2, second.SaveRequests.Count);
        Assert.Equal(SegmentStatus.Saved, second.Segments[0].Status);
        Assert.Equal(second.Handoffs[0].SaveRequestId, second.Segments[0].SaveRequestId);
        Assert.Equal(second.SaveRequests[1].Id, second.Segments[1].SaveRequestId);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, rig.Scheduler.Snapshot.SavedSegments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveFailurePausesFutureSavesAndStillClosesTheOwnedRecording(bool reject)
    {
        await using var rig = await StartAsync(timeout: TimeSpan.FromMilliseconds(200), handoffSeconds: 0.01);
        rig.Output.RejectSave = reject;
        rig.Output.EmitSaveEvents = false;
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(HandoffStatus.Failed, route.Handoffs[0].Status);
        Assert.False(rig.Output.RecordingActive);
        Assert.NotNull(route.LastFailure);
        Assert.Equal(SaveRequestStatus.Failed, Assert.Single(route.SaveRequests).Status);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Scheduler.TickAsync(Now);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.Single(workspace.Store.Load(route.RouteId).Handoffs);
    }

    [Fact]
    public async Task StartIntentPersistenceFailurePreventsStartRecord()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01, persist: route =>
        {
            if (route.Handoffs.Count > 0) throw new IOException("Injected handoff intent write failure");
            workspace.Store.Save(route);
        });
        await rig.Scheduler.OnGameplayStableAsync(Now - Stopwatch.Frequency);
        await Assert.ThrowsAsync<IOException>(() => rig.Scheduler.TickAsync(Now));
        Assert.DoesNotContain("StartRecord", rig.Output.Commands);
        Assert.Empty(workspace.Store.Load(rig.Route.RouteId).Handoffs);
    }

    [Fact]
    public async Task ConfirmationBeforeDeathRetainsItsFilesAndDoesNotAdoptTheRespawn()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Scheduler.OnDeathAsync(Now);
        await rig.Scheduler.OnGameplayStableAsync(Now);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        var handoff = Assert.Single(route.Handoffs);
        Assert.Equal(HandoffStatus.Captured, handoff.Status);
        Assert.NotEqual(handoff.LifeId, route.CurrentLife!.Id);
        Assert.Equal(handoff.LifeId, Assert.Single(route.Segments).LifeId);
        Assert.Equal(SegmentStatus.Saved, route.Segments[0].Status);
        Assert.All(route.Media, media => Assert.True(File.Exists(media.FilePath)));
    }

    [Fact]
    public async Task ReplayIntentPersistenceFailureBlocksTheReplayRpcAndRetainsTheLastDurableState()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01, persist: route =>
        {
            if (route.Handoffs.Any(h => h.Status == HandoffStatus.SavingReplay))
                throw new IOException("Injected handoff request write failure");
            workspace.Store.Save(route);
        });
        await BeginLongAsync(rig);
        await rig.Output.NextRecordStartAsync();
        await Assert.ThrowsAsync<IOException>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var durable = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(HandoffStatus.AwaitingReplay, durable.Handoffs[0].Status);
        Assert.Empty(durable.SaveRequests);
        Assert.True(durable.ObsSessions[0].RecordingWasActive);
        Assert.DoesNotContain("SaveReplayBuffer", rig.Output.Commands);
        Assert.DoesNotContain("StopRecord", rig.Output.Commands);
    }

    [Fact]
    public async Task StopIntentPersistenceFailureNeverSendsStopRecord()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01, persist: route =>
        {
            if (route.Handoffs.Any(h => h.Status == HandoffStatus.Stopping))
                throw new IOException("Injected handoff stop intent write failure");
            workspace.Store.Save(route);
        });
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync();
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await Assert.ThrowsAsync<IOException>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("StopRecord", rig.Output.Commands);
        var durable = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(HandoffStatus.Recording, durable.Handoffs[0].Status);
        Assert.True(durable.ObsSessions[0].RecordingWasActive);
        Assert.True(File.Exists(durable.SaveRequests[0].OutputPath));
    }

    [Fact]
    public async Task DisposeDrainsAnInflightHandoffBeforeStoppingBothOutputs()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        var closing = rig.Scheduler.DisposeAsync().AsTask();
        Assert.False(closing.IsCompleted);
        Assert.DoesNotContain("StopRecord", rig.Output.Commands);
        Assert.DoesNotContain("StopReplayBuffer", rig.Output.Commands);
        rig.Output.ReleaseSave();
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(RouteStatus.Ended, route.Status);
        Assert.Equal(HandoffStatus.Discarded, route.Handoffs[0].Status);
        Assert.Empty(route.Media);
        Assert.False(rig.Output.RecordingActive);
        Assert.False(rig.Output.ReplayActive);
        var commands = rig.Output.Commands.ToArray();
        Assert.True(Array.IndexOf(commands, "StopRecord") < Array.IndexOf(commands, "StopReplayBuffer"));
    }

    [Fact]
    public async Task RejectedRecordStartDoesNotSendReplaySaveOrStopAnUnownedRecording()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        rig.Output.RejectRecordStart = true;
        await BeginLongAsync(rig);
        await rig.Output.NextRecordStartAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("SaveReplayBuffer", rig.Output.Commands);
        Assert.DoesNotContain("StopRecord", rig.Output.Commands);
        Assert.Equal(HandoffStatus.Failed, workspace.Store.Load(rig.Route.RouteId).Handoffs[0].Status);
    }

    [Fact]
    public async Task SuspensionDuringOrdinaryRecordingStopsOnlyItsOwnedOutputOnce()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync();
        await rig.Scheduler.SuspendAsync(new CelesteRecHelper.Core.Obs.ObsReplayStoppedException("Replay buffer stopped"));
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.False(rig.Output.RecordingActive);
        Assert.Equal(HandoffStatus.Failed, route.Handoffs[0].Status);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopRecord"));
        Assert.NotNull(route.LastFailure);
        Assert.All(route.Media, media => Assert.True(File.Exists(media.FilePath)));
    }

    [Fact]
    public async Task FailedRecordStopIsRetainedWithoutRepeatingTheStopCommand()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync();
        rig.Output.RejectRecordStop = true;
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await Assert.ThrowsAnyAsync<Exception>(() => rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await rig.Scheduler.TickAsync(Now);
        var route = workspace.Store.Load(rig.Route.RouteId);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopRecord"));
        Assert.True(route.ObsSessions[0].RecordingWasActive);
        Assert.Equal(HandoffStatus.Failed, route.Handoffs[0].Status);
        Assert.Equal(RecordingFailureStage.Stop, route.LastFailure!.Stage);
    }
}
