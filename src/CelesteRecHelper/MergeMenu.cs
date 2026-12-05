using System.Diagnostics;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;
using CelesteRecHelper.Core.Recording;
using Monocle;

namespace Celeste.Mod.CelesteRecHelper;

/// <summary>Jobs are launched independently so leaving the menu or game does not cancel encoding.</summary>
internal sealed class MergeMenu(ManifestStore store, string executable) : IDisposable
{
    private readonly Dictionary<Guid, Process> launched = [];
    private readonly HashSet<Guid> pendingAnnouncements = [];
    private long nextAnnouncementPoll;

    public void AddTo(TextMenu menu)
    {
        menu.Add(new TextMenu.SubHeader(Dialog.Clean("rechelper_merge_title")));
        var routes = new List<RouteManifest>();
        foreach (var id in store.EnumerateRouteIds())
        {
            try { routes.Add(store.Load(id)); }
            catch (Exception e) when (IsDataError(e)) { Logger.Log(LogLevel.Warn, "CelesteRecHelper", e.Message); }
        }
        routes = routes.OrderByDescending(route => route.CreatedAtUtc).ToList();
        if (routes.Count == 0)
        {
            menu.Add(new TextMenu.SubHeader(Dialog.Clean("rechelper_merge_empty")));
            return;
        }
        var selected = 0;
        var status = new TextMenu.SubHeader("");
        var detail = new TextMenu.SubHeader("");
        var start = new TextMenu.Button(Dialog.Clean("rechelper_merge_start"));
        var retry = new TextMenu.Button(Dialog.Clean("rechelper_merge_retry"));
        BackgroundJobStatus? latest = null;
        string? actionError = null;
        var select = new TextMenu.Slider(Dialog.Clean("rechelper_merge_route"), index =>
        {
            var route = routes[index];
            return $"{RouteNaming.DisplayName(route)} " + Dialog.Clean("rechelper_route_" + route.Status.ToString().ToLowerInvariant());
        }, 0, routes.Count - 1, 0);
        menu.Add(select);
        menu.Add(status);
        menu.Add(detail);
        menu.Add(start);
        menu.Add(retry);

        void Refresh()
        {
            try
            {
                var route = store.Load(routes[selected].RouteId);
                routes[selected] = route;
                var readiness = RouteMergeJobs.Check(route);
                latest = LatestJob(route.RouteId);
                var running = latest is not null && (LocallyRunning(latest.JobId) || RouteMergeJobs.IsRunning(latest));
                start.Disabled = running || readiness != MergeReadiness.Ready;
                retry.Disabled = latest is null || running || latest.State == BackgroundJobState.Succeeded;
                var duration = route.Segments.Sum(segment => (segment.EndTimestamp - segment.StartTimestamp) /
                    (double)route.ObsSessions.First(session => session.Id == segment.ObsSessionId).Clock.Frequency);
                status.Title = Dialog.Clean("rechelper_merge_route_info")
                    .Replace("((count))", route.Segments.Count.ToString())
                    .Replace("((duration))", duration.ToString("0.0"));
                if (actionError is not null) { detail.Title = actionError; return; }
                if (latest is null)
                {
                    detail.Title = Dialog.Clean("rechelper_merge_reason_" + readiness.ToString().ToLowerInvariant());
                    return;
                }
                if (latest.State == BackgroundJobState.Succeeded)
                {
                    var result = AtomicJsonFile.Read<RouteMergeResult>(store.GetJobResultPath(latest.JobId));
                    detail.Title = Dialog.Clean("rechelper_merge_done") + " " + Path.GetFileName(result.FilePath);
                }
                else if (running)
                    detail.Title = Dialog.Clean("rechelper_merge_phase_" + (latest.Phase ?? "pending")) +
                        $" {latest.Progress:P0} ({latest.CompletedSegments}/{latest.TotalSegments})";
                else
                    detail.Title = Dialog.Clean("rechelper_merge_failed") + " " +
                        ShortError(latest.Error ?? Dialog.Clean("rechelper_merge_interrupted"));
            }
            catch (Exception e) when (IsDataError(e))
            {
                start.Disabled = retry.Disabled = true;
                detail.Title = Dialog.Clean("rechelper_merge_failed") + " " + ShortError(e.Message);
            }
        }
        void Launch(BackgroundJobStatus job)
        {
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            info.ArgumentList.Add("merge-route");
            info.ArgumentList.Add(store.GetJobRequestPath(job.JobId));
            try
            {
                launched[job.JobId] = Process.Start(info) ?? throw new IOException("Could not start merge worker.");
                pendingAnnouncements.Add(job.JobId);
                Logger.Log(LogLevel.Info, "CelesteRecHelper", $"Merge job {job.JobId:N} started for route {job.RouteId:N}. Request: {job.RequestPath}");
            }
            catch (Exception e) when (IsDataError(e) || e is System.ComponentModel.Win32Exception)
            {
                store.SaveJobStatus(job with { State = BackgroundJobState.Failed, Error = e.Message, UpdatedAtUtc = DateTimeOffset.UtcNow });
                throw;
            }
        }
        select.Change(index => { selected = index; actionError = null; Refresh(); });
        start.Pressed(() =>
        {
            try
            {
                actionError = null;
                var route = store.Load(routes[selected].RouteId);
                var current = LatestJob(route.RouteId);
                if (current is not null && (LocallyRunning(current.JobId) || RouteMergeJobs.IsRunning(current))) return;
                Launch(new RouteMergeJobs(store).Create(route, CelesteRecHelperModule.Settings.MergeCrf));
            }
            catch (Exception e) { actionError = Dialog.Clean("rechelper_merge_failed") + " " + ShortError(e.Message); }
            Refresh();
        });
        retry.Pressed(() =>
        {
            try
            {
                actionError = null;
                var job = LatestJob(routes[selected].RouteId);
                if (job is not null && job.State != BackgroundJobState.Succeeded && !LocallyRunning(job.JobId) && !RouteMergeJobs.IsRunning(job))
                    Launch(job); // Reuse the fixed request, never replace it with a newer manifest.
            }
            catch (Exception e) { actionError = Dialog.Clean("rechelper_merge_failed") + " " + ShortError(e.Message); }
            Refresh();
        });
        ((Entity)menu).Add(new StatusPoller(Refresh));
        Refresh();
    }

