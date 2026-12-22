using System.Reflection;
using System.Text.Json;
using Xunit;

// Intentionally no VSTest, testhost process, sockets, production Program or active backend.
// TestServer is an in-memory HTTP pipeline; all domain data is synthetic and ephemeral.
var results = new List<object>();
var failed = 0;
foreach (var type in Assembly.GetExecutingAssembly().GetTypes().OrderBy(type => type.FullName))
foreach (var method in type.GetMethods().Where(method => method.GetCustomAttribute<FactAttribute>() is not null)
             .OrderBy(method => method.Name))
{
    var rows = method.GetCustomAttributes<InlineDataAttribute>()
        .SelectMany(data => data.GetData(method) ?? [new object[] { null! }])
        .Select(row => row ?? [null!]).ToArray();
    if (rows.Length == 0) rows = [Array.Empty<object>()];
    foreach (var row in rows)
    {
        var name = type.Name + "." + method.Name + "(" + string.Join(",", row.Select(value => value?.ToString() ?? "null")) + ")";
        var start = DateTimeOffset.UtcNow;
        try
        {
            var instance = Activator.CreateInstance(type);
            var result = method.Invoke(instance, row);
            if (result is Task task) await task;
            else if (result is ValueTask valueTask) await valueTask;
            results.Add(new { name, status = "PASS_OFFLINE", elapsedMs = (DateTimeOffset.UtcNow - start).TotalMilliseconds });
            Console.WriteLine("PASS_OFFLINE " + name);
        }
        catch (Exception exception)
        {
            failed++;
            var error = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
            results.Add(new { name, status = "FAIL", error = error.ToString() });
            Console.WriteLine("FAIL " + name + "\n" + error);
        }
    }
}
var summary = new { scope = "OFFLINE_SYNTHETIC_TESTSERVER_NO_LISTENERS", passed = results.Count - failed, failed, results };
Console.WriteLine(JsonSerializer.Serialize(new { summary.scope, summary.passed, summary.failed }));
if (args.Length > 0)
{
    var output = Path.GetFullPath(args[0]);
    var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!output.StartsWith(temp, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Evidence output must be isolated under TEMP.");
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
}
return failed == 0 ? 0 : 1;
