using System.Reflection;
using System.Text;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Saves;

namespace RunStats;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public const int ViewerPort = 8765;

    public static RunStatsTracker? Tracker { get; private set; }
    public static CombatEventRecorder? Recorder { get; private set; }
    public static StatsHttpServer? Server { get; private set; }

    public static void Initialize()
    {
        new Harmony("jcorreia.RunStats").PatchAll(typeof(ModEntry).Assembly);
        Recorder = new CombatEventRecorder(StatsFile.Directory);
        Recorder.Attach();
        Tracker = new RunStatsTracker();
        Tracker.Attach();
        byte[] page = LoadPage("index.html"), analysis = LoadPage("analysis.html"), engine = LoadPage("analysis.js"), katex = LoadPage("katex.js"), katexStyle = LoadPage("katex.css");
        Server = new StatsHttpServer(ViewerPort, new Dictionary<string, Func<string, (string, byte[]?)>>
        {
            ["/"] = _ => ("text/html; charset=utf-8", page),
            ["/index.html"] = _ => ("text/html; charset=utf-8", page),
            ["/stats.json"] = _ => ("application/json", ReadStats()),
            ["/analysis"] = _ => ("text/html; charset=utf-8", analysis),
            ["/analysis.js"] = _ => ("text/javascript; charset=utf-8", engine),
            ["/katex.js"] = _ => ("text/javascript; charset=utf-8", katex),
            ["/katex.css"] = _ => ("text/css; charset=utf-8", katexStyle),
            ["/latest-run"] = _ => ("text/plain; charset=utf-8", RecordedRuns.LatestRun(StatsFile.Directory) is { } run ? Encoding.UTF8.GetBytes(run) : null),
            ["/events.jsonl"] = query => ("application/x-ndjson", RecordedRuns.Events(StatsFile.Directory, Argument(query, "run"), long.TryParse(Argument(query, "from"), out long from) ? Math.Max(0, from) : 0)),
            ["/history.json"] = _ => ("application/json", RecordedRuns.History(HistoryDirectory)),
        }, GD.Print);
        Server.Start();
    }

    private static string HistoryDirectory =>
        ProjectSettings.GlobalizePath(SaveManager.Instance.GetProfileScopedPath("saves/history"));

    private static string? Argument(string query, string name) => query.Split('&')
        .Where(p => p.StartsWith(name + "=", StringComparison.Ordinal)).Select(p => Uri.UnescapeDataString(p[(name.Length + 1)..])).FirstOrDefault();

    private static byte[] LoadPage(string name)
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("RunStats." + name)
                         ?? throw new InvalidOperationException(name + " resource missing");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[]? ReadStats() => File.Exists(StatsFile.CurrentPath) ? File.ReadAllBytes(StatsFile.CurrentPath) : null;
}
