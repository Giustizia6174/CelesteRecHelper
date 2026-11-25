using System.Diagnostics;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace Celeste.Mod.CelesteRecHelper;

/// <summary>The worker starts each ordinary recording and owns its stop, including after the game dies.</summary>
internal sealed class GuardedRecordingSession(string executable, string dataDirectory, string endpoint,
    string password, string profile, string directory, Action<Exception> onFailure) : IObsRecordingSession
{
    private Process? process;
    private Task<ObsRecordingGuardResult>? completion;
    private volatile bool owned;
    public bool OwnsRecording => owned;

    public async Task<RecordingStarted> StartAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (owned) throw new InvalidOperationException("This session already owns a recording.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("watch-recording");
        var worker = Process.Start(info) ?? throw new IOException("Could not start the recording guard.");
        var errors = worker.StandardError.ReadToEndAsync();
        process = worker;
        using var parent = Process.GetCurrentProcess();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new ObsReplayGuardOptions
            {
                Endpoint = endpoint, Password = password, ProfileName = profile, OutputDirectory = directory,
                DataDirectory = dataDirectory, ParentProcessId = parent.Id, ParentStartedAtUtc = parent.StartTime.ToUniversalTime()
            }).AsMemory(), deadline.Token).ConfigureAwait(false);
            await worker.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);
            var line = await worker.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (line is null) throw ReadFailure(await errors.ConfigureAwait(false));
            var start = JsonSerializer.Deserialize<RecordingStarted>(line)
                ?? throw new InvalidDataException("The recording guard returned no running event.");
            if (start.RequestedAtTimestamp <= 0 || start.StartedAtTimestamp < start.RequestedAtTimestamp)
                throw new InvalidDataException("The recording guard returned an invalid running event.");
            owned = true;
            completion = ObserveAsync(worker, errors);
            return start;
        }
        catch
        {
            // Never kill an owner after an ambiguous startup: release lets it stop a late-starting output.
            await ReleaseAsync(worker).ConfigureAwait(false);
            _ = ObserveFailedStartAsync(worker, errors);
            throw;
        }
    }

    public async Task<SavedRecording?> StopAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (process is null || completion is null) return null;
        await ReleaseAsync(process).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        var result = await completion.WaitAsync(deadline.Token).ConfigureAwait(false);
        if (result.Recording is null) throw new InvalidDataException("The recording guard did not finalize the owned recording.");
        return result.Recording;
    }

    private async Task<ObsRecordingGuardResult> ObserveAsync(Process worker, Task<string> errors)
    {
        try
        {
            var line = await worker.StandardOutput.ReadLineAsync().ConfigureAwait(false);
            await worker.WaitForExitAsync().ConfigureAwait(false);
            var detail = await errors.ConfigureAwait(false);
            if (line is null) throw ReadFailure(detail.Length > 0 ? detail : "The recording guard exited without a result.");
            var result = JsonSerializer.Deserialize<ObsRecordingGuardResult>(line)
                ?? throw new InvalidDataException("The recording guard returned an invalid result.");
            if (result.Warning is not null) throw new ObsTransportException(result.Warning);
            if (worker.ExitCode != 0) throw ReadFailure(detail);
            return result;
        }
        catch (Exception e)
        {
            onFailure(e);
            throw;
        }
        finally
        {
            owned = false;
            worker.Dispose();
        }
    }

    private static async Task ObserveFailedStartAsync(Process worker, Task<string> errors)
    {
        try
        {
            await worker.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await worker.WaitForExitAsync().ConfigureAwait(false);
            await errors.ConfigureAwait(false);
        }
        catch (Exception) { /* The scheduler receives the original startup failure. */ }
        finally { worker.Dispose(); }
    }

    private static Exception ReadFailure(string detail)
    {
        try
        {
            var failure = JsonSerializer.Deserialize<RecordingFailure>(detail);
            if (failure is { Detail.Length: > 0 })
                return failure.Kind switch
                {
                    RecordingFailureKind.ObsRejected when failure.ObsCode is { } code =>
                        new ObsRequestException(failure.ObsRequest ?? "Record", code, failure.ObsComment ?? failure.Detail),
                    RecordingFailureKind.Authentication => new ObsAuthenticationException(failure.Detail),
                    RecordingFailureKind.Timeout => new TimeoutException(failure.Detail),
                    RecordingFailureKind.Storage => new IOException(failure.Detail),
                    RecordingFailureKind.Media => new InvalidDataException(failure.Detail),
                    RecordingFailureKind.Unknown => new InvalidOperationException(failure.Detail),
                    _ => new ObsTransportException(failure.Detail)
                };
        }
        catch (JsonException) { }
        return new ObsTransportException("The recording guard stopped: " + detail.Trim());
    }

    private static async Task ReleaseAsync(Process worker)
    {
        try
        {
            await worker.StandardInput.WriteLineAsync("release").ConfigureAwait(false);
            await worker.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
    }
}
