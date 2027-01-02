using System.Text;

namespace RunStats;

/// <summary>Reads recorded files for the analysis page. Never writes.</summary>
public static class RecordedRuns
{
    private const int MaxChunk = 4 * 1024 * 1024;

    /// <summary>
    /// The bytes of the most recent run's event log from an offset. Its session files are joined
    /// oldest first, so only the end grows and a page can keep asking from where it stopped.
    /// </summary>
    public static byte[]? Events(string directory, string? runDirectoryName, long from)
    {
        string root = Path.Combine(directory, "events");
        if (!Directory.Exists(root)) return null;
        DirectoryInfo? run = new DirectoryInfo(root).GetDirectories()
            .Where(d => runDirectoryName == null || d.Name == runDirectoryName)
            .OrderByDescending(d => d.EnumerateFiles("*.jsonl").Select(f => f.LastWriteTimeUtc).DefaultIfEmpty().Max())
            .FirstOrDefault();
        if (run == null) return null;
        var result = new MemoryStream();
        foreach (FileInfo file in run.GetFiles("*.jsonl").OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (from >= stream.Length)
            {
                from -= stream.Length;
                continue;
            }
            stream.Seek(from, SeekOrigin.Begin);
            from = 0;
            var buffer = new byte[(int)Math.Min(MaxChunk - result.Length, stream.Length - stream.Position)];
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            result.Write(buffer, 0, read);
            if (result.Length >= MaxChunk) break;
        }
        return result.ToArray();
    }

    /// <summary>Name of the newest run directory, so a page can tell that a new run has started.</summary>
    public static string? LatestRun(string directory)
    {
        string root = Path.Combine(directory, "events");
        if (!Directory.Exists(root)) return null;
        return new DirectoryInfo(root).GetDirectories()
            .OrderByDescending(d => d.EnumerateFiles("*.jsonl").Select(f => f.LastWriteTimeUtc).DefaultIfEmpty().Max())
            .FirstOrDefault()?.Name;
    }

    /// <summary>The game's own finished-run files as one JSON array.</summary>
    public static byte[] History(string historyDirectory)
    {
        var files = Directory.Exists(historyDirectory)
            ? Directory.GetFiles(historyDirectory, "*.run").Order(StringComparer.Ordinal).Select(File.ReadAllText).Where(t => t.TrimStart().StartsWith('{'))
            : [];
        return Encoding.UTF8.GetBytes("[" + string.Join(",", files) + "]");
    }
}
