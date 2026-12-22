using System.Text.Json;

namespace OwlAgents.Core.Services.Visual;

/// <summary>
/// Opt-in, caller-owned directory; no default path, restoration, configuration lookup or constructor IO.
/// Each run has immutable version files. A failed publication never overwrites an existing entry.
/// </summary>
public sealed class VisualJsonRunJournal
{
    private readonly string _root;

    public VisualJsonRunJournal(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("An absolute journal directory is required.");
        _root = Path.GetFullPath(root);
    }

    internal void Write(VisualRunDto run)
    {
        RejectLinks(_root);
        var directory = Path.Combine(_root, run.RunId.ToString("N"));
        RejectLinks(directory);
        Directory.CreateDirectory(directory);
        RejectLinks(directory);
        var destination = Path.Combine(directory, $"{run.Version:D20}.json");
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                // Closed projection: no owner, target, route, title, URL, focus, payload or credential fields.
                JsonSerializer.Serialize(stream, new JournalEntry(VisualContract.Schema, run.RunId,
                    run.Version, run.Status, run.Reason, run.StartedAt, run.EndedAt));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void RejectLinks(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Journal directory must not traverse links.");
    }

    private sealed record JournalEntry(string Schema, Guid RunId, long Version, VisualRunStatus Status,
        VisualReason Reason, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);
}
