using System.Diagnostics;
using System.Text.Json;
using OwlAgents.VisualEndToEnd.Tests;

// Explicit opt-in even when invoked directly. No host is built on default invocation.
if (args.Length != 2 || args[0] != "--synthetic-loopback")
{
    Console.Error.WriteLine("Disabled by default. Use Test-VisualEndToEnd.ps1 for the synthetic loopback fixture only.");
    return 2;
}
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("INCONCLUSIVE: Windows GDI+ JPEG codec required; no fixture started.");
    return 2;
}
var output = Path.GetFullPath(args[1]);
var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
if (!output.StartsWith(temp, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("Results must remain under TEMP; no fixture started.");
    return 2;
}
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var results = new List<object>();
var failures = 0;
var started = DateTimeOffset.UtcNow;
foreach (var (name, run) in Scenarios.All())
{
    var watch = Stopwatch.StartNew();
    try
    {
        await run();
        results.Add(new { name, status = "PASS", milliseconds = watch.ElapsedMilliseconds, error = (string?)null });
        Console.WriteLine("PASS " + name);
    }
    catch (Exception ex)
    {
        failures++;
        // No tokens/pixels are placed in exception messages by this harness.
        results.Add(new { name, status = "FAIL", milliseconds = watch.ElapsedMilliseconds, error = ex.ToString() });
        Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + ": " + ex.Message);
    }
}
var report = new
{
    schema = "owl.visual.synthetic-loopback-tests/v1", started, finished = DateTimeOffset.UtcNow,
    processId = Environment.ProcessId, processCreatedUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime(),
    transport = "Kestrel 127.0.0.1:0 + real ClientWebSocket/HttpClient", codec = "Windows GDI+ JPEG encode/decode, every pixel checked",
    fixtureBoundAddresses = LoopbackFixture.BoundAddresses.Order().ToArray(),
    lanes = "Independent CORE REST/SSE metadata and synthetic socket authority; NOT full CORE-to-runtime E2E",
    productionEnabled = false, p0 = "NO_GO", fullEndToEnd = "NOT_VALIDATED",
    passed = results.Count - failures, failed = failures, skipped = 0, results
};
await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"TOTAL {results.Count - failures} PASS / {failures} FAIL / 0 SKIP");
return failures == 0 ? 0 : 1;
