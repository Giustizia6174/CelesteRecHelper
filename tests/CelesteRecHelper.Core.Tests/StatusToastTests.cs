using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Recording;

namespace CelesteRecHelper.Core.Tests;

public sealed class StatusToastTests
{
    private const long Hz = 1000;
    private static readonly Guid Route = Guid.NewGuid();

    private static ReplaySaveSnapshot Snap(int recorded = 0, int cut = 0, int failedCuts = 0, HandoffStatus? handoff = null,
        Guid? route = null) =>
        new(route ?? Route, RouteStatus.Recording, recorded, recorded, 0, false, true, null,
            CutSegments: cut, FailedCuts: failedCuts, Handoff: handoff);

    [Fact]
    public void NoticesExpireAfterTheirDurationAndErrorsStayLonger()
    {
        var queue = new StatusToastQueue(Hz, normalSeconds: 3, errorSeconds: 8);
        queue.Push(0, new ToastEvent("info", ToastLevel.Info));
        queue.Push(0, new ToastEvent("error", ToastLevel.Error));
        Assert.Equal(["info", "error"], queue.Visible(2_999).Select(v => v.Toast.Key));
        Assert.Equal(["error"], queue.Visible(3_000).Select(v => v.Toast.Key));
        Assert.Empty(queue.Visible(8_000));
    }

    [Fact]
    public void OnlyTheNewestThreeAreKeptInArrivalOrder()
    {
        var queue = new StatusToastQueue(Hz, maxVisible: 3);
        for (var i = 1; i <= 5; i++) queue.Push(i, new ToastEvent($"k{i}", ToastLevel.Info));
        Assert.Equal(["k3", "k4", "k5"], queue.Visible(10).Select(v => v.Toast.Key));
    }

    [Fact]
    public void RepeatingTheSameNoticeRefreshesItInsteadOfStacking()
    {
        var queue = new StatusToastQueue(Hz, normalSeconds: 3);
        queue.Push(0, new ToastEvent("same", ToastLevel.Info, "1"));
        queue.Push(100, new ToastEvent("other", ToastLevel.Info));
        queue.Push(2_000, new ToastEvent("same", ToastLevel.Info, "1"));
        Assert.Equal(["other", "same"], queue.Visible(2_500).Select(v => v.Toast.Key));
        Assert.Equal(["same"], queue.Visible(4_000).Select(v => v.Toast.Key));
        queue.Push(4_100, new ToastEvent("same", ToastLevel.Info, "2"));
        Assert.Equal(2, queue.Visible(4_200).Count);
    }

    [Fact]
    public void AlphaFadesOnlyDuringTheLastHalfSecond()
    {
        var queue = new StatusToastQueue(Hz, normalSeconds: 3, fadeSeconds: 0.5);
        queue.Push(0, new ToastEvent("fade", ToastLevel.Info));
        Assert.Equal(1f, queue.Visible(2_000).Single().Alpha);
        Assert.Equal(0.5f, queue.Visible(2_750).Single().Alpha, 3);
    }

    [Fact]
    public void ClearRemovesEverything()
    {
        var queue = new StatusToastQueue(Hz);
        queue.Push(0, new ToastEvent("a", ToastLevel.Error));
        queue.Clear();
        Assert.Empty(queue.Visible(1));
    }

    [Fact]
    public void FirstSnapshotOnlyEstablishesTheBaseline()
    {
        var tracker = new RecordingToastTracker();
        Assert.Empty(tracker.Observe(null));
        Assert.Empty(tracker.Observe(Snap(recorded: 3, cut: 2)));
        Assert.Empty(tracker.Observe(Snap(recorded: 3, cut: 2)));
    }

