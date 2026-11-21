using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Core.Obs;

/// <summary>Starts and supervises one replay buffer in an independent worker.
/// Loss of connection, a profile change or a buffer stop ends ownership; a later output is never adopted.</summary>
public sealed class ObsReplayGuard(ObsApi api, ManifestStore store)
{
    public async Task<ObsReplayGuardResult> WatchAsync(string endpoint, string profileName,
        Task parentExited, Task released, Func<Task> ready, CancellationToken ct = default)
    {
        var connectionId = api.Client.ConnectionId;
        var invalidated = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        void OnState(ObsConnectionState state)
        {
            if (state != ObsConnectionState.Connected)
                invalidated.TrySetResult("OBS connection changed; crash cleanup needs manual output verification.");
        }
        void OnEvent(ObsEvent message)
        {
            if (message.Type == "CurrentProfileChanging" || message.Type == "CurrentProfileChanged")
                invalidated.TrySetResult("OBS profile changed; crash cleanup did not stop any output.");
            if (message.Type != "ReplayBufferStateChanged" ||
                !message.Data.TryGetProperty("outputState", out var state)) return;
            switch (state.GetString())
            {
                case "OBS_WEBSOCKET_OUTPUT_STOPPING":
                case "OBS_WEBSOCKET_OUTPUT_STOPPED":
                    invalidated.TrySetResult(null);
                    break;
                case "OBS_WEBSOCKET_OUTPUT_STARTED":
                    started = true;
                    break;
                case "OBS_WEBSOCKET_OUTPUT_STARTING" when started:
                    invalidated.TrySetResult("OBS replay buffer restarted; crash cleanup did not adopt it.");
                    break;
            }
        }
        api.Client.StateChanged += OnState;
        api.Client.EventReceived += OnEvent;
        try
        {
            if ((await api.GetProfileListAsync(ct).ConfigureAwait(false)).GetProperty("currentProfileName").GetString() != profileName)
                throw new InvalidOperationException("OBS profile changed before the replay guard was armed.");
            if ((await api.GetRecordStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean() ||
                (await api.GetReplayBufferStatusAsync(ct).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
                throw new InvalidOperationException("The replay guard refuses to take over an existing OBS output.");
            if (invalidated.Task.IsCompleted || api.Client.ConnectionId != connectionId)
                throw new ObsTransportException("OBS changed before the replay guard was armed.");
            if (released.IsCompleted || parentExited.IsCompleted) return new ObsReplayGuardResult(false);
            // The guard starts the output itself, so a failed startup cannot claim someone else's buffer.
            await api.StartReplayBufferAsync(ct).ConfigureAwait(false);
            try { await ready().ConfigureAwait(false); }
            catch (IOException) { /* The game may have crashed before receiving the acknowledgement. */ }
            await Task.WhenAny(parentExited, released, invalidated.Task).WaitAsync(ct).ConfigureAwait(false);
            if (invalidated.Task.IsCompleted)
                return new ObsReplayGuardResult(false, await invalidated.Task.ConfigureAwait(false));
            if (!released.IsCompleted) await parentExited.ConfigureAwait(false);

            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = cleanup.Token;
            if ((await api.GetProfileListAsync(token).ConfigureAwait(false)).GetProperty("currentProfileName").GetString() != profileName)
                return new ObsReplayGuardResult(false, "OBS profile changed; check outputs manually.");
            var active = (await api.GetReplayBufferStatusAsync(token).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean();
            if (invalidated.Task.IsCompleted || api.Client.ConnectionId != connectionId)
                return new ObsReplayGuardResult(false, "OBS output ownership changed; check outputs manually.");
            if (!active) return new ObsReplayGuardResult(false);
            // Only replay was owned. An independently started ordinary recording must remain untouched.
            await api.StopReplayBufferAsync(token).ConfigureAwait(false);
            while ((await api.GetReplayBufferStatusAsync(token).ConfigureAwait(false)).GetProperty("outputActive").GetBoolean())
                await Task.Delay(100, token).ConfigureAwait(false);
            var warning = await new ObsCaptureSession(api, store).RestoreDirectoryAsync(endpoint, token).ConfigureAwait(false);
            return new ObsReplayGuardResult(true, warning);
        }
        finally
        {
            api.Client.StateChanged -= OnState;
            api.Client.EventReceived -= OnEvent;
        }
    }
}
