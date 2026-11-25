namespace CelesteRecHelper.Core.Models;

/// <summary>Passed only through the worker's stdin pipe; never persisted or added to the command line.</summary>
public sealed record ObsReplayGuardOptions
{
    public required string Endpoint { get; init; }
    public required string Password { get; init; }
    public required string ProfileName { get; init; }
    public required string DataDirectory { get; init; }
    public string? OutputDirectory { get; init; }
    public required int ParentProcessId { get; init; }
    public required DateTimeOffset ParentStartedAtUtc { get; init; }
}

public sealed record ObsReplayGuardResult(bool StoppedReplayBuffer, string? Warning = null);
