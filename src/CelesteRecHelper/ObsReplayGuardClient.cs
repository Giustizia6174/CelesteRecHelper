using System.Diagnostics;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace Celeste.Mod.CelesteRecHelper;

/// <summary>The worker is detached from the game lifetime. Its stdin pipe carries credentials only in memory.</summary>
internal sealed class ObsReplayGuardClient
{
    private readonly Process process;
    private readonly Task<string> errors;

    private ObsReplayGuardClient(Process process)
    {
        this.process = process;
        errors = process.StandardError.ReadToEndAsync();
    }

    public static async Task<ObsReplayGuardClient> StartAsync(string executable, string dataDirectory,
        string endpoint, string password, string profileName, Action<Exception> onFailure, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("watch-replay");
        using var parent = Process.GetCurrentProcess();
        var request = new ObsReplayGuardOptions
        {
            DataDirectory = dataDirectory, Endpoint = endpoint, Password = password, ProfileName = profileName,
            ParentProcessId = parent.Id, ParentStartedAtUtc = parent.StartTime.ToUniversalTime()
        };
        var process = Process.Start(info) ?? throw new IOException("Could not start the OBS replay guard.");
        var guard = new ObsReplayGuardClient(process);
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var ready = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (ready != "ready") throw new ObsTransportException("OBS replay guard could not arm: " + await guard.errors.ConfigureAwait(false));
            _ = guard.ObserveExitAsync(onFailure);
            return guard;
        }
        catch
        {
            // A late acknowledgement may follow a successful OBS start. Let the owner clean up;
            // killing this worker could strand the buffer again.
            await guard.ReleaseAsync().ConfigureAwait(false);
            _ = guard.ObserveExitAsync(onFailure);
            throw;
        }
    }

    private async Task ObserveExitAsync(Action<Exception> onFailure)
    {
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync().ConfigureAwait(false);
            var detail = (await errors.ConfigureAwait(false)) + (await output.ConfigureAwait(false));
            if (process.ExitCode != 0) onFailure(new ObsTransportException("OBS replay guard stopped: " + detail.Trim()));
        }
        catch (Exception e) { onFailure(e); }
        finally { process.Dispose(); }
    }

    public async Task ReleaseAsync()
    {
        try
        {
            await process.StandardInput.WriteLineAsync("release").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