    /// <summary>Called every frame by the game loop: announce each launched merge once when it finishes,
    /// even after the menu has closed. Reads at most two small status files per second.</summary>
    public void PollAnnouncements()
    {
        if (pendingAnnouncements.Count == 0) return;
        var now = Stopwatch.GetTimestamp();
        if (now < nextAnnouncementPoll) return;
        nextAnnouncementPoll = now + Stopwatch.Frequency / 2;
        foreach (var id in pendingAnnouncements.ToArray())
        {
            var path = Path.Combine(store.GetJobDirectory(id), "status.json");
            try { AnnounceFinished(AtomicJsonFile.Read<BackgroundJobStatus>(path)); }
            catch (Exception e) when (IsDataError(e)) { }
        }
    }

    private void AnnounceFinished(BackgroundJobStatus job)
    {
        if (job.State is not (BackgroundJobState.Succeeded or BackgroundJobState.Failed) ||
            !pendingAnnouncements.Remove(job.JobId)) return;
        string? name = null;
        if (job.State == BackgroundJobState.Succeeded && job.ResultPath is { } path)
        {
            try { name = Path.GetFileName(AtomicJsonFile.Read<RouteMergeResult>(path).FilePath); }
            catch (Exception e) when (IsDataError(e)) { }
        }
        if (RecordingToasts.MergeFinished(job, name) is { } toast)
            CelesteRecHelperModule.Toasts.Push(Stopwatch.GetTimestamp(), toast);
    }

    private BackgroundJobStatus? LatestJob(Guid routeId)
    {
        var jobs = new List<BackgroundJobStatus>();
        foreach (var path in store.EnumerateJobStatusPaths())
        {
            try
            {
                var job = AtomicJsonFile.Read<BackgroundJobStatus>(path);
                if (job.Kind == "route-merge" && job.RouteId == routeId) jobs.Add(job);
            }
            catch (Exception e) when (IsDataError(e)) { Logger.Log(LogLevel.Warn, "CelesteRecHelper", e.Message); }
        }
        return jobs.OrderByDescending(job => job.UpdatedAtUtc).FirstOrDefault();
    }

    private bool LocallyRunning(Guid id)
    {
        if (!launched.TryGetValue(id, out var process)) return false;
        if (!process.HasExited) return true;
        process.Dispose();
        launched.Remove(id);
        return false;
    }

    private static string ShortError(string value)
    {
        var line = value.ReplaceLineEndings(" ");
        return line.Length > 120 ? line[..120] + "…" : line;
    }
    private static bool IsDataError(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or
        JsonException or ArgumentException or InvalidOperationException or NotSupportedException;

    public void Dispose()
    {
        // Closing process handles does not terminate the independent workers.
        foreach (var process in launched.Values) process.Dispose();
        launched.Clear();
    }

    private sealed class StatusPoller(Action refresh) : Component(true, false)
    {
        private float remaining;
        public override void Update()
        {
            remaining -= Engine.RawDeltaTime;
            if (remaining > 0) return;
            remaining = 0.5f;
            refresh();
        }
    }
}
