using System.Text.Json;

namespace OwlAgents.Core.Audit;

// Read-only cache: never creates indexes or copies of native transcripts on disk.
internal sealed class AuditArtifactCache(long maximumBytes)
{
    private sealed record Entry(FileVersion Version, DateTime CachedAt, AuditArtifact Artifact,
        IReadOnlyList<AuditDiagnostic> Diagnostics, long Bytes);
    private readonly Dictionary<string, Entry> _entries = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal long CachedBytes { get; private set; }

    public async Task<AuditArtifact?> ReadAsync(AuditSource source, string path,
        Func<AuditSource, string, Action<AuditDiagnostic>, CancellationToken, Task<AuditArtifact?>> read,
        Action<AuditDiagnostic> report, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var key = $"{source.Provider}|{source.Archived}|{source.OwlManaged}|{source.Root}|{path}";
            var version = Version(path);
            if (_entries.TryGetValue(key, out var cached))
            {
                if (version is not null && cached.Version == version &&
                    DateTime.UtcNow - cached.CachedAt < TimeSpan.FromSeconds(10))
                {
                    foreach (var diagnostic in cached.Diagnostics) report(diagnostic);
                    return cached.Artifact;
                }
                Remove(key);
            }
            var diagnostics = new List<AuditDiagnostic>();
            var cacheable = true;
            var artifact = await read(source, path, diagnostic =>
            {
                if (diagnostics.Count < 256 && cacheable) diagnostics.Add(diagnostic);
                else { cacheable = false; diagnostics.Clear(); }
                report(diagnostic);
            }, ct);
            // A file that changed while parsing cannot be associated with a stable version.
            if (!cacheable || artifact is null || version is null || version != Version(path) || maximumBytes <= 0) return artifact;
            using var counter = new SizeCounter(maximumBytes);
            try { JsonSerializer.Serialize(counter, artifact); JsonSerializer.Serialize(counter, diagnostics); }
            catch (CacheLimitExceededException) { return artifact; }
            // Charge object/collection overhead as well as serialized payload.
            var bytes = checked(counter.Bytes * 2 + artifact.Events.Count * 512L + diagnostics.Count * 256L + 1024);
            if (bytes > maximumBytes) return artifact;
            while (_entries.Count > 0 && CachedBytes + bytes > maximumBytes)
                Remove(_entries.MinBy(pair => pair.Value.CachedAt).Key);
            _entries[key] = new Entry(version, DateTime.UtcNow, artifact, diagnostics, bytes);
            CachedBytes += bytes;
            return artifact;
        }
        finally { _gate.Release(); }
    }

    private void Remove(string path)
    {
        if (_entries.Remove(path, out var entry)) CachedBytes -= entry.Bytes;
    }
    private sealed record FileVersion(long Length, DateTime Written, DateTime Created);
    private static FileVersion? Version(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    private sealed class CacheLimitExceededException : Exception { }
    private sealed class SizeCounter(long maximum) : Stream
    {
        public long Bytes { get; private set; }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Bytes += buffer.Length;
            if (Bytes > maximum) throw new CacheLimitExceededException();
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Bytes;
        public override long Position { get => Bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
