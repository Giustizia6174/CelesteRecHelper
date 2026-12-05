// Real OBS crash test: a stand-in game process owns both guard Workers and is then killed.
// Expected: replay buffer and recording both stop, the recording file is kept, OBS state is restored.
using System.Diagnostics;
using System.Text.Json;
using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Obs;

var worker = Path.GetFullPath(args[0]);
var outDir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(outDir);
var cfg = JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "obs-studio", "plugin_config", "obs-websocket", "config.json"))).RootElement;
var endpoint = $"ws://127.0.0.1:{cfg.GetProperty("server_port").GetInt32()}";
var password = cfg.GetProperty("server_password").GetString() ?? "";
await using var client = new ObsWebSocketClient(new Uri(endpoint), password);
await client.ConnectAsync();
var api = new ObsApi(client);
async Task<Dictionary<string, object?>> State() => new()
{
    ["profile"] = (await api.GetProfileListAsync()).GetProperty("currentProfileName").GetString(),
    ["recordDirectory"] = (await api.GetRecordDirectoryAsync()).GetProperty("recordDirectory").GetString(),
    ["record"] = (await api.GetRecordStatusAsync()).GetProperty("outputActive").GetBoolean(),
    ["replay"] = (await api.GetReplayBufferStatusAsync()).GetProperty("outputActive").GetBoolean()
};
var summary = new Dictionary<string, object?> { ["kind"] = "REAL OBS + REAL Worker guards; stand-in game process killed" };
var before = await State(); summary["before"] = before;
if ((bool)before["record"]! || (bool)before["replay"]!) { Console.Error.WriteLine("OBS outputs already active; refusing."); return 3; }

using var game = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 600")
    { UseShellExecute = false, CreateNoWindow = true })!;
// The game passes OBS's actual record directory; the guard rejects files anywhere else.
var obsDirectory = Path.GetFullPath((string)before["recordDirectory"]!);
var options = new ObsReplayGuardOptions
{
    Endpoint = endpoint, Password = password, ProfileName = (string)before["profile"]!,
    DataDirectory = Path.Combine(outDir, "data"), OutputDirectory = obsDirectory,
    ParentProcessId = game.Id, ParentStartedAtUtc = game.StartTime.ToUniversalTime()
};
Process Guard(string verb, ObsReplayGuardOptions o)
{
    var p = Process.Start(new ProcessStartInfo(worker, verb)
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
    p.StandardInput.WriteLine(JsonSerializer.Serialize(o)); p.StandardInput.Flush();
    return p;
}
Process? replay = null, record = null;
var ok = false;
try
{
    replay = Guard("watch-replay", options with { OutputDirectory = null });
    summary["replayReady"] = await replay.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
    record = Guard("watch-recording", options);
    summary["recordingStarted"] = await record.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
    await Task.Delay(3000);
    var during = await State(); summary["duringCapture"] = during;
    game.Kill(entireProcessTree: true); await game.WaitForExitAsync();   // the simulated crash
    await replay.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
    await record.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
    summary["replayGuardExit"] = replay.ExitCode; summary["recordGuardExit"] = record.ExitCode;
    var recordResult = (await record.StandardOutput.ReadToEndAsync()).Trim();
    summary["replayGuardResult"] = (await replay.StandardOutput.ReadToEndAsync()).Trim();
    summary["recordGuardResult"] = recordResult;
    summary["guardStderr"] = ((await replay.StandardError.ReadToEndAsync()) + (await record.StandardError.ReadToEndAsync())).Trim();
    var after = await State(); summary["after"] = after;
    string? file = null;
    if (recordResult.Length > 0)
        using (var doc = JsonDocument.Parse(recordResult))
            if (doc.RootElement.TryGetProperty("Recording", out var r) && r.ValueKind == JsonValueKind.Object)
                file = r.GetProperty("FilePath").GetString();
    summary["recordingFile"] = file;
    summary["recordingFileKept"] = file is not null && File.Exists(file) && new FileInfo(file).Length > 0;
    // Test cleanup: remove the short test recording from the user's OBS folder after checking it.
    if (file is not null && File.Exists(file)) { summary["recordingBytes"] = new FileInfo(file).Length; }
    summary["restored"] = before.All(kv => Equals(kv.Value, after[kv.Key]));
    ok = (bool)during["record"]! && (bool)during["replay"]! && !(bool)after["record"]! && !(bool)after["replay"]! &&
         replay.ExitCode == 0 && record.ExitCode == 0 && (bool)summary["recordingFileKept"]! && (bool)summary["restored"]!;
}
finally
{
    if (!game.HasExited) game.Kill(true);
    foreach (var p in new[] { replay, record }) if (p is { HasExited: false }) p.Kill(true);
    var s = await State();
    if ((bool)s["record"]!) await api.StopRecordAsync();
    if ((bool)s["replay"]!) await api.StopReplayBufferAsync();
    if (summary.TryGetValue("recordingFile", out var f) && f is string path && File.Exists(path)) { File.Delete(path); summary["testRecordingDeleted"] = true; }
    summary["passed"] = ok;
    File.WriteAllText(Path.Combine(outDir, "..", "summary.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
}
return ok ? 0 : 2;
