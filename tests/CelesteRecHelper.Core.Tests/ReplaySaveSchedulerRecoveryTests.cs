using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Tests;

public sealed partial class ReplaySaveSchedulerTests
{
    [Fact]
    public async Task DefiniteObsRejectionCanRetryWithOriginalBoundsAndDurableRequestHistory()
    {
        await using var rig = await StartAsync();
        rig.Output.RejectSave = true;
        var start = Now;
        await rig.Scheduler.OnGameplayStableAsync(start);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        var original = Assert.Single(rig.Route.Segments);
        var originalEnd = original.EndTimestamp;
        var rejected = Assert.Single(rig.Route.SaveRequests);
        Assert.Equal(RecordingFailureKind.ObsRejected, rig.Scheduler.Snapshot.Failure!.Kind);
        rig.Output.RejectSave = false;

        var recovery = await rig.Scheduler.RecoverAsync();

        Assert.Equal(ReplayRecoveryStatus.Resumed, recovery.Status);
        var snapshot = await rig.Output.NextSaveAsync();
        Assert.Equal(2, snapshot.SaveRequests.Count);
        Assert.Equal(SaveRequestStatus.Failed, snapshot.SaveRequests[0].Status);
        Assert.Equal(rejected.Id, snapshot.SaveRequests[0].Id);
        Assert.NotEqual(rejected.Id, snapshot.SaveRequests[1].Id);
        var retried = Assert.Single(snapshot.Segments);
        Assert.Equal(original.Id, retried.Id);
        Assert.Equal((start, originalEnd), (retried.StartTimestamp, retried.EndTimestamp));
        Assert.Equal(snapshot.SaveRequests[1].Id, retried.SaveRequestId);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SegmentStatus.Saved, Assert.Single(rig.Route.Segments).Status);
        Assert.Null(rig.Scheduler.Snapshot.Failure);
    }

    [Fact]
    public async Task TimeoutRecoveryWaitsWithoutResendingAndAdoptsOnlyTheOriginalLateEventAfterItsDeadline()
    {
        await using var rig = await StartAsync(timeout: TimeSpan.FromMilliseconds(200));
        await rig.Scheduler.OnGameplayStableAsync(Now);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Scheduler.WhenIdleAsync());
        var original = Assert.Single(rig.Route.SaveRequests);
        var segment = Assert.Single(rig.Route.Segments);
        var first = await rig.Scheduler.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ReplayRecoveryStatus.WaitingForSave, first.Status);
        var second = await rig.Scheduler.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ReplayRecoveryStatus.WaitingForSave, second.Status);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.Single(rig.Route.SaveRequests);
        rig.Output.ReleaseSave();
        var latePath = await rig.Output.NextPublishedSaveAsync();
        await new ObsApi(rig.Client).GetReplayBufferStatusAsync();
        var recovered = await rig.Scheduler.RecoverAsync();
        Assert.Equal(ReplayRecoveryStatus.Recovered, recovered.Status);
        var saved = Assert.Single(rig.Route.Media);
        Assert.Equal(latePath, saved.FilePath);
        Assert.Equal(original.RequestedAtTimestamp, saved.SaveRequestedAtTimestamp);
        Assert.True(saved.SaveEventAtUtc > original.DeadlineUtc);
        Assert.Equal(original.Id, saved.SaveRequestId);
        Assert.Equal(segment.Id, Assert.Single(rig.Route.Segments).Id);
        Assert.Equal(SegmentStatus.Saved, segment.Status);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.Equal(SaveRequestStatus.Saved, original.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameConnectionOutputRestartOrProfileChangeInvalidatesOwnershipAndBlocksRetryAndStop(bool profileChange)
    {
        await using var rig = await StartAsync();
        rig.Output.RejectSave = true;
        await rig.Scheduler.OnGameplayStableAsync(Now);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        var connection = rig.Client.ConnectionId;
        if (profileChange)
        {
            rig.Output.CurrentProfile = "User-selected profile";
            await rig.Output.EmitAsync("CurrentProfileChanged", new { profileName = rig.Output.CurrentProfile });
        }
        else
        {
            await rig.Output.ChangeReplayStateAsync(false);
            await rig.Output.ChangeReplayStateAsync(true);
        }
        await new ObsApi(rig.Client).GetReplayBufferStatusAsync();
        Assert.Equal(connection, rig.Client.ConnectionId);
        var recovery = await rig.Scheduler.RecoverAsync();
        Assert.Equal(ReplayRecoveryStatus.OwnershipUncertain, recovery.Status);
        Assert.False(rig.Capture.OwnsReplayBuffer);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        await rig.Scheduler.OnExitAsync(Now);
        try { await rig.Scheduler.WhenIdleAsync(); } catch (Exception) when (rig.Scheduler.Failure is not null) { }
        Assert.DoesNotContain("StopReplayBuffer", rig.Output.Commands);
        Assert.True(rig.Output.ReplayActive);
    }

    [Fact]
    public async Task ReconnectDoesNotAdoptAnOutputOrTheOldSaveEvenWhenItsPathIsKnown()
    {
        await using var rig = await StartAsync(timeout: TimeSpan.FromMilliseconds(150));
        rig.Output.EmitSaveEvents = false;
        await rig.Scheduler.OnGameplayStableAsync(Now);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Scheduler.WhenIdleAsync());
        var originalConnection = rig.Client.ConnectionId;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Client.StateChanged += state =>
        {
            if (state == ObsConnectionState.Connected && rig.Client.ConnectionId != originalConnection) connected.TrySetResult();
        };
        rig.Output.Disconnect();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(6));
        var path = workspace.CreateVideo("foreign-after-reconnect.mkv");
        await rig.Output.EmitAsync("ReplayBufferSaved", new { savedReplayPath = path });
        await new ObsApi(rig.Client).GetReplayBufferStatusAsync();
        var recovery = await rig.Scheduler.RecoverAsync();
        Assert.Equal(ReplayRecoveryStatus.OwnershipUncertain, recovery.Status);
        Assert.False(rig.Capture.OwnsReplayBuffer);
        Assert.Empty(rig.Route.Media);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.Equal(SegmentStatus.SaveFailed, Assert.Single(rig.Route.Segments).Status);
    }

    [Fact]
    public async Task RetryOutsideConservativeBufferCoverageRefusesBeforeSendingAnObsSave()
    {
        await using var rig = await StartAsync();
        rig.Output.RejectSave = true;
        var start = Now - 3600 * Stopwatch.Frequency;
        await rig.Scheduler.OnGameplayStableAsync(start);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        rig.Output.RejectSave = false;
        var result = await rig.Scheduler.RecoverAsync();
        Assert.Equal(ReplayRecoveryStatus.BufferExpired, result.Status);
        Assert.Equal(RecordingFailureKind.CoverageExpired, rig.Scheduler.Snapshot.Failure!.Kind);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.Equal(start, Assert.Single(rig.Route.Segments).StartTimestamp);
        Assert.Equal(SegmentStatus.SaveFailed, rig.Route.Segments[0].Status);
    }

    [Fact]
    public async Task ReplayStopFailureIsSeparateAndManualRecoveryQueriesActualStateBeforeRetryingStop()
    {
        await using var rig = await StartAsync();
        await rig.Scheduler.OnGameplayStableAsync(Now);
        rig.Output.RejectReplayStop = true;
        await rig.Scheduler.OnExitAsync(Now);
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        Assert.Null(rig.Scheduler.Snapshot.Failure);
        Assert.Equal(RecordingFailureStage.Stop, rig.Scheduler.Snapshot.StopFailure!.Stage);
        Assert.Equal(701, rig.Scheduler.Snapshot.StopFailure.ObsCode);
        Assert.True(rig.Output.ReplayActive);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopReplayBuffer"));
        var before = rig.Output.Commands.Count;
        rig.Output.RejectReplayStop = false;
        var recovered = await rig.Scheduler.RecoverAsync();
        Assert.Equal(ReplayRecoveryStatus.Stopped, recovered.Status);
        var commands = rig.Output.Commands.Skip(before).ToArray();
        Assert.Contains("GetReplayBufferStatus", commands);
        Assert.True(Array.IndexOf(commands, "GetReplayBufferStatus") < Array.IndexOf(commands, "StopReplayBuffer"));
        Assert.False(rig.Output.ReplayActive);
        Assert.Null(rig.Scheduler.Snapshot.StopFailure);
        Assert.NotNull(rig.Route.ObsSessions[0].EndedAtUtc);
        Assert.False(rig.Route.ObsSessions[0].ReplayBufferWasActive);
    }
}
