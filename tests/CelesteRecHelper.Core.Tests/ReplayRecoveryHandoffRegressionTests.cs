using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Tests;

public sealed partial class ReplaySaveSchedulerTests
{
    [Fact]
    public async Task RecoveryUsesTheCachedCoverageRatherThanTheEarlierHandoffThreshold()
    {
        await using var rig = await StartAsync();
        Assert.True(rig.Capture.ReplayCoverageSeconds > 60);
        var start = Now - 45 * System.Diagnostics.Stopwatch.Frequency;
        rig.Output.RejectSave = true;
        await rig.Scheduler.OnGameplayStableAsync(start);
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        await rig.Output.NextSaveAsync();
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        rig.Output.RejectSave = false;
        Assert.Equal(ReplayRecoveryStatus.Resumed, (await rig.Scheduler.RecoverAsync()).Status);
        var retry = await rig.Output.NextSaveAsync();
        Assert.Equal(start, Assert.Single(retry.Segments).StartTimestamp);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SegmentStatus.Saved, Assert.Single(rig.Route.Segments).Status);
    }

    [Fact]
    public async Task MeasuredBitrateUpdatesCoverageAndNeverForgetsAHigherObservation()
    {
        await using var rig = await StartAsync(replayQuality: "HQ");
        var config = new ReplayConfiguration("Simple", true, 300, 512, "x264", true, false, true);
        foreach (var (observed, high) in new[] { (15_800_000d, 15_800_000d), (10_000_000d, 15_800_000d), (30_000_000d, 30_000_000d) })
        {
            rig.Capture.ObserveBitrate(observed);
            var expected = ReplayCapacityEstimator.Estimate(config, high);
            Assert.Equal(high, rig.Capture.MeasuredBitsPerSecond);
            Assert.Equal(expected.Seconds, rig.Capture.ReplayCoverageSeconds);
            Assert.True(rig.Capture.ReplayCoverageSeconds > expected.HandoffSeconds);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Capture.ObserveBitrate(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Capture.ObserveBitrate(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateHandoffReplayIsNeverCutBeforeConfirmationAndFinalizedRecording(bool confirmed)
    {
        var cuts = System.Threading.Channels.Channel.CreateUnbounded<SegmentCutRequest>();
        await using var rig = await StartAsync(timeout: TimeSpan.FromMilliseconds(200), handoffSeconds: 0.01,
            cut: (request, _) =>
            {
                cuts.Writer.TryWrite(request);
                return Task.FromResult(new SegmentCutResult
                {
                    RouteId = request.RouteId, SaveRequestId = request.SaveRequestId,
                    SourceMediaId = request.SourceMediaId, ObsSessionId = request.ObsSessionId,
                    SourcePath = request.SourcePath, RecordingMediaId = request.Recording?.MediaId,
                    Segments = request.Segments.Select(s => new SegmentCutItemResult
                    {
                        SegmentId = s.SegmentId, Sequence = s.Sequence, Error = "Synthetic cutter retains raw media."
                    }).ToList()
                });
            });
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        if (confirmed) await rig.Scheduler.OnEndKeyAsync(Now, true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Scheduler.WhenIdleAsync());
        var handoff = Assert.Single(rig.Route.Handoffs);
        Assert.NotNull(handoff.Recording);
        Assert.False(rig.Output.RecordingActive);
        Assert.False(cuts.Reader.TryRead(out _));
        var original = Assert.Single(rig.Route.SaveRequests);
        rig.Output.ReleaseSave();
        await rig.Output.NextPublishedSaveAsync();
        await new ObsApi(rig.Client).GetReplayBufferStatusAsync();
        Assert.Equal(ReplayRecoveryStatus.Recovered, (await rig.Scheduler.RecoverAsync()).Status);
        if (confirmed)
        {
            var request = await cuts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(original.Id, request.SaveRequestId);
            Assert.NotNull(request.Recording);
            Assert.True(File.Exists(request.Recording!.FilePath));
            Assert.Equal(HandoffStatus.Captured, handoff.Status);
            Assert.Equal(SegmentStatus.Saved, Assert.Single(rig.Route.Segments).Status);
        }
        else
        {
            await rig.Scheduler.WhenIdleAsync();
            Assert.False(cuts.Reader.TryRead(out _));
            Assert.Empty(rig.Route.Segments);
        }
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopRecord"));
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "SaveReplayBuffer"));
        Assert.All(rig.Route.Media, m => Assert.True(File.Exists(m.FilePath)));
    }

    [Fact]
    public async Task RetryingRejectedHandoffReplayReusesItsFinalizedRecordingWithoutStoppingTwice()
    {
        await using var rig = await StartAsync(handoffSeconds: 0.01);
        rig.Output.RejectSave = true;
        rig.Output.HoldSaveReply = true;
        await BeginLongAsync(rig);
        await rig.Output.NextSaveAsync();
        await rig.Scheduler.OnEndKeyAsync(Now, true);
        rig.Output.HoldSaveReply = false;
        rig.Output.SaveReplyRelease.TrySetResult();
        await Assert.ThrowsAsync<ObsRequestException>(() => rig.Scheduler.WhenIdleAsync());
        var original = Assert.Single(rig.Route.SaveRequests);
        var handoff = Assert.Single(rig.Route.Handoffs);
        Assert.NotNull(handoff.Recording);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopRecord"));
        var recordingPath = handoff.Recording!.FilePath;
        rig.Output.RejectSave = false;
        Assert.Equal(ReplayRecoveryStatus.Resumed, (await rig.Scheduler.RecoverAsync()).Status);
        var retry = await rig.Output.NextSaveAsync();
        Assert.Equal(2, retry.SaveRequests.Count);
        Assert.Equal(SaveRequestStatus.Failed, retry.SaveRequests[0].Status);
        rig.Output.ReleaseSave();
        await rig.Scheduler.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HandoffStatus.Captured, handoff.Status);
        Assert.Equal(recordingPath, handoff.Recording.FilePath);
        Assert.Equal(SegmentStatus.Saved, Assert.Single(rig.Route.Segments).Status);
        Assert.Equal(1, rig.Output.Commands.Count(c => c == "StopRecord"));
        Assert.Equal(original.Id, rig.Route.SaveRequests[0].Id);
    }
}
