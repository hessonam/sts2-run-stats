using System.Text;
using RunStats;

int failures = 0;
void Check(string name, object? expected, object? actual)
{
    bool ok = Equals(expected, actual);
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok ? "" : $": expected {expected}, got {actual}")}");
}

const ulong A = 1, B = 2;
var ledger = new AssistLedger();
ledger.Add(7, "VULNERABLE", A, 2);
Check("first applier is credited", A, ledger.ActiveOwner(7, "VULNERABLE", 2));
ledger.Add(7, "VULNERABLE", B, 2);
Check("extending does not take the credit", A, ledger.ActiveOwner(7, "VULNERABLE", 4));
Check("still the first after one tick", A, ledger.ActiveOwner(7, "VULNERABLE", 3));
Check("the extender is credited once the first runs out", B, ledger.ActiveOwner(7, "VULNERABLE", 2));
Check("other debuffs are separate", 0UL, ledger.ActiveOwner(7, "WEAK", 2));
Check("other enemies are separate", 0UL, ledger.ActiveOwner(8, "VULNERABLE", 2));
ledger.Add(7, "VULNERABLE", A, 1);
Check("expired stacks are dropped on reapplying", A, ledger.ActiveOwner(7, "VULNERABLE", 1));
ledger.Add(9, "WEAK", 0, 1);
ledger.Add(9, "WEAK", A, 1);
Check("stacks no player applied earn nothing", 0UL, ledger.ActiveOwner(9, "WEAK", 2));

Check("10 damage made 15", 5, AssistLedger.Added(15, 10m));
Check("fractions round down as in the game", 5, AssistLedger.Added(16, 11.25m));
Check("a kill that needed no help earns nothing", 0, AssistLedger.Added(8, 10m));
Check("a kill that needed some help earns that part", 2, AssistLedger.Added(12, 10m));
Check("Weak on a 20 damage attack", 5, AssistLedger.Prevented(15m, 20m));

ledger.Add(3, "STRENGTH", A, 2);
ledger.Add(3, "STRENGTH", B, 5);
string Shares(long now) => string.Join(",", ledger.Shares(3, "STRENGTH", now).OrderBy(s => s.Key).Select(s => $"{s.Key}:{s.Value}"));
Check("every stack of Strength counts", "1:2,2:5", Shares(7));
ledger.Take(3, "STRENGTH", 5, B);
Check("a teammate's temporary Strength ends", "1:2", Shares(2));
ledger.Add(3, "STRENGTH", B, 4);
ledger.Take(3, "STRENGTH", 3);
Check("otherwise the oldest stacks go first", "2:3", Shares(3));
ledger.Add(4, "VULNERABLE", A, 1);
ledger.Add(4, "VULNERABLE", B, 2);
ledger.Add(4, "VULNERABLE", 3, 2);
Check("1, 2 and 2 Vulnerable last 5 turns, in the order applied", "1,2,2,3,3", string.Join(",", new long[] { 5, 4, 3, 2, 1 }.Select(left => ledger.ActiveOwner(4, "VULNERABLE", left))));
ledger.Add(3, "STRENGTH", A, 2);
ledger.Take(3, "STRENGTH", 3, A);
Check("a player's own stacks go before anyone else's", "2:2", Shares(2));

string Split(int total, params decimal[] weights) => string.Join(",", AssistLedger.Split(total, weights));
Check("Vulnerable and Debilitate share 10 damage made 20", "5,5", Split(10, 0.5m, 0.5m));
Check("Vulnerable and a double Knockdown share 10 made 30", "7,13", Split(20, 0.5m, 1m));
Check("parts always add up", "3,4,3", Split(10, 1m, 1.01m, 1m));
Check("nothing to share", "0", Split(5, 0m));

string dir = Directory.CreateTempSubdirectory().FullName;
Check("no recordings", null, RecordedRuns.Events(dir, null, 0));
string run = Directory.CreateDirectory(Path.Combine(dir, "events", "run1")).FullName;
File.WriteAllText(Path.Combine(run, "b.jsonl"), "one\n");
File.SetLastWriteTimeUtc(Path.Combine(run, "b.jsonl"), DateTime.UtcNow.AddHours(-1));
File.WriteAllText(Path.Combine(run, "a.jsonl"), "two\n");
string Read(long from) => Encoding.UTF8.GetString(RecordedRuns.Events(dir, "run1", from)!);
Check("sessions are joined oldest first", "one\ntwo\n", Read(0));
Check("reading from an offset in the first file", "e\ntwo\n", Read(2));
Check("reading from an offset in the second file", "o\n", Read(6));
Check("nothing new", "", Read(8));
Check("another run's name finds nothing", null, RecordedRuns.Events(dir, "../run1", 0));
using (var writer = new FileStream(Path.Combine(run, "a.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read))
{
    writer.Write("three\n"u8);
    writer.Flush();
    Check("readable while the game is writing", "three\n", Read(8));
}
Check("latest run", "run1", RecordedRuns.LatestRun(dir));
File.WriteAllText(Path.Combine(dir, "1.run"), "{\"a\":1}");
File.WriteAllText(Path.Combine(dir, "2.run"), "{\"a\":2}");
File.WriteAllText(Path.Combine(dir, "3.run"), "");
Check("history is one JSON array", "[{\"a\":1},{\"a\":2}]", Encoding.UTF8.GetString(RecordedRuns.History(dir)));
Check("no history yet", "[]", Encoding.UTF8.GetString(RecordedRuns.History(Path.Combine(dir, "none"))));

var server = new StatsHttpServer(18765, new Dictionary<string, Func<string, (string, byte[]?)>>
{
    ["/echo"] = q => ("text/plain", Encoding.UTF8.GetBytes(q)),
    ["/none"] = _ => ("text/plain", null),
}, _ => { });
server.Start();
using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:18765") };
Check("route gets its query", "from=4", await http.GetStringAsync("/echo?from=4"));
Check("missing data is a 404", 404, (int)(await http.GetAsync("/none")).StatusCode);
Check("unknown path is a 404", 404, (int)(await http.GetAsync("/../secret")).StatusCode);

Directory.Delete(dir, true);
Console.WriteLine(failures == 0 ? "All passed" : $"{failures} failed");
return failures == 0 ? 0 : 1;
