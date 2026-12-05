using System.IO.Compression;

namespace CelesteRecHelper.Core.Persistence;

/// <summary>
/// Locates the Worker executable. A mod installed as a folder runs it in place. A mod loaded from a zip cannot
/// execute files inside the archive, so worker/ and tools/ are extracted once to a cache folder per package.
/// </summary>
public static class BundledTools
{
    public const string WorkerRelativePath = "worker/CelesteRecHelper.Worker.exe";
    private static readonly string[] ExtractedFolders = ["worker/", "tools/"];
    private const string Marker = ".extracted";

    public static string ResolveWorker(string? modDirectory, string? archivePath, string cacheRoot)
    {
        if (!string.IsNullOrEmpty(modDirectory))
            return Path.Combine(modDirectory, WorkerRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
            throw new FileNotFoundException("The mod has neither a folder nor a readable zip archive.", archivePath);
        return Path.Combine(ExtractFromArchive(archivePath, cacheRoot), WorkerRelativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Extracts into a folder keyed by the archive's size and timestamp, so an updated zip gets a new
    /// copy. Extraction goes to a temporary folder and is renamed into place, so a crash never leaves a half copy.</summary>
    public static string ExtractFromArchive(string archivePath, string cacheRoot)
    {
        var info = new FileInfo(archivePath);
        var key = $"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}";
        var target = Path.Combine(cacheRoot, key);
        if (File.Exists(Path.Combine(target, Marker))) return target;

        Directory.CreateDirectory(cacheRoot);
        var staging = Path.Combine(cacheRoot, $".{key}.{Guid.NewGuid():N}.partial");
        try
        {
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (string.IsNullOrEmpty(entry.Name) || !ExtractedFolders.Any(f => name.StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var destination = Path.GetFullPath(Path.Combine(staging, name));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Unsafe path in mod archive: {entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    entry.ExtractToFile(destination, overwrite: true);
                }
            }
            if (!File.Exists(Path.Combine(staging, WorkerRelativePath.Replace('/', Path.DirectorySeparatorChar))))
                throw new FileNotFoundException("The mod archive does not contain the Worker.", WorkerRelativePath);
            File.WriteAllText(Path.Combine(staging, Marker), archivePath);
            try { Directory.Move(staging, target); }
            catch (IOException) when (File.Exists(Path.Combine(target, Marker))) { /* Another process finished first. */ }
            return target;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }
}
