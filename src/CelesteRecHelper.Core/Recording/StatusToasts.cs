using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Recording;

public enum ToastLevel { Info, Success, Warning, Error }

/// <summary>A short on-screen notice. Keys are dialog IDs resolved by the game; arguments fill ((0)), ((1)) ...</summary>
public sealed record ToastEvent(string Key, ToastLevel Level, params string[] Args)
{
    public bool SameAs(ToastEvent other) => Key == other.Key && Args.SequenceEqual(other.Args);
}

public sealed record VisibleToast(ToastEvent Toast, float Alpha);

/// <summary>Thread-safe queue of transient notices. Producers may run on any thread; the renderer polls it.</summary>
public sealed class StatusToastQueue
{
    private readonly object gate = new();
    private readonly List<(ToastEvent Toast, long Expires)> items = [];
    private readonly long frequency;
    private readonly int maxVisible;
    private readonly long normalTicks;
    private readonly long errorTicks;
    private readonly long fadeTicks;

    public StatusToastQueue(long clockFrequency, int maxVisible = 3, double normalSeconds = 3, double errorSeconds = 8,
        double fadeSeconds = 0.5)
    {
        if (clockFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(clockFrequency));
        if (maxVisible <= 0) throw new ArgumentOutOfRangeException(nameof(maxVisible));
        frequency = clockFrequency;
        this.maxVisible = maxVisible;
        normalTicks = Ticks(normalSeconds);
        errorTicks = Ticks(errorSeconds);
        fadeTicks = Math.Max(1, Ticks(fadeSeconds));
    }

    public void Push(long now, ToastEvent toast)
    {
        ArgumentNullException.ThrowIfNull(toast);
        var duration = toast.Level is ToastLevel.Error or ToastLevel.Warning ? errorTicks : normalTicks;
        lock (gate)
        {
            // A repeated notice refreshes its time and moves to the newest line instead of stacking duplicates.
            items.RemoveAll(item => item.Toast.SameAs(toast));
            items.Add((toast, now + duration));
            Trim(now);
        }
    }

    public IReadOnlyList<VisibleToast> Visible(long now)
    {
        lock (gate)
        {
            Trim(now);
            return items.Select(item => new VisibleToast(item.Toast,
                (float)Math.Clamp((item.Expires - now) / (double)fadeTicks, 0, 1))).ToList();
        }
    }

    public void Clear()
    {
        lock (gate) items.Clear();
    }

    private void Trim(long now)
    {
        items.RemoveAll(item => item.Expires <= now);
        if (items.Count > maxVisible) items.RemoveRange(0, items.Count - maxVisible);
    }

    private long Ticks(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) throw new ArgumentOutOfRangeException(nameof(seconds));
        return (long)Math.Ceiling(seconds * frequency);
    }
}

/// <summary>Turns successive scheduler snapshots into notices. The first snapshot only sets the baseline.</summary>
public sealed class RecordingToastTracker
{
    private ReplaySaveSnapshot? previous;

    public IReadOnlyList<ToastEvent> Observe(ReplaySaveSnapshot? snapshot)
    {
        if (snapshot is null) return [];
        var before = previous;
        previous = snapshot;
        if (before is null || before.RouteId != snapshot.RouteId) return [];
        var events = new List<ToastEvent>();
        if (snapshot.RecordedSegments > before.RecordedSegments)
            events.Add(new ToastEvent("rechelper_toast_segment_end", ToastLevel.Success, snapshot.RecordedSegments.ToString()));
        if (before.Handoff is null && snapshot.Handoff is not null)
            events.Add(new ToastEvent("rechelper_toast_handoff", ToastLevel.Info));
        if (snapshot.CutSegments > before.CutSegments)
            events.Add(new ToastEvent("rechelper_toast_segment_saved", ToastLevel.Info, snapshot.CutSegments.ToString()));
        if (snapshot.FailedCuts > before.FailedCuts)
            events.Add(new ToastEvent("rechelper_toast_cut_failed", ToastLevel.Error, snapshot.FailedCuts.ToString()));
        return events;
    }
}

public static class RecordingToasts
{
    /// <summary>Dialog key for the failure prefix; the reason text is appended by the caller.</summary>
    public static string FailureKey(RecordingFailure failure) => failure.Stage switch
    {
        RecordingFailureStage.Start => "rechelper_toast_not_started",
        RecordingFailureStage.Stop => "rechelper_toast_stop_failed",
        _ => "rechelper_toast_error"
    };

    public static string? UndoKey(UndoSegmentStatus status) => status switch
    {
        UndoSegmentStatus.Undone => "rechelper_toast_undo_done",
        UndoSegmentStatus.NoEndPoint => "rechelper_toast_undo_empty",
        UndoSegmentStatus.NoActiveLife => "rechelper_toast_undo_no_life",
        UndoSegmentStatus.HandoffInProgress => "rechelper_toast_undo_handoff",
        UndoSegmentStatus.GameplayUnavailable => "rechelper_toast_undo_unavailable",
        _ => null
    };

    public static ToastEvent? MergeFinished(BackgroundJobStatus job, string? outputName) => job.State switch
    {
        BackgroundJobState.Succeeded => new ToastEvent("rechelper_toast_merge_done", ToastLevel.Success, outputName ?? ""),
        BackgroundJobState.Failed => new ToastEvent("rechelper_toast_merge_failed", ToastLevel.Error, Short(job.Error)),
        _ => null
    };

    public static string Short(string? value, int max = 60)
    {
        var line = (value ?? "").ReplaceLineEndings(" ").Trim();
        return line.Length > max ? line[..max] + "…" : line;
    }
}

/// <summary>Shows each distinct failure once per route until recovery. Safe across threads: the same failure
/// can be reported by the snapshot poll and by a failed task at the same time.</summary>
public sealed class FailureToastFilter
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> shown = new();

    public bool ShouldShow(RecordingFailure failure) =>
        shown.TryAdd($"{failure.Stage}|{failure.Kind}|{failure.MessageKey}|{failure.ObsCode}", 0);

    public void Reset() => shown.Clear();
}
