using CelesteRecHelper.Core.Models;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Core.Tests;

/// <summary>InfiniteBackups lists every file under Saves and then opens each one. A temporary file that is
/// renamed in between makes the whole backup fail, so partial writes must never appear inside Saves.</summary>
public sealed class SavesBackupCompatibilityTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();

    private string Saves => Path.Combine(workspace.Root, "Saves");

    [Fact]
    public void FilesUnderSavesAreStagedInASiblingFolderOnTheSameDrive()
    {
        var staging = AtomicJsonFile.DefaultStagingFor(Path.Combine(Saves, "CelesteRecHelper", "routes", "x"));
        Assert.Equal(Path.Combine(workspace.Root, AtomicJsonFile.SavesSiblingStagingName), staging);
        Assert.Null(AtomicJsonFile.DefaultStagingFor(Path.Combine(workspace.Root, "elsewhere")));
    }

    [Fact]
    public void WritesLeaveNoTemporaryFilesUnderSaves()
    {
        var route = workspace.NewRoute();
        for (var i = 0; i < 20; i++) workspace.Store.Save(route);
        Assert.Empty(Directory.EnumerateFiles(Saves, "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(workspace.Root, AtomicJsonFile.SavesSiblingStagingName)));
        Assert.Equal(route.RouteId, workspace.Store.Load(route.RouteId).RouteId);
    }

    [Fact]
    public async Task ABackupCopyingSavesDuringContinuousWritesNeverSeesAVanishingFile()
    {
        var route = workspace.NewRoute();
        workspace.Store.Save(route);
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var writes = 0;
            while (!stop.IsCancellationRequested)
            {
                workspace.Store.SaveJobStatus(new BackgroundJobStatus
                {
                    JobId = new Guid("11111111-1111-1111-1111-111111111111"),
                    RouteId = route.RouteId, State = BackgroundJobState.Running, Progress = writes % 100 / 100.0
                });
                workspace.Store.Save(route);
                writes++;
            }
            return writes;
        });
        var backups = 0;
        var failures = new List<string>();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            // Same shape as InfiniteBackups' CloneDirectory: list files, then copy each one.
            var target = Path.Combine(workspace.Root, "backup", backups.ToString());
            try { Clone(new DirectoryInfo(Saves), new DirectoryInfo(target)); }
            catch (FileNotFoundException e) { failures.Add(e.Message); }
            backups++;
        }
        stop.Cancel();
        var writes = await writer;
        Assert.True(writes > 50, $"Only {writes} writes happened; the race was not exercised.");
        Assert.True(backups > 10, $"Only {backups} backups happened.");
        Assert.Empty(failures);
    }

    private static void Clone(DirectoryInfo source, DirectoryInfo target)
    {
        Directory.CreateDirectory(target.FullName);
        foreach (var file in source.GetFiles())
        {
            try { file.CopyTo(Path.Combine(target.FullName, file.Name), overwrite: true); }
            // A replacement during the copy is a sharing violation, not a missing file; the real tool copies the
            // same listing, so only a file that vanished after listing indicates the original defect.
            catch (IOException e) when (e is not FileNotFoundException) { }
        }
        foreach (var directory in source.GetDirectories())
            Clone(directory, target.CreateSubdirectory(directory.Name));
    }
}
