using System.Diagnostics;
using System.Text.Json;
using OwlAgents.VisualReadOnlyAuth.Tests;

if (args.Length != 2 || args[0] != "--offline-auth") return 2;
var output = Path.GetFullPath(args[1]);
var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
if (!output.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(Path.GetDirectoryName(output))) return 2;
using var process = Process.GetCurrentProcess();
var started = DateTimeOffset.UtcNow; var failed = 0; var rows = new List<object>();
foreach (var (name, run) in Scenarios.All())
{
    var sw = Stopwatch.StartNew();
    try { await run(); rows.Add(new { name, status = "PASS_OFFLINE", ms = sw.ElapsedMilliseconds }); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failed++; rows.Add(new { name, status = "FAIL", ms = sw.ElapsedMilliseconds, errorType = ex.GetType().Name, errorSite = ex.StackTrace, message = ex.Message });
        Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + " " + ex.Message); }
}
await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new {
    scope = "AUTH_READONLY_WAVE13_ORIGINAL_HANDLER_FAKE_STORES_TESTSERVER", p0 = "NO_GO", os = "NO_GO", demo = "NO_GO", mutations = "NO_GO_FOR_MUTATIONS",
    started, ended = DateTimeOffset.UtcNow, processId = process.Id, creationDateUtc = process.StartTime.ToUniversalTime(),
    passed = rows.Count - failed, failed, skipped = 0, evidence = Fixture.Evidence.ToArray(), tests = rows
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"RESULT {rows.Count - failed} PASS / {failed} FAIL / 0 SKIP");
return failed == 0 ? 0 : 1;
