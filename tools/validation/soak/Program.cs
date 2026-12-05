// Long-session soak test for the published Worker, without OBS or the game.
// Simulates N replay saves of a long play session. Every source frame carries its absolute session index, encoded
// as 16 black/white blocks so it can be read back exactly after re-encoding. Each replay is cut with cut-segments
// (the replay is then deleted, as in the live flow) and all clips are merged with merge-route. The merged video is
// decoded and every frame's index is read back to measure each seam: frames repeated or skipped at the joins.
// Records cut and merge time, peak Worker memory and peak disk use.
// Usage: Soak <worker.exe> <ffmpeg.exe> <work-dir> [segments=40] [bufferSeconds=60]
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

var worker = Path.GetFullPath(args[0]);
var ffmpeg = Path.GetFullPath(args[1]);
var work = Path.GetFullPath(args[2]);
var segments = args.Length > 3 ? int.Parse(args[3]) : 40;
var buffer = args.Length > 4 ? double.Parse(args[4], CultureInfo.InvariantCulture) : 60;
const int Fps = 60, Width = 640, Height = 360, Bits = 20, Block = 32; // 2^20 frames = 4.8 h at 60 fps
const long Hz = 10_000_000;
if (Directory.Exists(work)) Directory.Delete(work, true);
var videos = Directory.CreateDirectory(Path.Combine(work, "videos")).FullName;
var jobs = Directory.CreateDirectory(Path.Combine(work, "jobs")).FullName;
var routeId = Guid.NewGuid();
var rng = new Random(20261205);
long peakWorkingSet = 0, peakDisk = 0;
var total = Stopwatch.StartNew();
var cutSeconds = new List<double>();
var containerOverVideoMs = new List<double>(); // container duration minus end of the last video frame
string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

async Task<int> Run(string exe, Stream? stdin, params string[] a)
{
    var info = new ProcessStartInfo(exe)
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        RedirectStandardInput = stdin is not null
    };
    foreach (var x in a) info.ArgumentList.Add(x);
    using var p = Process.Start(info)!;
    var err = p.StandardError.ReadToEndAsync();
    var outp = p.StandardOutput.ReadToEndAsync();
    var feed = stdin is null ? Task.CompletedTask : Task.Run(async () =>
    {
        await stdin.CopyToAsync(p.StandardInput.BaseStream);
        p.StandardInput.Close();
    });
    while (!p.HasExited)
    {
        try { p.Refresh(); if (Path.GetFileName(exe) == Path.GetFileName(worker)) peakWorkingSet = Math.Max(peakWorkingSet, p.PeakWorkingSet64); }
        catch (InvalidOperationException) { }
        await Task.Delay(100);
    }
    await p.WaitForExitAsync();
    await feed;
    if (p.ExitCode != 0) Console.Error.WriteLine($"{Path.GetFileName(exe)} {string.Join(' ', a.Take(3))}: {(await err).Trim()}");
    return p.ExitCode;
}
long DirSize(string d) => Directory.Exists(d) ? Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

// Raw gray frames whose top row of blocks encodes the frame index in binary, generated one frame at a time.
Stream Frames(long first, int count) => new FrameStream(first, count, Width, Height, Bits, Block);

