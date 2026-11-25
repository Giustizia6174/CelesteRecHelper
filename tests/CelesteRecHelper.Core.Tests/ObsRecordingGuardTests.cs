using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Tests;

public sealed class ObsRecordingGuardTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentDeathOrReleaseStopsTheOwnedRecordingAndReturnsItsFile(bool release)
    {
        var backend = new Outputs(workspace);
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var parent = Signal();
        var released = Signal();
        var ready = Signal();
        var watching = new ObsRecordingGuard(new ObsApi(client), workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", workspace.VideoDirectory, parent.Task, released.Task, start =>
            {
                Assert.True(start.StartedAtTimestamp >= start.RequestedAtTimestamp);
                ready.SetResult();
                return Task.CompletedTask;
            });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(backend.Active);
        (release ? released : parent).SetResult();
        var result = await watching.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result.Warning);
        Assert.NotNull(result.Recording);
        Assert.True(File.Exists(result.Recording!.FilePath));
        Assert.False(backend.Active);
        Assert.Equal(1, backend.Commands.Count(c => c == "StartRecord"));
        Assert.Equal(1, backend.Commands.Count(c => c == "StopRecord"));
        Assert.DoesNotContain("StopReplayBuffer", backend.Commands);
    }

    [Fact]
    public async Task ExistingRecordingIsNeverClaimedOrStopped()
    {
        var backend = new Outputs(workspace) { Active = true };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ObsRecordingGuard(new ObsApi(client), workspace.Store)
            .WatchAsync(server.Endpoint.AbsoluteUri, "test", workspace.VideoDirectory, Signal().Task, Signal().Task, _ => Task.CompletedTask));
        Assert.True(backend.Active);
        Assert.DoesNotContain("StartRecord", backend.Commands);
        Assert.DoesNotContain("StopRecord", backend.Commands);
    }

    [Fact]
    public async Task RejectedStartDoesNotStopAnUnownedRecording()
    {
        var backend = new Outputs(workspace) { RejectStart = true };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        await Assert.ThrowsAsync<ObsRequestException>(() => new ObsRecordingGuard(new ObsApi(client), workspace.Store)
            .WatchAsync(server.Endpoint.AbsoluteUri, "test", workspace.VideoDirectory, Signal().Task, Signal().Task, _ => Task.CompletedTask));
        Assert.True(backend.Active);
        Assert.DoesNotContain("StopRecord", backend.Commands);
    }

    [Theory]
    [InlineData("ChangeProfile")]
    [InlineData("Disconnect")]
    [InlineData("ExternalRestart")]
    public async Task ChangedOwnershipDisarmsCleanupAndPreservesTheReplacementOutput(string change)
    {
        var backend = new Outputs(workspace);
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var ready = Signal();
        var parent = Signal();
        var watching = new ObsRecordingGuard(new ObsApi(client), workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", workspace.VideoDirectory, parent.Task, Signal().Task, _ => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await client.RequestAsync(change); }
        catch (ObsTransportException) when (change == "Disconnect") { }
        var result = await watching.WaitAsync(TimeSpan.FromSeconds(5));
        parent.SetResult();
        Assert.NotNull(result.Warning);
        Assert.Null(result.Recording);
        Assert.True(backend.Active);
        Assert.DoesNotContain("StopRecord", backend.Commands);
        Assert.DoesNotContain("SetProfileParameter", backend.Commands);
    }

    [Fact]
    public async Task MissingRunningEventStillCleansUpTheSuccessfullyStartedOutput()
    {
        var backend = new Outputs(workspace) { EmitStart = false };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ObsRecordingGuard(new ObsApi(client), workspace.Store)
            .WatchAsync(server.Endpoint.AbsoluteUri, "test", workspace.VideoDirectory, Signal().Task, Signal().Task, _ => Task.CompletedTask, timeout.Token));
        Assert.False(backend.Active);
        Assert.Equal(1, backend.Commands.Count(c => c == "StopRecord"));
        Assert.True(File.Exists(backend.Path));
    }

    [Fact]
    public async Task FailedStopIsNotRepeatedAndTheUncertainOutputIsRetained()
    {
        var backend = new Outputs(workspace) { RejectStop = true };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var ready = Signal();
        var released = Signal();
        var watching = new ObsRecordingGuard(new ObsApi(client), workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", workspace.VideoDirectory, Signal().Task, released.Task, _ => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        released.SetResult();
        await Assert.ThrowsAsync<ObsRequestException>(() => watching.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(backend.Active);
        Assert.Equal(1, backend.Commands.Count(c => c == "StopRecord"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentWorkerStopsRecordingAfterItsRealParentIsKilled(bool closeOutputPipe)
    {
        var backend = new Outputs(workspace);
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        var parentInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "sh")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var arg in OperatingSystem.IsWindows()
            ? new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::ReadLine() | Out-Null" }
            : new[] { "-c", "read line" }) parentInfo.ArgumentList.Add(arg);
        using var parent = Process.Start(parentInfo)!;
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(typeof(CelesteRecHelper.Worker.Media.RouteMergeJob).Assembly.Location);
        info.ArgumentList.Add("watch-recording");
        using var worker = Process.Start(info)!;
        var error = worker.StandardError.ReadToEndAsync();
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new ObsReplayGuardOptions
            {
                Endpoint = server.Endpoint.AbsoluteUri, Password = "", ProfileName = "test", DataDirectory = workspace.Store.RootDirectory,
                OutputDirectory = workspace.VideoDirectory, ParentProcessId = parent.Id, ParentStartedAtUtc = parent.StartTime.ToUniversalTime()
            }));
            await worker.StandardInput.FlushAsync();
            var line = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(JsonSerializer.Deserialize<RecordingStarted>(line!));
            worker.StandardInput.Close();
            if (closeOutputPipe) worker.StandardOutput.Close();
            Assert.True(backend.Active);
            parent.Kill(entireProcessTree: true);
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(worker.ExitCode == 0, await error);
            Assert.False(backend.Active);
            Assert.True(File.Exists(backend.Path));
            Assert.Equal(1, backend.Commands.Count(c => c == "StopRecord"));
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerFailuresPreserveObsRequestCodesAndComments(bool startFailure)
    {
        var backend = new Outputs(workspace) { RejectStart = startFailure, RejectStop = !startFailure };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        using var parent = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(typeof(CelesteRecHelper.Worker.Media.RouteMergeJob).Assembly.Location);
        info.ArgumentList.Add("watch-recording");
        using var worker = Process.Start(info)!;
        var error = worker.StandardError.ReadToEndAsync();
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new ObsReplayGuardOptions
            {
                Endpoint = server.Endpoint.AbsoluteUri, Password = "", ProfileName = "test", OutputDirectory = workspace.VideoDirectory,
                DataDirectory = workspace.Store.RootDirectory, ParentProcessId = parent.Id, ParentStartedAtUtc = parent.StartTime.ToUniversalTime()
            }));
            await worker.StandardInput.FlushAsync();
            if (!startFailure)
            {
                Assert.NotNull(await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
                await worker.StandardInput.WriteLineAsync("release");
                await worker.StandardInput.FlushAsync();
            }
            var output = worker.StandardOutput.ReadToEndAsync();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await output;
            Assert.Equal(1, worker.ExitCode);
            var failure = JsonSerializer.Deserialize<RecordingFailure>(await error)!;
            Assert.Equal(RecordingFailureKind.ObsRejected, failure.Kind);
            Assert.Equal(startFailure ? "StartRecord" : "StopRecord", failure.ObsRequest);
            Assert.Equal(500, failure.ObsCode);
            Assert.Equal("test error", failure.ObsComment);
            Assert.Equal(startFailure ? 0 : 1, backend.Commands.Count(c => c == "StopRecord"));
        }
        finally { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
    }

    private sealed class Outputs(TestWorkspace workspace)
    {
        public volatile bool Active;
        public bool RejectStart { get; init; }
        public bool RejectStop { get; init; }
        public bool EmitStart { get; init; } = true;
        public string Path { get; } = System.IO.Path.Combine(workspace.VideoDirectory, "guarded.mkv");
        public ConcurrentQueue<string> Commands { get; } = new();
        public async Task RunAsync(WebSocket socket, int _, CancellationToken ct)
        {
            while (true)
            {
                var request = await ObsTestServer.Receive(socket, ct);
                var type = request.GetProperty("requestType").GetString()!;
                Commands.Enqueue(type);
                object result = new { };
                switch (type)
                {
                    case "GetProfileList": result = new { currentProfileName = "test" }; break;
                    case "GetRecordStatus": result = new { outputActive = Active }; break;
                    case "GetReplayBufferStatus": result = new { outputActive = false }; break;
                    case "StartRecord":
                        Active = true;
                        if (RejectStart) { await ObsTestServer.Reply(socket, request, null, ct, false); continue; }
                        if (EmitStart) await ObsTestServer.Event(socket, "RecordStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STARTED" }, ct);
                        break;
                    case "StopRecord":
                        if (RejectStop) { await ObsTestServer.Reply(socket, request, null, ct, false); continue; }
                        Active = false;
                        await File.WriteAllBytesAsync(Path, [1, 2, 3], ct);
                        result = new { outputPath = Path };
                        await ObsTestServer.Event(socket, "RecordStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STOPPED", outputPath = Path }, ct);
                        break;
                    case "ExternalRestart":
                        await ObsTestServer.Event(socket, "RecordStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STOPPED", outputPath = Path }, ct);
                        await ObsTestServer.Event(socket, "RecordStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STARTED" }, ct);
                        break;
                    case "ChangeProfile":
                        await ObsTestServer.Event(socket, "CurrentProfileChanged", new { profileName = "other" }, ct);
                        break;
                    case "Disconnect": socket.Abort(); return;
                }
                await ObsTestServer.Reply(socket, request, result, ct);
            }
        }
    }
}
