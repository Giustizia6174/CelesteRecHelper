using System.Diagnostics;
using System.Globalization;
using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Worker.Media;

public sealed class RouteMerger(string ffmpeg, string ffprobe)
{
    public async Task<RouteMergeResult> MergeAsync(RouteMergeRequest request, string jobDirectory,
        Action<string, int, double>? progress = null, CancellationToken ct = default)
    {
        Validate(request);
        var output = Path.GetFullPath(request.OutputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var normalized = Path.Combine(Path.GetFullPath(jobDirectory), "normalized");
        Directory.CreateDirectory(normalized);
        var temporary = Path.Combine(Path.GetDirectoryName(output)!, $".{request.JobId:N}.part.mkv");
        var intermediates = new List<string>();
        var durations = new List<double>();
        var probe = new MediaProbe(ffprobe);
        progress?.Invoke("probing", 0, 0);
        var sources = new List<MediaProbeResult>();
        foreach (var clip in request.Clips)
        {
            ct.ThrowIfCancellationRequested();
            var source = await probe.ProbeForStreamCopyAsync(clip.FilePath, ct).ConfigureAwait(false);
            if (clip.StartSeconds + FrameDuration(source.FrameRate) + 0.05 < source.FirstVideoFrameSeconds ||
                clip.EndSeconds > source.DurationSeconds + 0.1 ||
                clip.EndSeconds > source.LastVideoFrameSeconds + FrameDuration(source.FrameRate) + 0.1)
                throw new InvalidDataException($"Segment {clip.Sequence} is missing the end of its required interval.");
            sources.Add(source);
        }
        var width = (sources[0].Width + 1) / 2 * 2;
        var height = (sources[0].Height + 1) / 2 * 2;
        var fps = sources[0].FrameRate;
        var frameDuration = FrameDuration(fps);
        var tracks = sources.Max(source => source.AudioTracks.Count);
        try
        {
            for (var index = 0; index < request.Clips.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("rendering", index, 0.8 * index / request.Clips.Count);
                var clip = request.Clips[index];
                var source = sources[index];
                // Round to the nearest whole frame. Rounding up added a cloned last frame at most seams; rounding to
                // nearest keeps each segment within half a frame of its confirmed length without a systematic bias.
                var frames = Math.Max(1, (int)Math.Round((clip.EndSeconds - clip.StartSeconds) / frameDuration, MidpointRounding.AwayFromZero));
                var duration = frames * frameDuration;
                var path = Path.Combine(normalized, $"{index + 1:000000}.mkv");
                var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-xerror", "-copyts", "-i", clip.FilePath };
                if (source.AudioTracks.Count < tracks)
                    arguments.AddRange(["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"]);
                var filters = new List<string>
                {
                    $"[0:v:0]trim=start={N(clip.StartSeconds)}:end={N(clip.EndSeconds)},setpts=PTS-STARTPTS," +
                    $"fps={fps},scale={width}:{height}:force_original_aspect_ratio=decrease," +
                    $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p," +
                    $"tpad=stop_mode=clone:stop_duration={N(frameDuration * 2)},trim=end_frame={frames}[v]"
                };
                for (var track = 0; track < tracks; track++)
                {
                    var input = track < source.AudioTracks.Count ? $"0:{source.AudioTracks[track].Index}" : "1:a:0";
                    var trim = track < source.AudioTracks.Count
                        ? $"atrim=start={N(clip.StartSeconds)}:end={N(clip.EndSeconds)},asetpts=PTS-{N(clip.StartSeconds)}/TB,"
                        : "asetpts=PTS-STARTPTS,";
                    filters.Add($"[{input}]{trim}aresample=48000:async=1:first_pts=0," +
                        $"aformat=sample_fmts=s16:channel_layouts=stereo,apad,atrim=duration={N(duration)}[a{track}]");
                }
                arguments.AddRange(["-filter_complex", string.Join(';', filters), "-map", "[v]"]);
                for (var track = 0; track < tracks; track++) arguments.AddRange(["-map", $"[a{track}]"]);
                // PCM avoids accumulating a new AAC priming/padding delay at every join.
                arguments.AddRange(["-c:v", "libx264", "-preset", "fast", "-crf", request.Crf.ToString(CultureInfo.InvariantCulture),
                    "-bf", "0", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2",
                    "-t", N(duration), "-y", path]);
                await RunAsync(arguments, ct).ConfigureAwait(false);
                var check = await probe.ProbeForStreamCopyAsync(path, ct).ConfigureAwait(false);
                CheckOutput(check, width, height, tracks, duration, frameDuration * 2 + 0.05);
                intermediates.Add(path);
                durations.Add(duration);
            }
            var concat = Path.Combine(jobDirectory, "concat.txt");
            await File.WriteAllLinesAsync(concat, intermediates.SelectMany((_, index) => new[]
            {
                $"file 'normalized/{index + 1:000000}.mkv'", $"duration {N(durations[index])}"
            }), ct).ConfigureAwait(false);
            progress?.Invoke("joining", request.Clips.Count, 0.8);
            await RunAsync(["-hide_banner", "-loglevel", "error", "-xerror", "-f", "concat", "-safe", "1", "-i", concat,
                "-map", "0", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
                "-t", N(durations.Sum()), "-y", temporary], ct).ConfigureAwait(false);
            progress?.Invoke("validating", request.Clips.Count, 0.9);
            var final = await probe.ProbeForStreamCopyAsync(temporary, ct).ConfigureAwait(false);
            CheckOutput(final, width, height, tracks, durations.Sum(), frameDuration * 2 + 0.1);
            if (final.VideoCodec != "h264" || final.AudioTracks.Any(track => track.Codec != "aac"))
                throw new InvalidDataException("The completed file has unexpected codecs.");
            await RunAsync(["-hide_banner", "-loglevel", "error", "-xerror", "-i", temporary,
                "-map", "0", "-f", "null", "-"], ct).ConfigureAwait(false);
            // The visible Completed file is published only after all checks and a full decode succeed.
            File.Move(temporary, output, overwrite: true);
            foreach (var path in intermediates) TryDelete(path);
            return new RouteMergeResult(request.JobId, request.RouteId, output, request.Partial,
                request.Clips.Select(clip => clip.SegmentId).Distinct().Count(), request.Clips.Sum(clip => clip.EndSeconds - clip.StartSeconds), final with { FilePath = output });
        }
        finally { TryDelete(temporary); }
    }

    private static void CheckOutput(MediaProbeResult result, int width, int height, int tracks, double duration, double tolerance)
    {
        if (result.FileSizeBytes <= 0 || result.Width != width || result.Height != height ||
            result.AudioTracks.Count != tracks || result.AudioTracks.Any(track => track.SampleRate != 48000 || track.Channels != 2) ||
            Math.Abs(result.DurationSeconds - duration) > tolerance ||
            result.LastVideoFrameSeconds + 0.1 < duration - tolerance)
            throw new InvalidDataException("The merged media has missing content or inconsistent video/audio parameters.");
    }

    private async Task RunAsync(IEnumerable<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var message = await error.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidDataException($"ffmpeg failed ({process.ExitCode}): {message.Trim()}");
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static void Validate(RouteMergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.JobId == Guid.Empty || request.RouteId == Guid.Empty || request.Crf is < 0 or > 51 ||
            !Path.IsPathFullyQualified(request.OutputPath) ||
            !Path.GetExtension(request.OutputPath).Equals(".mkv", StringComparison.OrdinalIgnoreCase) || request.Clips.Count == 0 ||
            request.Clips.Select((clip, index) => (clip.SegmentId, index)).GroupBy(item => item.SegmentId)
                .Any(group => group.Last().index - group.First().index + 1 != group.Count()) ||
            request.Clips.Where((clip, index) => clip.Sequence != index + 1 || clip.SegmentId == Guid.Empty ||
                !Path.IsPathFullyQualified(clip.FilePath) || !double.IsFinite(clip.StartSeconds) || !double.IsFinite(clip.EndSeconds) ||
                clip.StartSeconds < 0 || clip.EndSeconds <= clip.StartSeconds ||
                Path.GetFullPath(clip.FilePath).Equals(Path.GetFullPath(request.OutputPath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Any())
            throw new ArgumentException("The merge snapshot is invalid, incomplete, or overwrites source media.", nameof(request));
    }

    private static double FrameDuration(string rate)
    {
        var parts = rate.Split('/');
        if (parts.Length != 2 || !double.TryParse(parts[0], CultureInfo.InvariantCulture, out var numerator) ||
            !double.TryParse(parts[1], CultureInfo.InvariantCulture, out var denominator) ||
            !double.IsFinite(numerator) || !double.IsFinite(denominator) || numerator <= 0 || denominator <= 0 || numerator / denominator > 240)
            throw new InvalidDataException("The source video frame rate is invalid or unsupported.");
        return denominator / numerator;
    }

    private static string N(double value) => value.ToString("0.#########", CultureInfo.InvariantCulture);
    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
