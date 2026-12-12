using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Worker.Media;

namespace CelesteRecHelper.Core.Tests;

public sealed class HandoffCutterTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();
    private SegmentCutter Cutter() => new(MediaToolsFactAttribute.Tool("ffmpeg"), MediaToolsFactAttribute.Tool("ffprobe"));

    private async Task<(SegmentCutRequest Request, string Original)> Sources(bool bframes = false, bool stationary = false, double replayOffset = 0, double recordingOffset = 0)
    {
        var original = Path.Combine(workspace.VideoDirectory, "original.mkv");
        var replay = Path.Combine(workspace.VideoDirectory, "replay.mkv");
        var recording = Path.Combine(workspace.VideoDirectory, "recording.mkv");
        await Ffmpeg(["-f", "lavfi", "-i", stationary ? "color=c=black:size=96x64:rate=20:duration=10" : "testsrc2=size=96x64:rate=20:duration=10",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10", "-map", "0:v", "-map", "1:a", "-map", "1:a",
            "-c:v", bframes ? "libx264" : "ffv1", "-g", "20", "-bf", bframes ? "2" : "0", "-c:a", "pcm_s16le", original]);
        await Ffmpeg(["-i", original, "-t", "6", "-map", "0", "-c", "copy", replay]);
        await Ffmpeg(["-ss", "4", "-i", original, "-t", "6", "-map", "0", "-c", "copy", recording]);
        var replayProbe = await new MediaProbe(MediaToolsFactAttribute.Tool("ffprobe")).ProbeForStreamCopyAsync(replay);
        foreach (var (source, offset) in new[] { (replay, replayOffset), (recording, recordingOffset) })
        {
            if (offset == 0) continue;
            var shifted = Path.ChangeExtension(source, ".shifted.mkv");
            await Ffmpeg(["-i", source, "-map", "0", "-c", "copy", "-output_ts_offset",
                offset.ToString(System.Globalization.CultureInfo.InvariantCulture), shifted]);
            File.Move(shifted, source, overwrite: true);
            var shiftedProbe = await new MediaProbe(MediaToolsFactAttribute.Tool("ffprobe")).ProbeForStreamCopyAsync(source);
            Assert.True(double.Parse(shiftedProbe.RawMetadata.GetProperty("format").GetProperty("start_time").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture) >= offset - 0.001);
        }
        return (new SegmentCutRequest
        {
            RouteId = Guid.NewGuid(), ObsSessionId = Guid.NewGuid(), SaveRequestId = Guid.NewGuid(),
            SourceMediaId = Guid.NewGuid(), SourcePath = replay, OutputDirectory = workspace.VideoDirectory,
            MapName = "长片段测试", MapSid = "test/long", ClockFrequency = 1000, SaveRequestedAtTimestamp = (long)Math.Round(SegmentCutter.VideoEndSeconds(replayProbe) * 1000),
            Recording = new RecordingCutSource { MediaId = Guid.NewGuid(), FilePath = recording, StartedAtTimestamp = 4000 },
            Segments = [new SegmentCutItem { SegmentId = Guid.NewGuid(), Sequence = 1, StartTimestamp = 1000, EndTimestamp = 9000 }]
        }, original);
    }

    [MediaToolsFact]
    public Task VerifiedHandoffCutsAndMergesWithoutDroppingOrDuplicatingOverlapFrames() => VerifyHandoffAsync(false);

    [MediaToolsFact]
    public Task BFramesAndMultipleAudioTracksSurviveTheHandoffAndFinalMerge() => VerifyHandoffAsync(true);

    [MediaToolsFact]
    public Task NonZeroReplayAndRecordingOriginsPreserveTheExactHandoffFrames() => VerifyHandoffAsync(false, 5, 11.125);

    [MediaToolsFact]
    public Task BFramesWithNonZeroOriginsPreserveTheExactHandoffFrames() => VerifyHandoffAsync(true, 5, 11.125);

    private async Task VerifyHandoffAsync(bool bframes, double replayOffset = 0, double recordingOffset = 0)
    {
        var (request, original) = await Sources(bframes, replayOffset: replayOffset, recordingOffset: recordingOffset);
        var result = await Cutter().CutAsync(request);
        var item = Assert.Single(result.Segments);
        Assert.True(item.Succeeded, item.Error);
        Assert.Equal(OverlapStatus.Verified, result.Seam!.Status);
        Assert.Equal(2, item.Parts.Count);
        Assert.Equal(item.Parts[0].EndTimestamp, item.Parts[1].StartTimestamp);
        Assert.All(item.Parts, part =>
        {
            Assert.Equal(2, part.Probe.AudioTracks.Count);
            Assert.InRange(part.Probe.DurationSeconds, part.EndSeconds, part.EndSeconds + 0.8);
        });
        Assert.InRange(item.Parts.Sum(p => p.EndSeconds - p.StartSeconds), 7.999, 8.001);
        var verifier = new HandoffVerifier(MediaToolsFactAttribute.Tool("ffmpeg"), MediaToolsFactAttribute.Tool("ffprobe"));
        var expected = await verifier.ReadHashesAsync(original, 1, 8);
        var actual = new List<VideoFrameHash>();
        foreach (var part in item.Parts)
            actual.AddRange(await verifier.ReadHashesAsync(part.FilePath, part.StartSeconds, part.EndSeconds - part.StartSeconds));
        Assert.True(expected.Select(f => f.Hash).SequenceEqual(actual.Select(f => f.Hash)),
            System.Text.Json.JsonSerializer.Serialize(new { result.Seam, Parts = item.Parts.Select(p => new { p.StartSeconds, p.EndSeconds, p.Probe.FirstVideoFrameSeconds }), Expected = expected.Take(3), Actual = actual.Take(3), ExpectedCount = expected.Count, ActualCount = actual.Count }));
        var output = Path.Combine(workspace.VideoDirectory, "Completed", "long.mkv");
        var merge = new RouteMergeRequest
        {
            JobId = Guid.NewGuid(), RouteId = request.RouteId, MapName = request.MapName, OutputPath = output,
            Clips = item.Parts.Select((part, index) => new RouteMergeClip
            {
                SegmentId = item.SegmentId, Sequence = index + 1, FilePath = part.FilePath,
                StartSeconds = part.StartSeconds, EndSeconds = part.EndSeconds
            }).ToList()
        };
        var final = await new RouteMerger(MediaToolsFactAttribute.Tool("ffmpeg"), MediaToolsFactAttribute.Tool("ffprobe"))
            .MergeAsync(merge, Path.Combine(workspace.Root, "merge"));
        Assert.Equal(1, final.SegmentCount);
        Assert.InRange(final.Probe.DurationSeconds, 7.95, 8.12);
        Assert.Equal(2, final.Probe.AudioTracks.Count);
        Assert.Equal(160, (await verifier.ReadHashesAsync(final.FilePath, 0, 9)).Count);
        Assert.True(File.Exists(request.SourcePath));
        Assert.True(File.Exists(request.Recording!.FilePath));
        Assert.Empty(Directory.EnumerateFiles(workspace.VideoDirectory, "*.lock", SearchOption.AllDirectories));
    }

    [MediaToolsFact]
    public async Task ConfirmationDuringOverlapUsesOnlyTheReplayAndNeedsNoSeam()
    {
        var (request, _) = await Sources(stationary: true);
        request = request with { Segments = [request.Segments[0] with { EndTimestamp = 5000 }] };
        var result = await Cutter().CutAsync(request);
        var item = Assert.Single(result.Segments);
        Assert.True(item.Succeeded, item.Error);
        Assert.Null(result.Seam);
        Assert.Equal(request.SourceMediaId, Assert.Single(item.Parts).SourceMediaId);
        Assert.InRange(item.Parts[0].EndSeconds - item.Parts[0].StartSeconds, 3.999, 4.001);
    }

    [MediaToolsFact]
    public async Task AmbiguousOverlapKeepsSourcesAndDoesNotPublishASuccessfulCut()
    {
        var (request, _) = await Sources(stationary: true);
        var result = await Cutter().CutAsync(request);
        var item = Assert.Single(result.Segments);
        Assert.False(item.Succeeded);
        Assert.Equal(OverlapStatus.Inconclusive, result.Seam!.Status);
        Assert.Empty(item.Parts);
        Assert.True(File.Exists(request.SourcePath));
        Assert.True(File.Exists(request.Recording!.FilePath));
    }

    [MediaToolsFact]
    public async Task MissingReplayStartAndRecordingEndCannotPublishACompleteSegment()
    {
        var (request, _) = await Sources();
        var lostStart = request with { SaveRequestedAtTimestamp = 20000 };
        var lostEnd = request with { Segments = [request.Segments[0] with { EndTimestamp = 20000 }] };
        foreach (var input in new[] { lostStart, lostEnd })
        {
            var result = await Cutter().CutAsync(input);
            Assert.False(Assert.Single(result.Segments).Succeeded);
            Assert.True(File.Exists(input.SourcePath));
            Assert.True(File.Exists(input.Recording!.FilePath));
        }
    }

    [MediaToolsFact]
    public async Task MissingRecordingCannotPublishACut()
    {
        var (request, _) = await Sources();
        File.Delete(request.Recording!.FilePath);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Cutter().CutAsync(request));
        Assert.True(File.Exists(request.SourcePath));
        Assert.Empty(Directory.EnumerateFiles(workspace.VideoDirectory, "*.lock", SearchOption.AllDirectories));
    }

    private static async Task Ffmpeg(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(MediaToolsFactAttribute.Tool("ffmpeg"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-y" }.Concat(arguments)) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
    }
}