var mergeClips = new List<RouteMergeClip>();
var expectedIndices = new List<long>();
var idealStarts = new List<long>();
long sessionFrame = 0;
for (var i = 1; i <= segments; i++)
{
    var length = Math.Round(3 + rng.NextDouble() * 20, 3);                          // confirmed segment 3–23 s
    var lead = Math.Round(Math.Min(buffer - length - 1, 2 + rng.NextDouble() * 20), 3); // older buffer footage
    var frames = (int)Math.Round((lead + length + 0.5) * Fps);
    var source = Path.Combine(videos, $"Replay {i:000}.mkv");
    var startFrame = sessionFrame;
    if (await Run(ffmpeg, Frames(startFrame, frames), "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "gray", "-s", $"{Width}x{Height}", "-r", $"{Fps}", "-i", "-",
            "-f", "lavfi", "-i", $"sine=frequency={300 + i * 7}:sample_rate=48000:duration={N(frames / (double)Fps)}",
            "-c:v", "libx264", "-g", "120", "-bf", "2", "-preset", "veryfast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-shortest", "-y", source) != 0)
        return 1;
    sessionFrame += frames;
    var duration = frames / (double)Fps;
    // Game clock: the save request lands at the end of the file; the segment ends 0.5 s before it.
    var saveAt = 1_000_000_000L + i * 1_000_000_000L;
    var end = saveAt - (long)(0.5 * Hz);
    var start = end - (long)(length * Hz);
    var segId = Guid.NewGuid();
    var request = new SegmentCutRequest
    {
        RouteId = routeId, SaveRequestId = Guid.NewGuid(), SourceMediaId = Guid.NewGuid(), ObsSessionId = Guid.NewGuid(),
        SourcePath = source, OutputDirectory = videos, MapName = "Soak", ClockFrequency = Hz, SaveRequestedAtTimestamp = saveAt,
        Segments = [new SegmentCutItem { SegmentId = segId, Sequence = i, StartTimestamp = start, EndTimestamp = end }]
    };
    var requestPath = Path.Combine(jobs, $"cut-{i:000}.json");
    var resultPath = Path.Combine(jobs, $"cut-{i:000}.result.json");
    AtomicJsonFile.Write(requestPath, request);
    var t = Stopwatch.StartNew();
    if (await Run(worker, null, "cut-segments", requestPath, "--output", resultPath) != 0) return 1;
    cutSeconds.Add(t.Elapsed.TotalSeconds);
    var cutResult = AtomicJsonFile.Read<SegmentCutResult>(resultPath);
    if (cutResult.SourceProbe is { } sp)
        containerOverVideoMs.Add((sp.DurationSeconds - (sp.LastVideoFrameSeconds + 1.0 / Fps)) * 1000);
    var item = cutResult.Segments.Single();
    if (!item.Succeeded) { Console.Error.WriteLine($"cut {i} failed: {item.Error}"); return 1; }
    mergeClips.Add(new RouteMergeClip
    {
        SegmentId = segId, Sequence = i, FilePath = item.FilePath!, StartSeconds = item.StartSeconds!.Value, EndSeconds = item.EndSeconds!.Value
    });
    // Ideal frames for this confirmed interval: from (duration - 0.5 - length) to (duration - 0.5) in the source.
    var firstIdeal = (long)Math.Round((duration - 0.5 - length) * Fps);
    var lastIdeal = (long)Math.Round((duration - 0.5) * Fps) - 1;
    for (var f = firstIdeal; f <= lastIdeal; f++) expectedIndices.Add(startFrame + f);
    idealStarts.Add(startFrame + firstIdeal);
    peakDisk = Math.Max(peakDisk, DirSize(videos));
    File.Delete(source); // the live flow deletes the full replay once its cut is verified
}

var jobId = Guid.NewGuid();
var mergeDir = Directory.CreateDirectory(Path.Combine(jobs, jobId.ToString("N"))).FullName;
var output = Path.Combine(videos, "Completed", "soak.mkv");
var mergeRequest = Path.Combine(mergeDir, "request.json");
AtomicJsonFile.Write(mergeRequest, new RouteMergeRequest
{
    JobId = jobId, RouteId = routeId, MapName = "Soak", OutputPath = output, Crf = 23, Clips = mergeClips
});
var mt = Stopwatch.StartNew();
if (await Run(worker, null, "merge-route", mergeRequest) != 0) return 1;
var mergeSeconds = mt.Elapsed.TotalSeconds;
peakDisk = Math.Max(peakDisk, DirSize(videos) + DirSize(jobs));

// Decode the merged video and read back every frame's index from the block row.
var raw = Path.Combine(work, "merged.gray");
await Run(ffmpeg, null, "-hide_banner", "-loglevel", "error", "-i", output, "-map", "0:v:0",
    "-vf", $"scale={Width}:{Height},format=gray", "-f", "rawvideo", "-y", raw);
var actual = new List<long>();
using (var s = File.OpenRead(raw))
{
    var frame = new byte[Width * Height];
    while (s.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) == frame.Length)
    {
        long index = 0;
        for (var b = 0; b < Bits; b++)
            if (frame[(Block / 2) * Width + b * Block + Block / 2] > 128) index |= 1L << b;
        actual.Add(index);
    }
}
File.Delete(raw);

