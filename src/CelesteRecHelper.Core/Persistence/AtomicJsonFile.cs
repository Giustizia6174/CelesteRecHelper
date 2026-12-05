using System.Text.Json;
using System.Text.Json.Serialization;

namespace CelesteRecHelper.Core.Persistence;

public static class AtomicJsonFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    /// <summary>
    /// Optional directory for partially written files. Save-folder backup tools (InfiniteBackups) list
    /// <c>Saves</c> and then open each file; a temporary file renamed in between makes the whole backup fail.
    /// It must be on the same volume as the targets so the final rename stays atomic.
    /// </summary>
    public static string? StagingDirectory { get; set; }

    public static T Read<T>(string path) where T : class
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, Options)
            ?? throw new InvalidDataException($"JSON document is null: {path}");
    }

    public static void Write<T>(string path, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var staging = StagingFor(directory);
        var temporaryPath = Path.Combine(staging, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, value, Options);
                stream.Flush(flushToDisk: true);
            }
            // Rename only after serialization and the flush succeed.
            MoveWithRetry(temporaryPath, path);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Staging folder used for files inside a game <c>Saves</c> folder: a sibling of <c>Saves</c>,
    /// so backups of <c>Saves</c> never see it, on the same drive so renames stay atomic.</summary>
    public const string SavesSiblingStagingName = "CelesteRecHelper-staging";

    public static string? DefaultStagingFor(string targetDirectory)
    {
        for (var directory = new DirectoryInfo(targetDirectory); directory?.Parent is { } parent; directory = parent)
            if (directory.Name.Equals("Saves", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(parent.FullName, SavesSiblingStagingName);
        return null;
    }

    private static string StagingFor(string targetDirectory)
    {
        if ((StagingDirectory ?? DefaultStagingFor(targetDirectory)) is not { } staging) return targetDirectory;
        staging = Path.GetFullPath(staging);
        // A cross-volume move is a copy plus delete and is not atomic; fall back to the target directory.
        if (!string.Equals(Path.GetPathRoot(staging), Path.GetPathRoot(targetDirectory), StringComparison.OrdinalIgnoreCase))
            return targetDirectory;
        Directory.CreateDirectory(staging);
        return staging;
    }

    /// <summary>A backup tool briefly holding the old file open makes the replacing rename fail; retry shortly.</summary>
    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}
