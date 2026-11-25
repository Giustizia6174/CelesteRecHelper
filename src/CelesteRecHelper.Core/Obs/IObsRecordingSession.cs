using CelesteRecHelper.Core.Models;

namespace CelesteRecHelper.Core.Obs;

public interface IObsRecordingSession
{
    bool OwnsRecording { get; }
    Task<RecordingStarted> StartAsync(TimeSpan? timeout = null, CancellationToken ct = default);
    Task<SavedRecording?> StopAsync(TimeSpan? timeout = null, CancellationToken ct = default);
}
