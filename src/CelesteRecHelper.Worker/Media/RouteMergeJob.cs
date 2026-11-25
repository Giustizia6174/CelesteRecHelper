using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Worker.Media;

public sealed class RouteMergeJob(string ffmpeg, string ffprobe)
{
    public static string GetLockPath(RouteMergeRequest request) => Path.Combine(
        Path.GetTempPath(), "CelesteRecHelper", "merge-locks", $"{request.JobId:N}.lock");

    public async Task<RouteMergeResult> RunAsync(string requestPath, CancellationToken ct = default)
    {
        requestPath = Path.GetFullPath(requestPath);
        var folder = Path.GetDirectoryName(requestPath)!;
        var resultPath = Path.Combine(folder, "result.json");
        var statusPath = Path.Combine(folder, "status.json");
        var request = AtomicJsonFile.Read<RouteMergeRequest>(requestPath);
        var lockPath = GetLockPath(request);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var process = Process.GetCurrentProcess();
        var status = new BackgroundJobStatus
        {
            JobId = request.JobId, RouteId = request.RouteId, Kind = "route-merge", State = BackgroundJobState.Running,
            RequestPath = requestPath, ResultPath = resultPath, TotalSegments = request.Clips.Select(clip => clip.SegmentId).Distinct().Count(),
            WorkerProcessId = process.Id, WorkerStartedAtUtc = process.StartTime.ToUniversalTime()
        };
        try
        {
            var result = await new RouteMerger(ffmpeg, ffprobe).MergeAsync(request, folder, (phase, completed, progress) =>
            {
                status = status with { Phase = phase, CompletedSegments = request.Clips.Take(completed).Select(clip => clip.SegmentId)
                    .Except(request.Clips.Skip(completed).Select(clip => clip.SegmentId)).Count(), Progress = progress, UpdatedAtUtc = DateTimeOffset.UtcNow };
                AtomicJsonFile.Write(statusPath, status);
            }, ct).ConfigureAwait(false);
            AtomicJsonFile.Write(resultPath, result);
            AtomicJsonFile.Write(statusPath, status with
            {
                State = BackgroundJobState.Succeeded, Phase = "succeeded", Progress = 1, Error = null, UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            return result;
        }
        catch (Exception e)
        {
            AtomicJsonFile.Write(statusPath, status with
            {
                State = BackgroundJobState.Failed, Error = e is OperationCanceledException ? "Merge interrupted; retry this job to continue." : e.Message,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            throw;
        }
        finally
        {
            ownership.Dispose();
            try { File.Delete(lockPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
