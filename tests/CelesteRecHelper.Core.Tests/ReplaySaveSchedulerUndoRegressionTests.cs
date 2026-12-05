using System.Threading.Channels;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed partial class ReplaySaveSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetractedQueuedCaptureDoesNotTriggerAnObsSaveAfterDeathOrExit(bool exit)
    {
        await using var rig = await StartAsync();
        await rig.Scheduler.OnGameplayStableAsync(Now);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        var retracted = rig.Route.Segments[^1].Id;
        Assert.Equal(UndoSegmentStatus.Undone, (await rig.Scheduler.OnUndoAsync(Now, true)).Status);
        if (exit) await rig.Scheduler.OnExitAsync(Now); else await rig.Scheduler.OnDeathAsync(Now);
        for (var i = 0; i < 3; i++) rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.DoesNotContain(rig.Route.CaptureSegments, s => s.Id == retracted);
        Assert.Single(rig.Route.Segments);
    }

    [Fact]
    public async Task UndoDeathBeforeDispatchSkipsTheObsoleteBatchAndANewLifeStillSavesNormally()
    {
        await using var rig = await StartAsync();
        rig.Output.HoldRecordStatus = true;
        var inspection = rig.Capture.InspectRecoveryAsync();
        await rig.Output.WaitForHeldRecordStatusAsync();
        try
        {
            await rig.Scheduler.OnGameplayStableAsync(Now);
            await rig.Scheduler.OnEndKeyAsync(Now, true);
            await rig.Scheduler.OnUndoAsync(Now, true);
            await rig.Scheduler.OnDeathAsync(Now);
            await rig.Scheduler.OnGameplayStableAsync(Now);
            await rig.Scheduler.OnEndKeyAsync(Now, true);
            rig.Output.HoldRecordStatus = false;
            rig.Output.RecordStatusRelease.TrySetResult();
            await inspection.WaitAsync(TimeSpan.FromSeconds(5));
            var saving = await rig.Output.NextSaveAsync();
            Assert.Single(saving.Segments);
            Assert.Empty(saving.RetainedSegments);
            Assert.Null(saving.LastFailure);
            rig.Output.ReleaseSave();
            await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
            Assert.Null(rig.Scheduler.Snapshot.Failure);
            Assert.Equal(SegmentStatus.Saved, Assert.Single(rig.Route.Segments).Status);
        }
        finally { rig.Output.HoldRecordStatus = false; rig.Output.RecordStatusRelease.TrySetResult(); }
    }

    [Fact]
    public async Task LateCutCallbacksAfterUndoAndReconfirmationBuildOneContinuousLogicalSegment()
    {
        var cuts = Channel.CreateUnbounded<SegmentCutRequest>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await StartAsync(cut: async (request, _) =>
        {
            cuts.Writer.TryWrite(request);
            await release.Task;
            return SegmentCutTests.Success(request, workspace.CreateVideo($"undo-cut-{request.Segments[0].Sequence}.mkv"));
        });
        try
        {
            await rig.Scheduler.OnGameplayStableAsync(Now);
            await rig.Scheduler.OnEndKeyAsync(Now, true);
            await rig.Output.NextSaveAsync();
            rig.Output.ReleaseSave();
            var first = await cuts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await rig.Scheduler.OnUndoAsync(Now, true);
            await rig.Scheduler.OnEndKeyAsync(Now, true);
            await rig.Output.NextSaveAsync();
            rig.Output.ReleaseSave();
            var second = await cuts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(first.Segments[0].SegmentId, second.Segments[0].SegmentId);
            release.TrySetResult();
            await rig.Scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            var durable = workspace.Store.Load(rig.Route.RouteId);
            var composite = Assert.Single(durable.Segments);
            Assert.Equal(SegmentStatus.Saved, composite.Status);
            Assert.Equal(SegmentSliceStatus.Succeeded, composite.SliceStatus);
            Assert.Equal(new[] { first.Segments[0].SegmentId, second.Segments[0].SegmentId }, composite.SourceSegmentIds);
            Assert.Equal(2, composite.Media.Count);
            Assert.Equal(composite.StartTimestamp, composite.Media[0].StartTimestamp);
            Assert.Equal(composite.Media[0].EndTimestamp, composite.Media[1].StartTimestamp);
            Assert.Equal(composite.EndTimestamp, composite.Media[1].EndTimestamp);
            Assert.All(composite.Media, r => Assert.True(File.Exists(durable.Media.Single(m => m.Id == r.MediaId).FilePath)));
            Assert.False(File.Exists(first.SourcePath));
            Assert.False(File.Exists(second.SourcePath));
        }
        finally { release.TrySetResult(); }
    }
}
