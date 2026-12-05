using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Recording;

public sealed partial class ReplaySaveScheduler
{
    private readonly IObsRecordingSession? recording;
    private double? handoffSeconds;
    private readonly ReplayConfiguration? replayConfiguration;
    private double measuredBitsPerSecond;
    private CancellationTokenSource? overlapCancellation;

    /// <summary>Called periodically by the game; it queues decisions, never OBS work, on the caller's thread.</summary>
    public Task TickAsync(long timestamp)
    {
        lock (submission)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            return Submit(() =>
            {
                ThrowIfStorageFailed();
                if (handoffSeconds is { } threshold && outputFailure is null &&
                    machine.TryBeginHandoff(timestamp, threshold) is { } handoff)
                {
                    handoff.ExistingRecordingFiles = ReplayOutputFiles.EnumerateTopLevel(session.OutputDirectory).ToList();
                    Persist(); // Publish start intent and file snapshot before StartRecord.
                }
                return true;
            });
        }
    }

    private bool PumpHandoff()
    {
        if (recording is null || machine.ActiveHandoff is not { } handoff) return false;
        if (handoff.DiscardRequested || handoff.FailureReason is not null)
        {
            if (!handoff.StopAttempted) StartHandoffStop(handoff);
            return busy;
        }
        switch (handoff.Status)
        {
            case HandoffStatus.Starting:
                if (outputFailure is not null) return false;
                busy = true;
                _ = Task.Run(() => StartHandoffAsync(handoff));
                return true;
            case HandoffStatus.AwaitingReplay:
                if (outputFailure is not null) return false;
                busy = true;
                _ = Task.Run(() => SaveHandoffAsync(handoff));
                return true;
            case HandoffStatus.Recording when handoff.EndTimestamp is not null:
                StartHandoffStop(handoff);
                return true;
            default: return false;
        }
    }

    private async Task StartHandoffAsync(LongSegmentHandoff handoff)
    {
        Exception? failure = null;
        try
        {
            var started = await recording!.StartAsync().ConfigureAwait(false);
            var wait = await Submit(() =>
            {
                ThrowIfStorageFailed();
                handoff.RecordingStarted = started;
                handoff.Status = HandoffStatus.Overlapping;
                session.RecordingWasActive = true;
                overlapCancellation = new CancellationTokenSource();
                Persist(); // The observed output-running event defines the overlap clock.
                if (handoff.DiscardRequested) overlapCancellation.Cancel();
                return overlapCancellation.Token;
            }).ConfigureAwait(false);
            try { await Task.Delay(TimeSpan.FromSeconds(ObsHandoffTest.DefaultOverlapSeconds), wait).ConfigureAwait(false); }
            catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
        }
        catch (Exception e) { failure = e; }
        await FinishHandoffOperationAsync(handoff, failure, () =>
        {
            overlapCancellation?.Dispose();
            overlapCancellation = null;
            handoff.Status = HandoffStatus.AwaitingReplay;
        }, RecordingFailureStage.Start).ConfigureAwait(false);
    }

    private async Task SaveHandoffAsync(LongSegmentHandoff handoff)
    {
        SavedReplay? replay = null;
        Exception? failure = null;
        try
        {
            replay = await capture.SaveAsync(session.Id, (request, ct) => Submit(() =>
            {
                ThrowIfStorageFailed();
                ct.ThrowIfCancellationRequested();
                machine.BeginHandoffSave(handoff, request);
                Persist(); // Internal handoff saves share capture's request clock and single RPC queue.
                return true;
            }), saveTimeout).ConfigureAwait(false);
        }
        catch (Exception e) { failure = e; }
        await FinishHandoffOperationAsync(handoff, failure, () =>
        {
            machine.OnSaveSucceeded(handoff.SaveRequestId!.Value, replay!);
            handoff.ReplayMediaId = machine.Route.Media.Single(m => m.SaveRequestId == handoff.SaveRequestId).Id;
            if (handoff.Recording is { } completed) machine.CompleteHandoff(handoff, completed);
            else handoff.Status = HandoffStatus.Recording;
        }).ConfigureAwait(false);
    }

    private void StartHandoffStop(LongSegmentHandoff handoff)
    {
        handoff.StopAttempted = true;
        handoff.Status = HandoffStatus.Stopping;
        try { Persist(); }
        catch { return; } // The scheduler reports the storage failure and issues no unrecorded command.
        busy = true;
        _ = Task.Run(() => StopHandoffAsync(handoff));
    }

    private async Task StopHandoffAsync(LongSegmentHandoff handoff)
    {
        SavedRecording? result = null;
        Exception? failure = null;
        try { result = await recording!.StopAsync().ConfigureAwait(false); }
        catch (Exception e) { failure = e; }
        await FinishHandoffOperationAsync(handoff, failure, () =>
        {
            session.RecordingWasActive = false;
            machine.CompleteHandoff(handoff, result);
        }, RecordingFailureStage.Stop).ConfigureAwait(false);
    }

    private async Task FinishHandoffOperationAsync(LongSegmentHandoff handoff, Exception? failure, Action apply,
        RecordingFailureStage stage = RecordingFailureStage.Save)
    {
        try
        {
            await Submit(() =>
            {
                busy = false;
                if (storageFailure is not null) return false;
                if (failure is null)
                {
                    try { apply(); }
                    catch (Exception e) { failure = e; }
                }
                if (failure is not null)
                {
                    if (stage == RecordingFailureStage.Stop)
                    {
                        stopFailure = failure;
                        machine.Route.LastStopFailure = RecordingFailureClassifier.Classify(failure, stage);
                    }
                    else
                    {
                        outputFailure ??= failure;
                        outputFailureStage = stage;
                    }
                    handoff.FailureReason = failure.Message;
                    handoff.Status = handoff.StopAttempted || !recording!.OwnsRecording
                        ? HandoffStatus.Failed : HandoffStatus.Recording;
                    if (stage != RecordingFailureStage.Stop)
                        machine.Route.LastFailure = RecordingFailureClassifier.Classify(failure, stage);
                    if (handoff.SaveRequestId is { } id) machine.OnSaveFailed(id, failure.Message);
                    FailUnassignedSegments(failure.Message);
                }
                Persist();
                if (handoff.Status == HandoffStatus.Discarded) DeleteDiscardedHandoffMedia(handoff);
                if (handoff.Status == HandoffStatus.Captured && cut is not null)
                {
                    try { QueueCut(machine.CreateCutRequest(handoff.SaveRequestId!.Value)); }
                    catch (Exception e)
                    {
                        machine.OnCutFailed(handoff.SaveRequestId!.Value, e.Message);
                        Persist();
                    }
                }
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception) when (storageFailure is not null) { /* Keep pending intent for startup recovery. */ }
    }

    private void DeleteDiscardedHandoffMedia(LongSegmentHandoff handoff)
    {
        // CompleteHandoff and the Discarded state were persisted before deletion. Confirmed sources stay intact.
        foreach (var id in new[] { handoff.ReplayMediaId, handoff.RecordingMediaId }.OfType<Guid>())
        {
            var source = machine.Route.Media.SingleOrDefault(m => m.Id == id);
            if (source is null || MediaReferences.IsPathReferenced(machine.Route, source.FilePath)) continue;
            try { File.Delete(source.FilePath); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            machine.RemoveMedia(id);
            if (handoff.ReplayMediaId == id) handoff.ReplayMediaId = null;
            if (handoff.RecordingMediaId == id) handoff.RecordingMediaId = null;
            Persist();
        }
    }
}