    [Fact]
    public void SegmentEndHandoffCutAndCutFailureEachProduceOneNotice()
    {
        var tracker = new RecordingToastTracker();
        tracker.Observe(Snap());
        var end = Assert.Single(tracker.Observe(Snap(recorded: 1)));
        Assert.Equal(("rechelper_toast_segment_end", ToastLevel.Success, "1"), (end.Key, end.Level, end.Args[0]));
        var saved = Assert.Single(tracker.Observe(Snap(recorded: 1, cut: 1)));
        Assert.Equal(("rechelper_toast_segment_saved", "1"), (saved.Key, saved.Args[0]));
        Assert.Equal("rechelper_toast_handoff",
            Assert.Single(tracker.Observe(Snap(recorded: 1, cut: 1, handoff: HandoffStatus.Starting))).Key);
        Assert.Empty(tracker.Observe(Snap(recorded: 1, cut: 1, handoff: HandoffStatus.Recording)));
        var failed = Assert.Single(tracker.Observe(Snap(recorded: 2, cut: 1, failedCuts: 1)), e => e.Level == ToastLevel.Error);
        Assert.Equal("rechelper_toast_cut_failed", failed.Key);
    }

    [Fact]
    public void ANewRouteResetsTheBaselineWithoutReplayingItsCounts()
    {
        var tracker = new RecordingToastTracker();
        tracker.Observe(Snap(recorded: 5));
        Assert.Empty(tracker.Observe(Snap(recorded: 2, route: Guid.NewGuid())));
    }

    [Theory]
    [InlineData(RecordingFailureStage.Start, "rechelper_toast_not_started")]
    [InlineData(RecordingFailureStage.Save, "rechelper_toast_error")]
    [InlineData(RecordingFailureStage.Buffer, "rechelper_toast_error")]
    [InlineData(RecordingFailureStage.Manifest, "rechelper_toast_error")]
    [InlineData(RecordingFailureStage.Stop, "rechelper_toast_stop_failed")]
    public void FailureStageSelectsThePrefix(RecordingFailureStage stage, string key) =>
        Assert.Equal(key, RecordingToasts.FailureKey(new RecordingFailure(RecordingFailureKind.Unknown, stage, "m", "d")));

    [Fact]
    public void UndoOutcomesMapToNoticesAndClosedRoutesStaySilent()
    {
        Assert.Equal("rechelper_toast_undo_done", RecordingToasts.UndoKey(UndoSegmentStatus.Undone));
        Assert.Equal("rechelper_toast_undo_no_life", RecordingToasts.UndoKey(UndoSegmentStatus.NoActiveLife));
        Assert.Null(RecordingToasts.UndoKey(UndoSegmentStatus.RouteClosed));
    }

    [Fact]
    public void MergeOutcomeNoticesIncludeTheFileOrShortenedError()
    {
        var job = new BackgroundJobStatus { JobId = Guid.NewGuid(), RouteId = Route, State = BackgroundJobState.Succeeded };
        var done = RecordingToasts.MergeFinished(job, "1A.mkv")!;
        Assert.Equal(("rechelper_toast_merge_done", "1A.mkv"), (done.Key, done.Args[0]));
        var failed = RecordingToasts.MergeFinished(job with { State = BackgroundJobState.Failed, Error = new string('x', 200) }, null)!;
        Assert.Equal(ToastLevel.Error, failed.Level);
        Assert.Equal(61, failed.Args[0].Length);
        Assert.Null(RecordingToasts.MergeFinished(job with { State = BackgroundJobState.Running }, null));
    }

    [Fact]
    public async Task EachDistinctFailureIsShownOnceEvenWhenReportedConcurrentlyUntilReset()
    {
        var filter = new FailureToastFilter();
        var timeout = new RecordingFailure(RecordingFailureKind.Timeout, RecordingFailureStage.Save, "rechelper_error_timeout", "a");
        var shown = await Task.WhenAll(Enumerable.Range(0, 64).Select(i =>
            Task.Run(() => filter.ShouldShow(timeout with { Detail = "report " + i }))));
        Assert.Equal(1, shown.Count(x => x));
        Assert.True(filter.ShouldShow(timeout with { Stage = RecordingFailureStage.Stop }));
        Assert.True(filter.ShouldShow(new RecordingFailure(RecordingFailureKind.ObsRejected, RecordingFailureStage.Save,
            "rechelper_error_obs_notrunning", "b", 501)));
        Assert.False(filter.ShouldShow(timeout));
        filter.Reset();
        Assert.True(filter.ShouldShow(timeout));
    }
}
