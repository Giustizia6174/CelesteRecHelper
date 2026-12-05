using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class MediaRetentionRegressionTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetractedCaptureWithFailedCutRetainsItsUnvalidatedReplayAfterDeathOrExit(bool exit)
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        var segmentId = machine.OnEndKey(200, true).SaveCommand!.SegmentId;
        var request = new ReplaySaveRequest
        {
            ObsSessionId = machine.ObsSessionId, ExpectedDirectory = workspace.VideoDirectory,
            RequestedAtTimestamp = 210, RequestedAtUtc = DateTimeOffset.UtcNow,
            DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(10)
        };
        machine.BeginSave(request, [segmentId]);
        var rawPath = workspace.CreateVideo("failed-cut-original.mkv");
        machine.OnSaveSucceeded(request.Id, new SavedReplay(rawPath, 210, 215,
            request.RequestedAtUtc, request.RequestedAtUtc.AddMilliseconds(5), 3));
        machine.OnCutFailed(request.Id, "Decoder rejected source; coverage has not been verified.");
        machine.OnUndo(220, true);
        if (exit) machine.OnExit(230); else machine.OnDeath(230);
        workspace.Store.Save(route);

        Assert.Equal(0, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        SegmentCutFiles.RemoveUnreferencedClips(machine, workspace.Store.Save);

        Assert.True(File.Exists(rawPath));
        var durable = workspace.Store.Load(route.RouteId);
        Assert.Contains(durable.Media, m => m.FilePath == rawPath);
        Assert.Empty(durable.Segments);
        Assert.Contains(durable.SaveRequests, r => r.Id == request.Id);
    }

    [Fact]
    public void UnknownRequestOutcomeAndLateFailedCutDoNotAuthorizeRawDeletion()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        machine.OnEndKey(200, true);
        var segment = Assert.Single(route.Segments);
        var request = new ReplaySaveRequest
        {
            ObsSessionId = machine.ObsSessionId, ExpectedDirectory = workspace.VideoDirectory,
            RequestedAtTimestamp = 210, RequestedAtUtc = DateTimeOffset.UtcNow,
            DeadlineUtc = DateTimeOffset.UtcNow.AddSeconds(10)
        };
        machine.BeginSave(request, [segment.Id]);
        machine.OnUndo(220, true);
        machine.OnDeath(230);
        workspace.Store.Save(route);
        machine.ReleaseUnusedCaptures();
        Assert.Contains(route.CaptureSegments, s => s.Id == segment.Id);
        Assert.Equal(SaveRequestStatus.Pending, request.Status);
        var rawPath = workspace.CreateVideo("late-raw.mkv");
        Assert.True(machine.OnSaveSucceeded(request.Id, new SavedReplay(rawPath, 210, 240,
            request.RequestedAtUtc, request.RequestedAtUtc.AddMilliseconds(30), 3)));
        machine.OnCutFailed(request.Id, "Unsupported codec");
        workspace.Store.Save(route);
        Assert.Equal(0, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        Assert.True(File.Exists(rawPath));
        Assert.Empty(route.Segments);
    }

    [Fact]
    public void AnotherAssetReferencingTheSamePathProtectsThePhysicalFile()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        machine.OnEndKey(200, true);
        var path = workspace.CreateVideo("shared-physical-file.mkv");
        var consumer = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = path, Kind = MediaKind.SegmentClip };
        var unusedAlias = consumer with { Id = Guid.NewGuid() };
        route.Media.AddRange([consumer, unusedAlias]);
        route.Segments[0].Media.Add(new MediaReference { MediaId = consumer.Id, StartTimestamp = 100, EndTimestamp = 200 });
        workspace.Store.Save(route);
        Assert.Equal(0, SegmentCutFiles.RemoveUnreferencedClips(machine, workspace.Store.Save));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void PendingLegacyMediaAndAnUnresolvedHandoffAreBothConsumers()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        var pending = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = workspace.CreateVideo("pending.mkv"), Kind = MediaKind.SegmentClip };
        var uncertain = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = workspace.CreateVideo("uncertain.mkv"), Kind = MediaKind.Recording };
        route.Media.AddRange([pending, uncertain]);
        route.CurrentLife!.PendingMedia.Add(new MediaReference { MediaId = pending.Id, StartTimestamp = 100, EndTimestamp = 150 });
        route.Handoffs.Add(new LongSegmentHandoff
        {
            ObsSessionId = machine.ObsSessionId, LifeId = route.CurrentLife.Id, StartTimestamp = 100,
            RequestedAtTimestamp = 200, Status = HandoffStatus.Interrupted, RecordingMediaId = uncertain.Id
        });
        workspace.Store.Save(route);
        Assert.Equal(0, SegmentCutFiles.RemoveUnusedReplays(machine, workspace.Store.Save));
        Assert.Equal(0, SegmentCutFiles.RemoveUnreferencedClips(machine, workspace.Store.Save));
        Assert.All(route.Media, m => Assert.True(File.Exists(m.FilePath)));
    }
}
