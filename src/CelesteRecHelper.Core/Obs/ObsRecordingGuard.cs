using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Core.Obs;

public sealed record ObsRecordingGuardResult(SavedRecording? Recording, string? Warning = null);

/// <summary>Independent owner of one ordinary recording. A replacement output is never adopted.</summary>
public sealed class ObsRecordingGuard(ObsApi api, ManifestStore store)
{
    public async Task<ObsRecordingGuardResult> WatchAsync(string endpoint, string profile, string outputDirectory,
        Task parentExited, Task released, Func<RecordingStarted, Task> ready, CancellationToken ct = default)
    {
        var session = new ObsRecordingSession(api, outputDirectory);
        var connection = api.Client.ConnectionId;
        var invalidated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var stopping = false;
        void OnState(ObsConnectionState state)
        {
            if (state != ObsConnectionState.Connected) invalidated.TrySetResult("OBS disconnected; recording ownership needs manual verification.");
        }
        void OnEvent(ObsEvent message)
        {
            if (message.Type is "CurrentProfileChanging" or "CurrentProfileChanged")
                invalidated.TrySetResult("OBS profile changed; recording cleanup was disarmed.");
            if (message.Type != "RecordStateChanged" || !message.Data.TryGetProperty("outputState", out var state)) return;
            switch (state.GetString())
            {
                case "OBS_WEBSOCKET_OUTPUT_STARTED": started = true; break;
                case "OBS_WEBSOCKET_OUTPUT_STARTING" when started:
                case "OBS_WEBSOCKET_OUTPUT_STOPPING" when !stopping:
                case "OBS_WEBSOCKET_OUTPUT_STOPPED" when !stopping:
                    invalidated.TrySetResult("OBS recording changed externally; a replacement recording was not adopted.");
                    break;
            }
        }
        api.Client.StateChanged += OnState;
        api.Client.EventReceived += OnEvent;
        try
        {
            if ((await api.GetProfileListAsync(ct).ConfigureAwait(false)).GetProperty("currentProfileName").GetString() != profile)
                throw new InvalidOperationException("OBS profile changed before the recording guard was armed.");
            if (invalidated.Task.IsCompleted || api.Client.ConnectionId != connection)
                throw new ObsTransportException("OBS changed before the recording guard was armed.");
            if (parentExited.IsCompleted || released.IsCompleted) return new ObsRecordingGuardResult(null);
            var start = await session.StartAsync(ct: ct).ConfigureAwait(false);
            if (invalidated.Task.IsCompleted || api.Client.ConnectionId != connection)
                return new ObsRecordingGuardResult(null, "OBS changed while starting the guarded recording.");
            try { await ready(start).ConfigureAwait(false); }
            catch (IOException) { /* The verified parent may have crashed before its acknowledgement. */ }
            await Task.WhenAny(parentExited, released, invalidated.Task).WaitAsync(ct).ConfigureAwait(false);
            if (invalidated.Task.IsCompleted) return new ObsRecordingGuardResult(null, await invalidated.Task.ConfigureAwait(false));
            if (!released.IsCompleted) await parentExited.ConfigureAwait(false);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if ((await api.GetProfileListAsync(cleanup.Token).ConfigureAwait(false)).GetProperty("currentProfileName").GetString() != profile ||
                invalidated.Task.IsCompleted || api.Client.ConnectionId != connection)
                return new ObsRecordingGuardResult(null, "OBS ownership changed; recording cleanup needs manual verification.");
            stopping = true;
            var recording = await session.StopAsync(ct: cleanup.Token).ConfigureAwait(false);
            // The replay owner restores directories after normal shutdown. On a crash, whichever output
            // stops last restores them; never change directories while another output is running.
            if (parentExited.IsCompleted &&
                !(await api.GetReplayBufferStatusAsync(cleanup.Token).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
                await new ObsCaptureSession(api, store).RestoreDirectoryAsync(endpoint, cleanup.Token).ConfigureAwait(false);
            return new ObsRecordingGuardResult(recording);
        }
        catch
        {
            // A successful StartRecord response followed by a missing running event can still own an output.
            // Make one bounded cleanup attempt; profile/connection changes always disarm it.
            if (session.OwnsRecording && !stopping && !invalidated.Task.IsCompleted && api.Client.ConnectionId == connection)
            {
                stopping = true;
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    if ((await api.GetProfileListAsync(cleanup.Token).ConfigureAwait(false)).GetProperty("currentProfileName").GetString() == profile)
                        await session.StopAsync(ct: cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception) { /* Keep the original failure; uncertain files are retained. */ }
            }
            throw;
        }
        finally
        {
            api.Client.StateChanged -= OnState;
            api.Client.EventReceived -= OnEvent;
        }
    }
}
