using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class MediaReferencesTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Fact]
    public void SharedMediaIsRetainedUntilItsLastLogicalReferenceIsRemoved()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        machine.OnEndKey(200, true);
        machine.OnEndKey(300, true);
        var path = workspace.CreateVideo("shared.mkv");
        var media = new MediaAsset
        {
            ObsSessionId = machine.ObsSessionId, FilePath = path, Kind = MediaKind.SegmentClip
        };
        route.Media.Add(media);
        foreach (var segment in route.Segments)
            segment.Media.Add(new MediaReference { MediaId = media.Id, StartTimestamp = segment.StartTimestamp, EndTimestamp = segment.EndTimestamp });

        Assert.Equal(2, MediaReferences.Count(route)[media.Id]);
        Assert.True(MediaReferences.IsPathReferenced(route, path));
        route.Segments[0].Media.Clear();
        Assert.Equal(1, MediaReferences.Count(route)[media.Id]);
        route.Segments[1].Media.Clear();
        Assert.Equal(0, MediaReferences.Count(route)[media.Id]);
        Assert.False(MediaReferences.IsPathReferenced(route, path));
    }

    [Fact]
    public void CleanupDeletesOnlyUnreferencedClipsAndRemovesThemFromTheManifest()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        var segment = machine.OnEndKey(200, true).SaveCommand!;
        var logical = Assert.Single(route.Segments);
        var unusedPath = workspace.CreateVideo("unused-clip.mkv");
        var usedPath = workspace.CreateVideo("used-clip.mkv");
        var unused = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = unusedPath, Kind = MediaKind.SegmentClip };
        var used = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = usedPath, Kind = MediaKind.SegmentClip };
        route.Media.AddRange([unused, used]);
        logical.Media.Add(new MediaReference { MediaId = used.Id, StartTimestamp = 100, EndTimestamp = 200 });
        workspace.Store.Save(route);

        Assert.Equal(1, SegmentCutFiles.RemoveUnreferencedClips(machine, workspace.Store.Save));

        Assert.False(File.Exists(unusedPath));
        Assert.True(File.Exists(usedPath));
        var durable = workspace.Store.Load(route.RouteId);
        Assert.DoesNotContain(durable.Media, media => media.Id == unused.Id);
        Assert.Contains(durable.Media, media => media.Id == used.Id);
        Assert.Equal(segment.SegmentId, logical.Id);
    }

    [Fact]
    public void CompositeCountsEachPublishedClipOnceWhileRetainedSourcesBackItsUndoHistory()
    {
        var route = workspace.NewRoute();
        var machine = new SegmentStateMachine(route, route.ObsSessions[0].Id);
        var firstId = machine.OnEndKey(200, true).SaveCommand!.SegmentId;
        Assert.Equal(UndoSegmentStatus.Undone, machine.OnUndo(210, true).Status);
        var firstCapture = Assert.Single(route.RetainedSegments);
        var firstPath = workspace.CreateVideo("first-clip.mkv");
        var firstMedia = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = firstPath, Kind = MediaKind.SegmentClip };
        route.Media.Add(firstMedia);
        firstCapture.Status = SegmentStatus.Saved;
        firstCapture.SliceStatus = SegmentSliceStatus.Succeeded;
        firstCapture.Media.Add(new MediaReference { MediaId = firstMedia.Id, StartTimestamp = 100, EndTimestamp = 200 });
        machine.OnEndKey(300, true);
        var secondCapture = route.RetainedSegments.Single(segment => segment.Id != firstCapture.Id);
        var secondPath = workspace.CreateVideo("second-clip.mkv");
        var secondMedia = new MediaAsset { ObsSessionId = machine.ObsSessionId, FilePath = secondPath, Kind = MediaKind.SegmentClip };
        route.Media.Add(secondMedia);
        secondCapture.Status = SegmentStatus.Saved;
        secondCapture.SliceStatus = SegmentSliceStatus.Succeeded;
        secondCapture.Media.Add(new MediaReference { MediaId = secondMedia.Id, StartTimestamp = 200, EndTimestamp = 300 });
        machine.RefreshCompositeSegments();

        Assert.Equal(1, MediaReferences.Count(route)[firstMedia.Id]);
        Assert.Equal(1, MediaReferences.Count(route)[secondMedia.Id]);
        Assert.Equal(firstId, route.Segments[^1].SourceSegmentIds[0]);
    }
}