// Per seam: each segment's frames are a contiguous run of session indices. A new run starts wherever the index
// does not follow the previous frame. Compare each run's first index with that segment's ideal first index.
// A repeated frame (index == previous) is padding from frame-count quantisation, not a new run; count it apart.
var runStarts = new List<long> { actual[0] };
var repeatedFrames = 0;
for (var f = 1; f < actual.Count; f++)
{
    if (actual[f] == actual[f - 1]) { repeatedFrames++; continue; }
    if (actual[f] != actual[f - 1] + 1) runStarts.Add(actual[f]);
}
var seamOffsets = runStarts.Zip(idealStarts, (got, ideal) => got - ideal).ToList();
if (runStarts.Count != segments)
    Console.Error.WriteLine($"Expected {segments} contiguous runs but found {runStarts.Count}: frames were repeated or skipped inside a segment.");
var maxSeamError = runStarts.Count != segments ? long.MaxValue : seamOffsets.Max(o => Math.Abs(o));
var report = new Dictionary<string, object?>
{
    ["segments"] = segments, ["bufferSeconds"] = buffer,
    ["sessionSeconds"] = Math.Round(sessionFrame / (double)Fps, 1),
    ["confirmedSeconds"] = Math.Round(mergeClips.Sum(c => c.EndSeconds - c.StartSeconds), 3),
    ["outputFrames"] = actual.Count, ["expectedFrames"] = expectedIndices.Count, ["contiguousRuns"] = runStarts.Count, ["repeatedFrames"] = repeatedFrames,
    ["seamStartErrorFramesMax"] = maxSeamError,
    ["seamStartErrorFramesHistogram"] = seamOffsets.GroupBy(o => o).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count()),
    ["containerOverVideoMsAvg"] = containerOverVideoMs.Count == 0 ? null : Math.Round(containerOverVideoMs.Average(), 1),
    ["seamStartErrorMsAvg"] = Math.Round(seamOffsets.Average() * 1000.0 / Fps, 1),
    ["nonMonotonicFrames"] = actual.Zip(actual.Skip(1)).Count(p => p.Second < p.First),
    ["cutSecondsAvg"] = Math.Round(cutSeconds.Average(), 3), ["cutSecondsMax"] = Math.Round(cutSeconds.Max(), 3),
    ["mergeSeconds"] = Math.Round(mergeSeconds, 1),
    ["peakWorkerWorkingSetMB"] = Math.Round(peakWorkingSet / 1048576.0, 1),
    ["peakDiskMB"] = Math.Round(peakDisk / 1048576.0, 1),
    ["outputMB"] = Math.Round(new FileInfo(output).Length / 1048576.0, 1),
    ["totalSeconds"] = Math.Round(total.Elapsed.TotalSeconds, 1)
};
var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(work, "summary.json"), json);
Console.WriteLine(json);
// Pass: segments are contiguous, no frame goes backwards, and every seam is within the version-1 tolerance of
// 100 ms (6 frames at 60 fps) — the plan accepts this until clock calibration exists. The measured offset is
// reported either way so a regression is visible even when it still passes.
const int ToleranceFrames = 6;
return maxSeamError <= ToleranceFrames && Math.Abs(actual.Count - expectedIndices.Count) <= segments ? 0 : 2;

sealed class FrameStream(long first, int count, int width, int height, int bits, int block) : Stream
{
    private readonly byte[] frame = new byte[width * height];
    private int next;
    private int offset = width * height;

    public override int Read(byte[] buffer, int start, int length)
    {
        if (offset == frame.Length)
        {
            if (next == count) return 0;
            var index = first + next++;
            Array.Fill(frame, (byte)64);
            for (var b = 0; b < bits; b++)
            {
                var value = (byte)(((index >> b) & 1) == 1 ? 255 : 0);
                for (var y = 0; y < block; y++) Array.Fill(frame, value, y * width + b * block, block);
            }
            offset = 0;
        }
        var n = Math.Min(length, frame.Length - offset);
        Array.Copy(frame, offset, buffer, start, n);
        offset += n;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int o, int c) => throw new NotSupportedException();
}
