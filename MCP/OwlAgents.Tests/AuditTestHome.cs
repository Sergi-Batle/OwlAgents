using OwlAgents.Core.Audit;
using System.Reflection;

namespace OwlAgents.Tests;

internal sealed class AuditTestHome : IDisposable
{
    public string Home { get; } = Path.Combine(Path.GetTempPath(), "owl-audit-tests", Guid.NewGuid().ToString("N"));
    public AuditService Service { get; }
    public AuditOptions Options { get; }
    public AuditTestHome(bool fixtures = true)
    {
        Options = new AuditOptions(Home);
        foreach (var source in Options.Sources) Directory.CreateDirectory(source.Root);
        Service = new AuditService(Options);
        if (!fixtures) return;
        foreach (var provider in new[] { "claude", "codex", "pi" })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"OwlAgents.Tests.Fixtures.Audit.{provider}.jsonl")!;
            using var reader = new StreamReader(stream);
            Write(provider, provider + ".jsonl", reader.ReadToEnd());
        }
    }
    public string Write(string provider, string name, string text, bool archived = false)
    {
        var source = Options.Sources.First(s => s.Provider == provider && s.Archived == archived);
        var path = Path.Combine(source.Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }
    public void Dispose() { if (Directory.Exists(Home)) Directory.Delete(Home, recursive: true); }
}
