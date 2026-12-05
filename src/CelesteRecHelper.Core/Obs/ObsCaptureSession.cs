using System.Diagnostics;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Core.Obs;

public sealed record ObsReplayRecovery(bool ReplayActive, bool RecordingActive, bool OwnershipVerified,
    bool SaveUncertain, SavedReplay? CompletedReplay = null);

public sealed record SavedReplay(string FilePath, long RequestedAtTimestamp, long EventAtTimestamp,
    DateTimeOffset RequestedAtUtc, DateTimeOffset EventAtUtc, long FileSizeBytes);

/// <summary>Owns only outputs it started. Serializes saves and directory changes off the game thread.</summary>
public sealed class ObsCaptureSession(ObsApi api, ManifestStore store)
{
    private readonly SemaphoreSlim operation = new(1);
    private bool owned;
    private Guid connectionId;
    private bool saveUncertain;
    private volatile bool ownershipInvalidated;
    private volatile bool stopping;
    private string? outputDirectory;
    private ReplayConfiguration? replayConfiguration;
    private PendingReplay? pendingReplay;
    public double ReplayCoverageSeconds { get; private set; }
    public bool SaveUncertain => saveUncertain;

    private sealed class PendingReplay
    {
        public required long Requested { get; init; }
        public required DateTimeOffset RequestedUtc { get; init; }
        public required TaskCompletionSource<ObsEvent> Completion { get; init; }
        public required Action<ObsEvent> OnEvent { get; init; }
    }

    private void ClearPendingReplay()
    {
        if (pendingReplay is { } pending) api.Client.EventReceived -= pending.OnEvent;
        pendingReplay = null;
    }
    public bool OwnsReplayBuffer => owned && !ownershipInvalidated && api.Client.ConnectionId == connectionId;

    private void OnOutputEvent(ObsEvent message)
    {
        if (!owned) return;
        if (message.Type is "CurrentProfileChanging" or "CurrentProfileChanged" ||
            !stopping && message.Type == "ReplayBufferStateChanged" &&
            message.Data.TryGetProperty("outputState", out var state) &&
            state.GetString() is "OBS_WEBSOCKET_OUTPUT_STOPPING" or "OBS_WEBSOCKET_OUTPUT_STOPPED")
            ownershipInvalidated = true;
    }
    public double? MeasuredBitsPerSecond { get; private set; }

