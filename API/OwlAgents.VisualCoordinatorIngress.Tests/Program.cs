using System.Diagnostics;
using System.Text.Json;
using OwlAgents.VisualCoordinatorIngress.Tests;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

if (!OperatingSystem.IsWindows()) return 2;
if (args.Length != 2 || args[0] != "--fixture-only") return 2;
var output = Path.GetFullPath(args[1]);
var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
if (!output.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(Path.GetDirectoryName(output))) return 2;
var started = DateTimeOffset.UtcNow;
using var process = Process.GetCurrentProcess();
var rows = new List<object>(); var failed = 0;
foreach (var (name, run) in Scenarios.All())
{
    var watch = Stopwatch.StartNew();
    try { await run(); Console.WriteLine("PASS " + name); rows.Add(new { name, status = "PASS", ms = watch.ElapsedMilliseconds }); }
    catch (Exception ex)
    {
        failed++; Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + " " + ex.Message);
        rows.Add(new { name, status = "FAIL", ms = watch.ElapsedMilliseconds, error = ex.ToString() });
    }
}
await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new {
    scope = "SYNTHETIC_RUNTIME_WS_CORE_FIXTURE_ONLY", projectGate = "NO_GO", mutationsGate = "NO_GO_FOR_MUTATIONS",
    started, ended = DateTimeOffset.UtcNow, processId = process.Id, creationDateUtc = process.StartTime.ToUniversalTime(),
    passed = rows.Count - failed, failed, skipped = 0, fixtureBoundAddresses = Fixture.Addresses.ToArray(), releasedAddresses = Fixture.Released.ToArray(), tests = rows
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"RESULT {rows.Count - failed} PASS / {failed} FAIL / 0 SKIP");
return failed == 0 ? 0 : 1;
