using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Worker.Media;

namespace CelesteRecHelper.Core.Tests;

public sealed class RouteMergeTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Theory]
    [InlineData(RouteStatus.Completed, false)]
    [InlineData(RouteStatus.Ended, true)]
    [InlineData(RouteStatus.Interrupted, true)]
    public void JobSnapshotsExactClipBoundsAndDoesNotChangeTheManifest(RouteStatus state, bool partial)
    {
        var route = ReadyRoute(state);
        workspace.Store.Save(route);
        var before = File.ReadAllBytes(workspace.Store.GetManifestPath(route.RouteId));
        var job = new RouteMergeJobs(workspace.Store).Create(route, 18);
        var snapshot = AtomicJsonFile.Read<RouteMergeRequest>(job.RequestPath!);
        Assert.Equal(partial, snapshot.Partial);
        Assert.Equal(18, snapshot.Crf);
        Assert.Equal(0.2, Assert.Single(snapshot.Clips).StartSeconds);
        Assert.Equal(0.6, snapshot.Clips[0].EndSeconds);
        Assert.Equal(partial, Path.GetFileNameWithoutExtension(snapshot.OutputPath).EndsWith("_partial", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllBytes(workspace.Store.GetManifestPath(route.RouteId)));
        Assert.Equal(BackgroundJobState.Pending, AtomicJsonFile.Read<BackgroundJobStatus>(Path.Combine(workspace.Store.GetJobDirectory(job.JobId), "status.json")).State);

        File.WriteAllBytes(snapshot.OutputPath, [1]);
        var second = new RouteMergeJobs(workspace.Store).Create(route, 18);
        var secondSnapshot = AtomicJsonFile.Read<RouteMergeRequest>(second.RequestPath!);
        Assert.EndsWith((partial ? "_partial-02" : "-02") + ".mkv", secondSnapshot.OutputPath, StringComparison.Ordinal);
        route.Segments.Clear(); // Later changes do not change either job snapshot.
    }

    [Fact]
    public void JobsRejectRecordingEmptyMissingSavedOrUncutSegmentsAndAmbiguousReferences()
    {
        var route = ReadyRoute(RouteStatus.Completed);
        var jobs = new RouteMergeJobs(workspace.Store);
        route.Status = RouteStatus.Recording;
        Assert.Equal(MergeReadiness.Recording, RouteMergeJobs.Check(route));
        Assert.Throws<InvalidOperationException>(() => jobs.Create(route, 20));
        route.Status = RouteStatus.Completed;
        route.Segments[0].Status = SegmentStatus.SaveFailed;
        Assert.Equal(MergeReadiness.Unsaved, RouteMergeJobs.Check(route));
        route.Segments[0].Status = SegmentStatus.Saved;
        route.Segments[0].SliceStatus = SegmentSliceStatus.Failed;
        Assert.Equal(MergeReadiness.Uncut, RouteMergeJobs.Check(route));
        route.Segments[0].SliceStatus = SegmentSliceStatus.Succeeded;
        route.Segments[0].Media.Add(route.Segments[0].Media[0]);
        Assert.Equal(MergeReadiness.InvalidReferences, RouteMergeJobs.Check(route));
        route.Segments.Clear();
        Assert.Equal(MergeReadiness.Empty, RouteMergeJobs.Check(route));
    }

    [Fact]
    public void RunningJobsRequireBothTheWorkerPidAndItsOriginalStartTime()
    {
        using var process = Process.GetCurrentProcess();
        var job = new BackgroundJobStatus
        {
            JobId = Guid.NewGuid(), RouteId = Guid.NewGuid(), Kind = "route-merge", State = BackgroundJobState.Running,
            WorkerProcessId = process.Id, WorkerStartedAtUtc = process.StartTime.ToUniversalTime()
        };
        Assert.True(RouteMergeJobs.IsRunning(job));
        Assert.False(RouteMergeJobs.IsRunning(job with { WorkerStartedAtUtc = job.WorkerStartedAtUtc.Value.AddDays(-1) }));
        Assert.False(RouteMergeJobs.IsRunning(job with { State = BackgroundJobState.Succeeded }));
        Assert.False(RouteMergeJobs.IsRunning(job with { WorkerProcessId = null }));
    }

    [MediaToolsFact]
    public async Task PreciselyTrimsJoinsAndNormalizesVideoAndAllAudioTracksWithoutChangingSources()
    {
        var first = Path.Combine(workspace.VideoDirectory, "红绿蓝.mkv");
        var second = Path.Combine(workspace.VideoDirectory, "yellow.mkv");
        await Ffmpeg(["-f", "lavfi", "-i", "color=c=red:s=64x64:r=10:d=1",
            "-f", "lavfi", "-i", "color=c=lime:s=64x64:r=10:d=1", "-f", "lavfi", "-i", "color=c=blue:s=64x64:r=10:d=1",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3",
            "-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
            "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]", "-map", "[v]", "-map", "3:a", "-map", "4:a",
            "-t", "3", "-c:v", "ffv1", "-c:a", "pcm_s16le", "-y", first]);
        await Ffmpeg(["-f", "lavfi", "-i", "color=c=yellow:s=128x96:r=20:d=2", "-c:v", "ffv1", "-y", second]);
        var bytes = await File.ReadAllBytesAsync(first);
        var request = Request(first, 1.1, 1.8) with
        {
            Clips = [Clip(first, 1, 1.1, 1.8), Clip(second, 2, 0.5, 1.1)]
        };
        var phases = new List<string>();
        var result = await new RouteMerger(Tool("ffmpeg"), Tool("ffprobe")).MergeAsync(request,
            workspace.Store.GetJobDirectory(request.JobId), (phase, _, _) => phases.Add(phase));
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal("h264", result.Probe.VideoCodec);
        Assert.Equal(64, result.Probe.Width);
        Assert.Equal(64, result.Probe.Height);
        Assert.Equal(2, result.Probe.AudioTracks.Count);
        Assert.All(result.Probe.AudioTracks, track =>
        {
            Assert.Equal("aac", track.Codec);
            Assert.Equal(48000, track.SampleRate);
            Assert.Equal(2, track.Channels);
        });
        Assert.InRange(result.Probe.DurationSeconds, 1.29, 1.4);
        var pixels = await Pixels(result.FilePath);
        Assert.Equal(13 * 3, pixels.Length);
        for (var frame = 0; frame < 13; frame++)
        {
            var red = pixels[frame * 3];
            var green = pixels[frame * 3 + 1];
            var blue = pixels[frame * 3 + 2];
            Assert.True(green > 180 && blue < 50 && (frame < 7 ? red < 50 : red > 180),
                $"Frame {frame}: RGB {red}/{green}/{blue}; keyframe margins or a wrong clip leaked into the output.");
        }
        Assert.Equal(bytes, await File.ReadAllBytesAsync(first));
        Assert.True(File.Exists(second));
        Assert.Contains("joining", phases);
        Assert.Equal("validating", phases[^1]);
        Assert.Empty(Directory.GetFiles(workspace.Store.GetJobDirectory(request.JobId), "*.mkv", SearchOption.AllDirectories));
    }

    [MediaToolsFact]
    public async Task FailedJobRetainsItsSnapshotAndSourcesAndCanBeRetried()
    {
        var source = Path.Combine(workspace.VideoDirectory, "late.mkv");
        var request = Request(source, 0.2, 0.6);
        var requestPath = workspace.Store.GetJobRequestPath(request.JobId);
        AtomicJsonFile.Write(requestPath, request);
        var snapshot = await File.ReadAllBytesAsync(requestPath);
        var job = new RouteMergeJob(Tool("ffmpeg"), Tool("ffprobe"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => job.RunAsync(requestPath));
        var statusPath = Path.Combine(workspace.Store.GetJobDirectory(request.JobId), "status.json");
        Assert.Equal(BackgroundJobState.Failed, AtomicJsonFile.Read<BackgroundJobStatus>(statusPath).State);
        Assert.False(File.Exists(request.OutputPath));
        AssertNoMergeLockInJobDirectory(request);
        Assert.False(File.Exists(RouteMergeJob.GetLockPath(request)));
        await Ffmpeg(["-f", "lavfi", "-i", "color=c=red:s=64x64:r=10:d=1", "-c:v", "ffv1", "-y", source]);
        await job.RunAsync(requestPath);
        var status = AtomicJsonFile.Read<BackgroundJobStatus>(statusPath);
        Assert.Equal(BackgroundJobState.Succeeded, status.State);
        Assert.Equal(1, status.Progress);
        Assert.Equal(snapshot, await File.ReadAllBytesAsync(requestPath));
        Assert.True(File.Exists(request.OutputPath));
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(workspace.Store.GetJobResultPath(request.JobId)));
        AssertNoMergeLockInJobDirectory(request);
        Assert.False(File.Exists(RouteMergeJob.GetLockPath(request)));
    }

    [MediaToolsFact]
    public async Task MergeRejectsMissingCoverageAndNeverPublishesAnIncompleteVideo()
    {
        var source = Path.Combine(workspace.VideoDirectory, "short.mkv");
        await Ffmpeg(["-f", "lavfi", "-i", "color=c=red:s=64x64:r=10:d=1", "-c:v", "ffv1", "-y", source]);
        var request = Request(source, 0.2, 5);
        await Assert.ThrowsAsync<InvalidDataException>(() => new RouteMerger(Tool("ffmpeg"), Tool("ffprobe"))
            .MergeAsync(request, workspace.Store.GetJobDirectory(request.JobId)));
        Assert.False(File.Exists(request.OutputPath));
        Assert.True(File.Exists(source));
    }

    [MediaToolsFact]
    public async Task InterruptedMergePreservesExistingOutputAndRetainsARetryableStatus()
    {
        var request = Request(workspace.CreateVideo(), 0.2, 0.6);
        Directory.CreateDirectory(Path.GetDirectoryName(request.OutputPath)!);
        await File.WriteAllBytesAsync(request.OutputPath, [9, 8, 7]);
        var requestPath = workspace.Store.GetJobRequestPath(request.JobId);
        AtomicJsonFile.Write(requestPath, request);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new RouteMergeJob(Tool("ffmpeg"), Tool("ffprobe"))
            .RunAsync(requestPath, cancel.Token));
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(request.OutputPath));
        var status = AtomicJsonFile.Read<BackgroundJobStatus>(Path.Combine(workspace.Store.GetJobDirectory(request.JobId), "status.json"));
        Assert.Equal(BackgroundJobState.Failed, status.State);
        Assert.Contains("interrupted", status.Error);
        AssertNoMergeLockInJobDirectory(request);
        Assert.False(File.Exists(RouteMergeJob.GetLockPath(request)));
    }

    [Fact]
    public async Task TheSameMergeJobCannotRunTwiceOrOverwriteTheActiveWorkersStatus()
    {
        var request = Request(workspace.CreateVideo(), 0.2, 0.6);
        var requestPath = workspace.Store.GetJobRequestPath(request.JobId);
        AtomicJsonFile.Write(requestPath, request);
        var statusPath = Path.Combine(workspace.Store.GetJobDirectory(request.JobId), "status.json");
        await File.WriteAllTextAsync(statusPath, "active worker status");
        var lockPath = RouteMergeJob.GetLockPath(request);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        using (var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            AssertNoMergeLockInJobDirectory(request);
            Assert.True(File.Exists(lockPath));
            await Assert.ThrowsAnyAsync<IOException>(() => new RouteMergeJob("unused", "unused").RunAsync(requestPath));
            Assert.Equal("active worker status", await File.ReadAllTextAsync(statusPath));
        }
        File.Delete(lockPath);
    }

    private void AssertNoMergeLockInJobDirectory(RouteMergeRequest request)
    {
        Assert.False(File.Exists(Path.Combine(workspace.Store.GetJobDirectory(request.JobId), ".merge.lock")));
    }
    private RouteManifest ReadyRoute(RouteStatus state)
    {
        var route = workspace.NewRoute() with { Status = state, CurrentLife = null };
        var media = new MediaAsset { ObsSessionId = route.ObsSessions[0].Id, FilePath = workspace.CreateVideo(), Kind = MediaKind.SegmentClip };
        route.Media.Add(media);
        route.Segments.Add(new LogicalSegment
        {
            LifeId = Guid.NewGuid(), ObsSessionId = media.ObsSessionId, StartTimestamp = 100, EndTimestamp = 500,
            Status = SegmentStatus.Saved, SliceStatus = SegmentSliceStatus.Succeeded,
            Media = [new MediaReference { MediaId = media.Id, StartTimestamp = 100, EndTimestamp = 500, StartSeconds = 0.2, EndSeconds = 0.6 }]
        });
        return route;
    }

    private RouteMergeRequest Request(string path, double start, double end) => new()
    {
        JobId = Guid.NewGuid(), RouteId = Guid.NewGuid(), MapName = "测试地图", Partial = true,
        OutputPath = Path.Combine(workspace.VideoDirectory, "Completed", "test_partial.mkv"), Clips = [Clip(path, 1, start, end)]
    };
    private static RouteMergeClip Clip(string path, int sequence, double start, double end) => new()
    {
        SegmentId = Guid.NewGuid(), Sequence = sequence, FilePath = path, StartSeconds = start, EndSeconds = end
    };
    private static string Tool(string name) => MediaToolsFactAttribute.Tool(name);
    private static async Task Ffmpeg(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(Tool("ffmpeg")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        info.ArgumentList.Add("-v"); info.ArgumentList.Add("error");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
    private static async Task<byte[]> Pixels(string path)
    {
        var info = new ProcessStartInfo(Tool("ffmpeg"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-i", path, "-vf", "crop=2:2:iw/2:ih/2,scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        using var bytes = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(bytes);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
        return bytes.ToArray();
    }
}