    public async Task<string?> RestoreDirectoryAsync(string endpoint, CancellationToken ct = default)
    {
        var recovery = store.LoadObsRecovery();
        if (recovery is null) return null;
        if (!Uri.TryCreate(recovery.Endpoint, UriKind.Absolute, out var savedEndpoint) ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var requestedEndpoint) || savedEndpoint != requestedEndpoint)
            return "OBS endpoint differs from the directory recovery record; original directories were kept for manual recovery.";
        var profile = (await api.GetProfileListAsync(ct).ConfigureAwait(false)).GetProperty("currentProfileName").GetString();
        if (profile != recovery.ProfileName)
            return "OBS profile changed; directory restoration was skipped.";
        if ((await api.GetRecordStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
            return "OBS recording is active; directory restoration was deferred.";
        try
        {
            if ((await api.GetReplayBufferStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
                return "OBS replay buffer is active; directory restoration was deferred.";
        }
        catch (ObsRequestException e) when (e.Code is 504 or 604) { /* OBS reports disabled/unavailable replay outputs as 504 or 604. */ }
        await api.SetProfileParameterAsync("SimpleOutput", "FilePath", recovery.OriginalSimpleDirectory, ct).ConfigureAwait(false);
        await api.SetProfileParameterAsync("AdvOut", "RecFilePath", recovery.OriginalAdvancedDirectory, ct).ConfigureAwait(false);
        store.ClearObsRecovery();
        return null;
    }

    public async Task<ObsDiagnostics> StartAsync(string endpoint, string? customDirectory = null, CancellationToken ct = default,
        Func<string, CancellationToken, Task>? startReplayBuffer = null)
    {
        await operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owned) throw new InvalidOperationException("This session already owns a replay buffer.");
            var diagnostics = await new ObsInspector(api).InspectAsync(ct: ct).ConfigureAwait(false);
            if (diagnostics.RecordingActive || diagnostics.ReplayActive)
                throw new InvalidOperationException("OBS recording or replay buffer is already active. Stop it before starting the helper.");
            var restoration = await RestoreDirectoryAsync(endpoint, ct).ConfigureAwait(false);
            if (restoration is not null) throw new InvalidOperationException(restoration);
            diagnostics = await new ObsInspector(api).InspectAsync(ct: ct).ConfigureAwait(false);
            if (!diagnostics.ReplayAvailable || !diagnostics.Configuration.Enabled || !diagnostics.Configuration.OutputSupported)
                throw new InvalidOperationException("Enable a supported replay buffer configuration in OBS first.");
            if (!string.IsNullOrWhiteSpace(customDirectory))
            {
                var version = await api.GetVersionAsync(ct).ConfigureAwait(false);
                if (!version.GetProperty("availableRequests").EnumerateArray().Any(r => r.GetString() == "SetRecordDirectory"))
                    throw new NotSupportedException("Custom directories require obs-websocket 5.3.0 or later.");
                var path = Path.GetFullPath(customDirectory);
                Directory.CreateDirectory(path);
                var simple = await api.GetProfileParameterAsync("SimpleOutput", "FilePath", ct).ConfigureAwait(false);
                var advanced = await api.GetProfileParameterAsync("AdvOut", "RecFilePath", ct).ConfigureAwait(false);
                if (simple is null || advanced is null)
                    throw new InvalidDataException("Could not back up both OBS recording directories.");
                store.SaveObsRecovery(new ObsDirectoryRecoveryRecord
                {
                    Endpoint = new Uri(endpoint).AbsoluteUri, ProfileName = diagnostics.ProfileName, OriginalSimpleDirectory = simple,
                    OriginalAdvancedDirectory = advanced, TemporaryDirectory = path
                });
                await api.SetRecordDirectoryAsync(path, ct).ConfigureAwait(false);
                outputDirectory = path;
            }
            else outputDirectory = Path.GetFullPath(diagnostics.RecordDirectory);
            var startingConnection = api.Client.ConnectionId;
            if (startReplayBuffer is not null)
                await startReplayBuffer(diagnostics.ProfileName, ct).ConfigureAwait(false);
            else
                await api.StartReplayBufferAsync(ct).ConfigureAwait(false);
            if (api.Client.ConnectionId != startingConnection)
                throw new ObsTransportException("OBS reconnected during replay startup; verify output ownership before continuing.");
            owned = true;
            ownershipInvalidated = false;
            connectionId = startingConnection;
            api.Client.EventReceived -= OnOutputEvent;
            api.Client.EventReceived += OnOutputEvent;
            saveUncertain = false;
            ClearPendingReplay();
            var started = await new ObsInspector(api).InspectAsync(ct: ct).ConfigureAwait(false);
            replayConfiguration = started.Configuration;
            ReplayCoverageSeconds = started.Capacity.Seconds;
            return started;
        }
        finally { operation.Release(); }
    }

    public Task<SavedReplay> SaveAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        SaveCoreAsync(null, null, timeout, ct);

    /// <summary>The callback must persist the exact request and file snapshot before any save RPC is sent.</summary>
    public Task<SavedReplay> SaveAsync(Guid obsSessionId, Func<ReplaySaveRequest, CancellationToken, Task> beforeSend,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(beforeSend);
        if (obsSessionId == Guid.Empty) throw new ArgumentException("An OBS session ID is required.", nameof(obsSessionId));
        return SaveCoreAsync(obsSessionId, beforeSend, timeout, ct);
    }

    private async Task<SavedReplay> SaveCoreAsync(Guid? obsSessionId,
        Func<ReplaySaveRequest, CancellationToken, Task>? beforeSend, TimeSpan? timeout, CancellationToken ct)
    {
        await operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!owned || outputDirectory is null)
                throw new InvalidOperationException("Start a fresh owned replay session before saving.");
            if (ownershipInvalidated || api.Client.ConnectionId != connectionId)
                throw new ObsTransportException("OBS output ownership changed; start a fresh replay session after checking its output state.");
            if (saveUncertain)
                throw new InvalidOperationException("Resolve the original replay save before sending another request.");
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var existing = ReplayOutputFiles.EnumerateTopLevel(outputDirectory).ToHashSet(comparer);
            var completion = new TaskCompletionSource<ObsEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = Stopwatch.GetTimestamp();
            var utc = DateTimeOffset.UtcNow;
            var sendingConnection = connectionId;
            void OnEvent(ObsEvent message)
            {
                // Keep this sole request observer after timeout, but never adopt events after reconnect.
                if (ownershipInvalidated || api.Client.ConnectionId != sendingConnection) return;
                if (message.Type != "ReplayBufferSaved" || message.Timestamp < requested) return;
                var value = message.Data.GetProperty("savedReplayPath").GetString();
                if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)) return;
                var path = Path.GetFullPath(value);
                var root = Path.TrimEndingDirectorySeparator(outputDirectory) + Path.DirectorySeparatorChar;
                if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) || existing.Contains(path)) return;
                completion.TrySetResult(message);
            }
            void OnState(ObsConnectionState state)
            {
                if (state != ObsConnectionState.Connected)
                    completion.TrySetException(new ObsTransportException("OBS disconnected while a replay save was in flight."));
            }
            ClearPendingReplay();
            pendingReplay = new PendingReplay
            {
                Requested = requested, RequestedUtc = utc, Completion = completion, OnEvent = OnEvent
            };
            api.Client.EventReceived += OnEvent;
            api.Client.StateChanged += OnState;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var duration = timeout ?? TimeSpan.FromSeconds(10);
            deadline.CancelAfter(duration);
            var dispatched = false;
            var settled = false;
            try
            {
                if (beforeSend is not null)
                    await beforeSend(new ReplaySaveRequest
                    {
                        ObsSessionId = obsSessionId!.Value, ExpectedDirectory = outputDirectory,
                        RequestedAtTimestamp = requested, RequestedAtUtc = utc, DeadlineUtc = utc + duration,
                        ExistingFiles = existing.ToList()
                    }, deadline.Token).ConfigureAwait(false);
                // Persistence may take time; refuse a late or reconnected dispatch.
                deadline.Token.ThrowIfCancellationRequested();
                if (api.Client.ConnectionId != connectionId)
                    throw new ObsTransportException("OBS reconnected before the replay request was dispatched.");
                dispatched = true;
                await api.SaveReplayBufferAsync(deadline.Token).ConfigureAwait(false);
                var message = await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                var path = Path.GetFullPath(message.Data.GetProperty("savedReplayPath").GetString()!);
                while (!File.Exists(path) || new FileInfo(path).Length == 0)
                    await Task.Delay(50, deadline.Token).ConfigureAwait(false);
                settled = true;
                return new SavedReplay(path, requested, message.Timestamp, utc, message.ReceivedAtUtc, new FileInfo(path).Length);
            }
            catch (ObsRequestException) { settled = true; throw; } // A negative RPC response is definite: no save was accepted.
            catch { saveUncertain = dispatched; throw; }
            finally
            {
                if (settled || !dispatched) ClearPendingReplay();
                api.Client.StateChanged -= OnState;
            }
        }
        finally { operation.Release(); }
    }

    /// <summary>Queries only. The original event observer is the completion evidence; last-path queries
    /// cannot correlate a save and must never authorize a retry or claim an output after reconnect.</summary>
    public async Task<ObsReplayRecovery> InspectRecoveryAsync(CancellationToken ct = default)
    {
        await operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recordingActive = (await api.GetRecordStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean();
            var replayActive = (await api.GetReplayBufferStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean();
            var verified = OwnsReplayBuffer && api.Client.State == ObsConnectionState.Connected && api.Client.ConnectionId == connectionId;
            SavedReplay? replay = null;
            if (pendingReplay is { } pending && pending.Completion.Task.IsCompletedSuccessfully)
            {
                var message = pending.Completion.Task.Result;
                var path = Path.GetFullPath(message.Data.GetProperty("savedReplayPath").GetString()!);
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    replay = new SavedReplay(path, pending.Requested, message.Timestamp, pending.RequestedUtc,
                        message.ReceivedAtUtc, new FileInfo(path).Length);
                    ClearPendingReplay();
                    saveUncertain = false;
                }
            }
            if (!replayActive) owned = false;
            return new ObsReplayRecovery(replayActive, recordingActive, verified, saveUncertain, replay);
        }
        finally { operation.Release(); }
    }

    public void ObserveProbe(SavedReplay replay, double durationSeconds)
    {
        if (durationSeconds <= 0 || !double.IsFinite(durationSeconds)) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        ObserveBitrate(replay.FileSizeBytes * 8.0 / durationSeconds);
    }

    public void ObserveBitrate(double bitsPerSecond)
    {
        if (!double.IsFinite(bitsPerSecond) || bitsPerSecond <= 0)
            throw new ArgumentOutOfRangeException(nameof(bitsPerSecond));
        MeasuredBitsPerSecond = Math.Max(MeasuredBitsPerSecond ?? 0, bitsPerSecond);
        if (replayConfiguration is { } configuration)
            ReplayCoverageSeconds = ReplayCapacityEstimator.Estimate(configuration, MeasuredBitsPerSecond).Seconds;
    }

    public async Task StopAsync(string endpoint, CancellationToken ct = default)
    {
        await operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owned)
            {
                var active = (await api.GetReplayBufferStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean();
                if (active && !OwnsReplayBuffer)
                    throw new ObsTransportException("OBS reconnected; replay ownership needs manual verification before stopping outputs.");
                if (active)
                {
                    stopping = true;
                    try { await api.StopReplayBufferAsync(ct).ConfigureAwait(false); }
                    catch { stopping = false; throw; }
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                while ((await api.GetReplayBufferStatusAsync(deadline.Token).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                owned = false;
                stopping = false;
                api.Client.EventReceived -= OnOutputEvent;
            }
            var warning = await RestoreDirectoryAsync(endpoint, ct).ConfigureAwait(false);
            if (warning is not null) throw new InvalidOperationException(warning);
        }
        finally { stopping = false; operation.Release(); }
    }
}
