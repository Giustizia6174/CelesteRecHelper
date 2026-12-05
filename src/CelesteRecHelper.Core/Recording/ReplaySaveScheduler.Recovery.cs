using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Recording;

public sealed partial class ReplaySaveScheduler
{
    /// <summary>Manual recovery; never resends an ambiguous save or adopts an output after ownership loss.</summary>
    public Task<ReplayRecoveryResult> RecoverAsync(CancellationToken ct = default)
    {
        lock (submission)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            return RecoverCoreAsync(ct);
        }
    }

    private async Task<ReplayRecoveryResult> RecoverCoreAsync(CancellationToken ct)
    {
        var acquired = await Submit(() =>
        {
            ThrowIfStorageFailed();
            if (busy) return false;
            busy = true;
            return true;
        }).ConfigureAwait(false);
        if (!acquired) return new(ReplayRecoveryStatus.Busy, "An OBS operation is still in flight; wait for its result.");
        ObsReplayRecovery? actual = null;
        Exception? error = null;
        try { actual = await capture.InspectRecoveryAsync(ct).ConfigureAwait(false); }
        catch (Exception e) { error = e; }
        if (error is not null)
            return await Submit(() =>
            {
                busy = false;
                return new ReplayRecoveryResult(ReplayRecoveryStatus.Failed, error.Message,
                    RecordingFailureClassifier.Classify(error, RecordingFailureStage.Buffer));
            }).ConfigureAwait(false);

        var mustStop = await Submit(() => machine.Route.Status != RouteStatus.Recording &&
            actual!.ReplayActive && actual.OwnershipVerified).ConfigureAwait(false);
        Exception? stopError = null;
        if (mustStop)
        {
            try { await capture.StopAsync(endpoint, ct).ConfigureAwait(false); }
            catch (Exception e) { stopError = e; }
        }
        return await Submit(() =>
        {
            busy = false;
            var recovered = false;
            if (actual!.CompletedReplay is { } replay)
            {
                var candidates = machine.Route.SaveRequests.Where(r => r.ObsSessionId == session.Id &&
                    r.RequestedAtTimestamp == replay.RequestedAtTimestamp &&
                    r.Status is SaveRequestStatus.Pending or SaveRequestStatus.Failed).ToArray();
                if (candidates.Length != 1)
                    return new ReplayRecoveryResult(ReplayRecoveryStatus.Failed,
                        "The observed original save cannot be uniquely associated; source files were retained.");
                var request = candidates[0];
                machine.OnSaveRecovered(request.Id, replay);
                recovered = true;
                var handoff = machine.Route.Handoffs.SingleOrDefault(h => h.SaveRequestId == request.Id);
                if (handoff is not null)
                {
                    handoff.ReplayMediaId = machine.Route.Media.Single(m => m.SaveRequestId == request.Id).Id;
                    handoff.FailureReason = null;
                    if (handoff.Recording is { } recordingResult) machine.CompleteHandoff(handoff, recordingResult);
                    else if (!handoff.StopAttempted) handoff.Status = HandoffStatus.Recording;
                }
                Persist(); // The old request clock and its timeout history are durable before cuts/deletion.
                TryQueueRecoveredCut(request.Id);
            }
            if (stopError is not null)
            {
                stopFailure = stopError;
                machine.Route.LastStopFailure = RecordingFailureClassifier.Classify(stopError, RecordingFailureStage.Stop);
                Persist();
                return new ReplayRecoveryResult(ReplayRecoveryStatus.Failed, stopError.Message, machine.Route.LastStopFailure);
            }
            if (machine.Route.Status != RouteStatus.Recording)
            {
                if (!actual.ReplayActive || mustStop)
                {
                    stopFailure = null;
                    machine.Route.LastStopFailure = null;
                    session.ReplayBufferWasActive = false;
                    session.EndedAtUtc ??= DateTimeOffset.UtcNow;
                    Persist();
                }
                if (actual.ReplayActive && !actual.OwnershipVerified)
                    return new ReplayRecoveryResult(ReplayRecoveryStatus.OwnershipUncertain,
                        "An OBS output is active without continuous helper ownership; check it manually. No output was controlled.");
                if (actual.SaveUncertain)
                    return new ReplayRecoveryResult(ReplayRecoveryStatus.WaitingForSave,
                        "The route ended; the original save is still ambiguous. Files and request history were retained.");
                if (machine.Route.CaptureSegments.Any(s => machine.HasCaptureConsumer(s.Id) && s.Status == SegmentStatus.SaveFailed))
                    return new ReplayRecoveryResult(ReplayRecoveryStatus.BufferExpired,
                        "The route's replay buffer has stopped. Failed intervals can no longer be recaptured; existing files were retained.");
                outputFailure = null;
                machine.Route.LastFailure = null;
                Persist();
                return new ReplayRecoveryResult(recovered ? ReplayRecoveryStatus.Recovered : ReplayRecoveryStatus.Stopped,
                    recovered ? "The original late save was recovered; the route remains closed." : "Actual OBS output state has been checked; the owned replay output is stopped.");
            }
            if (!actual.ReplayActive)
                return new ReplayRecoveryResult(ReplayRecoveryStatus.OutputInactive,
                    "Replay buffer is inactive. Failed intervals are no longer recoverable; start a new route after checking OBS.");
            if (!actual.OwnershipVerified)
                return new ReplayRecoveryResult(ReplayRecoveryStatus.OwnershipUncertain,
                    "Replay ownership was invalidated by reconnect, profile change or output restart. No existing output was adopted.");
            if (actual.SaveUncertain)
                return new ReplayRecoveryResult(ReplayRecoveryStatus.WaitingForSave,
                    "The original save has not produced a correlated completion event. Automatic saving remains paused.");

            if (actual.RecordingActive && stopFailure is not null)
                return new ReplayRecoveryResult(ReplayRecoveryStatus.OwnershipUncertain,
                    "Ordinary recording is still active after failed cleanup. Its guard must retain ownership before any further control.", machine.Route.LastStopFailure);
            if (!actual.RecordingActive && stopFailure is not null)
            {
                stopFailure = null;
                machine.Route.LastStopFailure = null;
            }
            // A failed handoff without a finalized recording may use a full replay fallback only while
            // its entire interval remains cached. Unknown recording files are deliberately left untouched.
            var fallback = machine.Route.CaptureSegments.Where(s => machine.HasCaptureConsumer(s.Id) &&
                s.Status == SegmentStatus.SaveFailed && s.HandoffId is { } hid &&
                machine.Route.Handoffs.Any(h => h.Id == hid && h.Status == HandoffStatus.Failed && h.Recording is null)).ToArray();
            if (fallback.Length > 0 && actual.RecordingActive)
                return new ReplayRecoveryResult(ReplayRecoveryStatus.OwnershipUncertain,
                    "An unfinished ordinary recording is active; no replacement output was adopted.");
            var pending = machine.Route.CaptureSegments.Where(s => machine.HasCaptureConsumer(s.Id) &&
                s.Status == SegmentStatus.SaveFailed && s.HandoffId is null).Concat(fallback).ToArray();
            var handoffs = machine.Route.Handoffs.Where(h => h.Status == HandoffStatus.Failed &&
                h.SegmentId is { } id && machine.HasCaptureConsumer(id) && h.Recording is not null &&
                h.ReplayMediaId is null).ToArray();
            var unconfirmed = machine.Route.CurrentLife is { } life && machine.Route.Handoffs.Any(h =>
                h.LifeId == life.Id && h.Status == HandoffStatus.Failed)
                ? new[] { machine.PendingCaptureStartTimestamp } : Array.Empty<long>();
            var starts = pending.Select(s => s.StartTimestamp).Concat(handoffs.Select(h => h.StartTimestamp))
                .Concat(unconfirmed).ToArray();
            var seconds = capture.ReplayCoverageSeconds;
            if (starts.Length > 0 && (seconds <= 0 ||
                (Stopwatch.GetTimestamp() - starts.Min()) / (double)session.Clock.Frequency >= seconds))
            {
                var detail = "The earliest failed interval is outside the conservative replay coverage; its boundaries and any existing media were retained.";
                outputFailure = new ReplayCoverageExpiredException(detail);
                outputFailureStage = RecordingFailureStage.Save;
                machine.Route.LastFailure = RecordingFailureClassifier.Classify(outputFailure, outputFailureStage);
                Persist();
                return new ReplayRecoveryResult(ReplayRecoveryStatus.BufferExpired, detail, machine.Route.LastFailure);
            }
            foreach (var segment in fallback)
            {
                var handoff = machine.Route.Handoffs.Single(h => h.Id == segment.HandoffId);
                handoff.SegmentId = null;
                segment.HandoffId = null;
            }
            foreach (var segment in pending) machine.PrepareSaveRetry(segment.Id);
            foreach (var handoff in handoffs)
            {
                handoff.SaveRequestId = null; // Old rejected request remains in SaveRequests as history.
                handoff.FailureReason = null;
                handoff.Status = HandoffStatus.AwaitingReplay;
            }
            outputFailure = null;
            machine.Route.LastFailure = null;
            Persist(); // Retry bindings are durable before Pump can send any new RPC.
            return new ReplayRecoveryResult(recovered ? ReplayRecoveryStatus.Recovered : ReplayRecoveryStatus.Resumed,
                recovered ? "The original save was recovered; automatic saving resumed." :
                pending.Length + handoffs.Length > 0 ? "Failed intervals were requeued with their original logical boundaries." : "Automatic saving resumed after checking actual output state.");
        }).ConfigureAwait(false);
    }
    private void TryQueueRecoveredCut(Guid requestId)
    {
        if (cut is null || machine.Route.Handoffs.Any(h => h.SaveRequestId == requestId && h.Status != HandoffStatus.Captured) ||
            !machine.Route.CaptureSegments.Any(s => s.SaveRequestId == requestId && s.Status == SegmentStatus.Saved &&
                s.SliceStatus != SegmentSliceStatus.Succeeded)) return;
        try { QueueCut(machine.CreateCutRequest(requestId)); }
        catch (Exception e)
        {
            machine.OnCutFailed(requestId, e.Message);
            Persist(); // Cutting failure never relabels a successfully recovered replay as a failed save.
        }
    }

}

public sealed class ReplayCoverageExpiredException(string message) : Exception(message);
