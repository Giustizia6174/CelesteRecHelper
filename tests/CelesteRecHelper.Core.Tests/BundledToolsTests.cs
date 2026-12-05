using System.IO.Compression;
using CelesteRecHelper.Core.Persistence;

namespace CelesteRecHelper.Core.Tests;

public sealed class BundledToolsTests : IDisposable
{
    private readonly TestWorkspace workspace = new();
    public void Dispose() => workspace.Dispose();
    private string Cache => Path.Combine(workspace.Root, "cache");

    private string Zip(params (string Name, string Text)[] entries)
    {
        var path = Path.Combine(workspace.Root, $"mod-{Guid.NewGuid():N}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }
        return path;
    }

    [Fact]
    public void FolderInstallsRunTheWorkerInPlace()
    {
        var mod = Path.Combine(workspace.Root, "Mods", "CelesteRecHelper");
        Assert.Equal(Path.Combine(mod, "worker", "CelesteRecHelper.Worker.exe"), BundledTools.ResolveWorker(mod, null, Cache));
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public void ZipInstallsExtractOnlyWorkerAndToolsOnceAndReuseIt()
    {
        var zip = Zip(("everest.yaml", "y"), ("bin/CelesteRecHelper.dll", "d"),
            ("worker/CelesteRecHelper.Worker.exe", "w"), ("tools/ffmpeg.exe", "f"));
        var worker = BundledTools.ResolveWorker(null, zip, Cache);
        Assert.Equal("w", File.ReadAllText(worker));
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(worker))!;
        Assert.True(File.Exists(Path.Combine(folder, "tools", "ffmpeg.exe")));
        Assert.False(File.Exists(Path.Combine(folder, "bin", "CelesteRecHelper.dll")));
        Assert.False(File.Exists(Path.Combine(folder, "everest.yaml")));
        File.WriteAllText(worker, "already extracted");
        Assert.Equal("already extracted", File.ReadAllText(BundledTools.ResolveWorker(null, zip, Cache)));
        Assert.Single(Directory.GetDirectories(Cache));
    }

    [Fact]
    public void AnUpdatedZipGetsAFreshCopy()
    {
        var zip = Zip(("worker/CelesteRecHelper.Worker.exe", "old"));
        var first = BundledTools.ResolveWorker(null, zip, Cache);
        File.Delete(zip);
        File.Move(Zip(("worker/CelesteRecHelper.Worker.exe", "new version")), zip);
        var second = BundledTools.ResolveWorker(null, zip, Cache);
        Assert.NotEqual(first, second);
        Assert.Equal("new version", File.ReadAllText(second));
    }

    [Fact]
    public void ArchivesWithoutTheWorkerOrWithEscapingPathsAreRejectedWithoutLeftovers()
    {
        Assert.Throws<FileNotFoundException>(() => BundledTools.ResolveWorker(null, Zip(("tools/ffmpeg.exe", "f")), Cache));
        Assert.Throws<InvalidDataException>(() => BundledTools.ResolveWorker(null,
            Zip(("worker/CelesteRecHelper.Worker.exe", "w"), ("worker/../../escape.txt", "x")), Cache));
        Assert.False(File.Exists(Path.Combine(workspace.Root, "escape.txt")));
        Assert.Empty(Directory.GetDirectories(Cache));
        Assert.Throws<FileNotFoundException>(() => BundledTools.ResolveWorker(null, null, Cache));
    }
}
