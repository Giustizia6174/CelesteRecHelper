using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

namespace CelesteRecHelper.Core.Tests;

public sealed class ObsReplayGuardTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Fact]
    public async Task ParentExitStopsOnlyTheOwnedReplayAndRestoresDirectories()
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var api = new ObsApi(client);
        var parent = Signal();
        var ready = Signal();
        workspace.Store.SaveObsRecovery(new ObsDirectoryRecoveryRecord
        {
            Endpoint = server.Endpoint.AbsoluteUri, ProfileName = "test",
            OriginalSimpleDirectory = workspace.VideoDirectory, OriginalAdvancedDirectory = workspace.Root,
            TemporaryDirectory = Path.Combine(workspace.Root, "temporary")
        });
        var watching = new ObsReplayGuard(api, workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", parent.Task, Signal().Task, () => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        parent.SetResult();
        var outcome = await watching.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(outcome.StoppedReplayBuffer);
        Assert.Null(outcome.Warning);
        Assert.False(backend.ReplayActive);
        Assert.Null(workspace.Store.LoadObsRecovery());
        Assert.Equal(2, backend.Commands.Count(command => command == "SetProfileParameter"));
        Assert.Equal(1, backend.Commands.Count(command => command == "StopReplayBuffer"));
        Assert.DoesNotContain("StopRecord", backend.Commands);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExistingOutputsCannotBeGuarded(bool recording, bool replay)
    {
        var backend = new Outputs { RecordingActive = recording, ReplayActive = replay };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ObsReplayGuard(new ObsApi(client), workspace.Store)
            .WatchAsync(server.Endpoint.AbsoluteUri, "test", Task.CompletedTask, Signal().Task,
                () => throw new InvalidOperationException("Must not acknowledge readiness.")));
        Assert.DoesNotContain("StopReplayBuffer", backend.Commands);
        Assert.DoesNotContain("StopRecord", backend.Commands);
    }

    [Fact]
    public async Task ARejectedStartDoesNotClaimOrStopAnOutputStartedBySomeoneElse()
    {
        var backend = new Outputs { RejectReplayStart = true };
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var ready = false;
        await Assert.ThrowsAsync<ObsRequestException>(() => new ObsReplayGuard(new ObsApi(client), workspace.Store)
            .WatchAsync(server.Endpoint.AbsoluteUri, "test", Signal().Task, Signal().Task,
                () => { ready = true; return Task.CompletedTask; }));
        Assert.False(ready);
        Assert.True(backend.ReplayActive);
        Assert.DoesNotContain("StopReplayBuffer", backend.Commands);
    }

    [Fact]
    public async Task NormalStopReleasesTheGuardAndALaterReplayIsNotAdopted()
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var api = new ObsApi(client);
        var parent = Signal();
        var ready = Signal();
        var watching = new ObsReplayGuard(api, workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", parent.Task, Signal().Task, () => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await api.StopReplayBufferAsync();
        var outcome = await watching.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(outcome.StoppedReplayBuffer);
        Assert.Null(outcome.Warning);
        await api.StartReplayBufferAsync();
        parent.SetResult();
        Assert.True(backend.ReplayActive);
        Assert.Equal(1, backend.Commands.Count(command => command == "StopReplayBuffer"));
    }

    [Fact]
    public async Task AnIndependentOrdinaryRecordingIsNeverStoppedOrItsDirectoryChanged()
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var api = new ObsApi(client);
        var parent = Signal();
        var ready = Signal();
        var watching = new ObsReplayGuard(api, workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", parent.Task, Signal().Task, () => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        backend.RecordingActive = true;
        parent.SetResult();
        Assert.True((await watching.WaitAsync(TimeSpan.FromSeconds(5))).StoppedReplayBuffer);
        Assert.True(backend.RecordingActive);
        Assert.DoesNotContain("StopRecord", backend.Commands);
        Assert.DoesNotContain("SetProfileParameter", backend.Commands);
    }

    [Theory]
    [InlineData("ChangeProfile")]
    [InlineData("Disconnect")]
    public async Task ProfileOrConnectionChangesDisarmWithoutStoppingOutputs(string change)
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var api = new ObsApi(client);
        var parent = Signal();
        var ready = Signal();
        var watching = new ObsReplayGuard(api, workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", parent.Task, Signal().Task, () => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await client.RequestAsync(change); }
        catch (ObsTransportException) when (change == "Disconnect") { }
        var outcome = await watching.WaitAsync(TimeSpan.FromSeconds(5));
        parent.SetResult();
        Assert.False(outcome.StoppedReplayBuffer);
        Assert.NotNull(outcome.Warning);
        Assert.True(backend.ReplayActive);
        Assert.DoesNotContain("StopReplayBuffer", backend.Commands);
    }

    [Fact]
    public async Task ExplicitReleaseStopsOnlyTheReplayStartedByThisGuard()
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        await using var client = new ObsWebSocketClient(server.Endpoint);
        await client.ConnectAsync();
        var ready = Signal();
        var released = Signal();
        var watching = new ObsReplayGuard(new ObsApi(client), workspace.Store).WatchAsync(server.Endpoint.AbsoluteUri,
            "test", Signal().Task, released.Task, () => { ready.SetResult(); return Task.CompletedTask; });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        released.SetResult();
        Assert.True((await watching.WaitAsync(TimeSpan.FromSeconds(5))).StoppedReplayBuffer);
        Assert.Equal(1, backend.Commands.Count(command => command == "StopReplayBuffer"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentWorkerCleansUpAfterItsRealParentIsKilled(bool closeOutputPipe)
    {
        var backend = new Outputs();
        await using var server = await ObsTestServer.StartAsync(backend.RunAsync);
        var parentInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "sh")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        foreach (var arg in OperatingSystem.IsWindows()
            ? new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::ReadLine() | Out-Null" }
            : new[] { "-c", "read line" }) parentInfo.ArgumentList.Add(arg);
        using var parent = Process.Start(parentInfo)!;
        var workerInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        workerInfo.ArgumentList.Add(typeof(CelesteRecHelper.Worker.Media.RouteMergeJob).Assembly.Location);
        workerInfo.ArgumentList.Add("watch-replay");
        using var worker = Process.Start(workerInfo)!;
        var error = worker.StandardError.ReadToEndAsync();
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new ObsReplayGuardOptions
            {
                Endpoint = server.Endpoint.AbsoluteUri, Password = "", ProfileName = "test",
                DataDirectory = workspace.Store.RootDirectory, ParentProcessId = parent.Id,
                ParentStartedAtUtc = parent.StartTime.ToUniversalTime()
            }));
            await worker.StandardInput.FlushAsync();
            Assert.Equal("ready", await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            worker.StandardInput.Close(); // A lost pipe alone must not disarm cleanup for the verified parent.
            if (closeOutputPipe) worker.StandardOutput.Close();
            Assert.True(backend.ReplayActive);
            parent.Kill(entireProcessTree: true);
            await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(worker.ExitCode == 0, await error);
            Assert.False(backend.ReplayActive);
            Assert.Equal(1, backend.Commands.Count(command => command == "StopReplayBuffer"));
            Assert.DoesNotContain("StopRecord", backend.Commands);
        }
        finally
        {
            if (!parent.HasExited) parent.Kill(entireProcessTree: true);
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Outputs
    {
        public bool RejectReplayStart { get; init; }
        public volatile bool ReplayActive;
        public volatile bool RecordingActive;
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
                    case "GetReplayBufferStatus": result = new { outputActive = ReplayActive }; break;
                    case "GetRecordStatus": result = new { outputActive = RecordingActive }; break;
                    case "StartReplayBuffer":
                        ReplayActive = true;
                        if (RejectReplayStart)
                        {
                            await ObsTestServer.Reply(socket, request, null, ct, success: false, errorCode: 500);
                            continue;
                        }
                        await ObsTestServer.Event(socket, "ReplayBufferStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STARTED" }, ct);
                        break;
                    case "StopReplayBuffer":
                        ReplayActive = false;
                        await ObsTestServer.Event(socket, "ReplayBufferStateChanged", new { outputState = "OBS_WEBSOCKET_OUTPUT_STOPPED" }, ct);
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
