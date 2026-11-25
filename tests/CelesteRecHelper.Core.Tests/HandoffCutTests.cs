using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class HandoffCutTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    private static MediaProbeResult Probe(string path) => new(path, 10, 5, 0, 4.9, 64, 64,
        "h264", "20/1", [], JsonSerializer.SerializeToElement(new { }));

    private (SegmentStateMachine Machine, SegmentCutRequest Request, SegmentCutResult Result) Captured()
    {
        var route = workspace.NewRoute() with { CurrentLife = null };
        route.ObsSessions[0] = route.ObsSessions[0] with { Clock = new RecordingClock { Frequency = 1000 } };
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        machine.OnGameplayStable(1000);
        var handoff = machine.TryBeginHandoff(4000, 3)!;
        handoff.RecordingStarted = new RecordingStarted(4000, 4000, DateTimeOffset.UtcNow);
        handoff.Status = HandoffStatus.AwaitingReplay;
        var save = new ReplaySaveRequest
        {
            ObsSessionId = machine.ObsSessionId, ExpectedDirectory = workspace.VideoDirectory,
            RequestedAtTimestamp = 6000, RequestedAtUtc = DateTimeOffset.UtcNow,
            DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(10)
        };
        machine.BeginHandoffSave(handoff, save);
        var replay = workspace.CreateVideo("raw-replay.mkv");
        machine.OnSaveSucceeded(save.Id, new SavedReplay(replay, 6000, 6001, save.RequestedAtUtc, save.RequestedAtUtc, 3));
        handoff.ReplayMediaId = route.Media[0].Id;
        machine.OnEndKey(9000, true);
        machine.CompleteHandoff(handoff, new SavedRecording(workspace.CreateVideo("raw-recording.mkv"),
            handoff.RecordingStarted, 9001, 9100, DateTimeOffset.UtcNow));
        var request = machine.CreateCutRequest(save.Id);
        var first = workspace.CreateVideo("clip-a.mkv");
        var second = workspace.CreateVideo("clip-b.mkv");
        var result = new SegmentCutResult
        {
            RouteId = route.RouteId, ObsSessionId = machine.ObsSessionId, SaveRequestId = save.Id,
            SourceMediaId = request.SourceMediaId, RecordingMediaId = request.Recording!.MediaId, SourcePath = replay,
            Seam = new OverlapEvidence(OverlapStatus.Verified, "test", 20, 20, 1, 4, 1),
            Segments = [new SegmentCutItemResult
            {
                SegmentId = route.Segments[0].Id, Sequence = 1, Succeeded = true,
                Parts =
                [
                    new SegmentCutPart { SourceMediaId = request.SourceMediaId, StartTimestamp = 1000, EndTimestamp = 5000,
                        FilePath = first, Probe = Probe(first) with { DurationSeconds = 5 }, StartSeconds = 0, EndSeconds = 4 },
                    new SegmentCutPart { SourceMediaId = request.Recording.MediaId, StartTimestamp = 5000, EndTimestamp = 9000,
                        FilePath = second, Probe = Probe(second) with { DurationSeconds = 5 }, StartSeconds = 0, EndSeconds = 4 }
                ]
            }]
        };
        return (machine, request, result);
    }

    [Fact]
    public void VerifiedPartsReplaceRawReferencesAndBothSourcesAreDeletedOnlyAfterPublication()
    {
        var (machine, request, result) = Captured();
        workspace.Store.Save(machine.Route);
        machine.ApplyCutResult(result);
        Assert.True(File.Exists(request.SourcePath));
        Assert.True(File.Exists(request.Recording!.FilePath));
        Assert.Equal(2, machine.Route.Segments[0].Media.Count);
        Assert.Equal(SegmentSliceStatus.Succeeded, machine.Route.Segments[0].SliceStatus);
        Assert.Equal(result.Seam, machine.Route.Handoffs[0].Seam);
        workspace.Store.Save(machine.Route);
        Assert.Equal(2, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        Assert.False(File.Exists(request.SourcePath));
        Assert.False(File.Exists(request.Recording.FilePath));
        Assert.All(workspace.Store.Load(machine.Route.RouteId).Media, m => Assert.Equal(MediaKind.SegmentClip, m.Kind));
        Assert.Null(machine.Route.Handoffs[0].ReplayMediaId);
        Assert.Null(machine.Route.Handoffs[0].RecordingMediaId);
        machine.OnExit(10000);
        Assert.Equal(MergeReadiness.Ready, RouteMergeJobs.Check(machine.Route));
        var job = new RouteMergeJobs(workspace.Store).Create(machine.Route, 20);
        var merge = AtomicJsonFile.Read<RouteMergeRequest>(job.RequestPath!);
        Assert.Equal(1, job.TotalSegments);
        Assert.Equal(2, merge.Clips.Count);
        Assert.Single(merge.Clips.Select(c => c.SegmentId).Distinct());
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("overlap")]
    [InlineData("foreign")]
    [InlineData("unverified")]
    [InlineData("truncated")]
    public void InvalidPartsCannotPublishReferencesOrDeleteSources(string fault)
    {
        var (machine, request, result) = Captured();
        var parts = result.Segments[0].Parts.ToList();
        if (fault == "gap") parts[1] = parts[1] with { StartTimestamp = 5001 };
        if (fault == "overlap") parts[1] = parts[1] with { StartTimestamp = 4999 };
        if (fault == "foreign") parts[1] = parts[1] with { SourceMediaId = Guid.NewGuid() };
        if (fault == "truncated") parts[1] = parts[1] with { EndTimestamp = 8999 };
        result = result with { Segments = [result.Segments[0] with { Parts = parts }] };
        if (fault == "unverified") result = result with { Seam = result.Seam! with { Status = OverlapStatus.Inconclusive } };
        Assert.Throws<ArgumentException>(() => machine.ApplyCutResult(result));
        Assert.Equal(SegmentSliceStatus.Pending, machine.Route.Segments[0].SliceStatus);
        Assert.Equal(2, machine.Route.Media.Count);
        Assert.Equal(0, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        Assert.True(File.Exists(request.SourcePath));
        Assert.True(File.Exists(request.Recording!.FilePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupRecoversCapturedLongCutsAndCleanupAfterPublishedReferences(bool published)
    {
        var (machine, request, result) = Captured();
        machine.OnExit(10000);
        if (published) machine.ApplyCutResult(result);
        workspace.Store.Save(machine.Route);
        var calls = 0;
        var report = await new SegmentCutRecovery(workspace.Store).RecoverAsync((input, _) =>
        {
            calls++;
            Assert.Equal(request.Recording, input.Recording);
            return Task.FromResult(result);
        });
        Assert.Empty(report.Warnings);
        Assert.Equal(published ? 0 : 1, calls);
        Assert.Equal(2, report.RemovedReplays);
        Assert.All(workspace.Store.Load(machine.Route.RouteId).Media, m => Assert.Equal(MediaKind.SegmentClip, m.Kind));
    }

    [Theory]
    [InlineData(HandoffStatus.Discarded, 2)]
    [InlineData(HandoffStatus.Interrupted, 0)]
    [InlineData(HandoffStatus.Failed, 0)]
    public async Task RecoveryCleansDiscardedSourcesAndKeepsUncertainUnreferencedSources(HandoffStatus status, int removed)
    {
        var (machine, request, _) = Captured();
        machine.Route.Segments.Clear();
        machine.Route.Handoffs[0].SegmentId = null;
        machine.Route.Handoffs[0].Status = status;
        workspace.Store.Save(machine.Route);
        var report = await new SegmentCutRecovery(workspace.Store).RecoverAsync((_, _) => throw new InvalidOperationException("No confirmed segment exists."));
        Assert.Empty(report.Warnings);
        Assert.Equal(removed, report.RemovedReplays);
        Assert.Equal(removed == 0, File.Exists(request.SourcePath));
        Assert.Equal(removed == 0, File.Exists(request.Recording!.FilePath));
    }

    [Fact]
    public void AReplayOnlyResultCannotClaimCoverageBeyondTheSavedReplay()
    {
        var (machine, _, result) = Captured();
        var first = result.Segments[0].Parts[0] with { EndTimestamp = 9000, EndSeconds = 8, Probe = result.Segments[0].Parts[0].Probe with { DurationSeconds = 9 } };
        Assert.Throws<ArgumentException>(() => machine.ApplyCutResult(result with
        {
            Segments = [result.Segments[0] with { Parts = [first] }]
        }));
        Assert.Equal(SegmentSliceStatus.Pending, machine.Route.Segments[0].SliceStatus);
    }

    [Fact]
    public async Task FailedLongCutRetainsBothSourcesAndCanBeRecovered()
    {
        var (machine, request, result) = Captured();
        machine.ApplyCutResult(result with { Segments = [result.Segments[0] with { Succeeded = false, Error = "ambiguous seam" }] });
        workspace.Store.Save(machine.Route);
        Assert.Equal(SegmentSliceStatus.Failed, machine.Route.Segments[0].SliceStatus);
        Assert.Equal(0, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        Assert.True(File.Exists(request.SourcePath));
        Assert.True(File.Exists(request.Recording!.FilePath));
        var report = await new SegmentCutRecovery(workspace.Store).RecoverAsync((_, _) => Task.FromResult(result));
        Assert.Empty(report.Warnings);
        Assert.Equal(1, report.SucceededSegments);
    }
}
