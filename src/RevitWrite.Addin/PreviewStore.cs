using RevitWrite.Addin.Revit;
using RevitWrite.Protocol;

namespace RevitWrite.Addin;

/// <summary>
/// Previews waiting to be applied. Apply takes only a preview id, never a new batch, so what
/// is applied is exactly what was previewed and approved. Single use, and they expire.
/// </summary>
internal sealed class PreviewStore
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const int MaxEntries = 20;
    private readonly Dictionary<string, PreviewEntry> _entries = new();

    public PreviewEntry Add(IntentBatch batch, string documentKey, string documentTitle, long revision, BatchResult result)
    {
        Prune();
        var entry = new PreviewEntry(Guid.NewGuid().ToString("N"), batch, documentKey, documentTitle, revision, result, DateTimeOffset.Now);
        _entries[entry.Id] = entry;
        return entry;
    }

    public PreviewEntry? Take(string id)
    {
        Prune();
        if (!_entries.Remove(id, out var entry)) return null;
        return entry;
    }

    public int Count { get { Prune(); return _entries.Count; } }

    private void Prune()
    {
        var now = DateTimeOffset.Now;
        foreach (var stale in _entries.Values.Where(e => now - e.CreatedAt > Lifetime).Select(e => e.Id).ToList())
            _entries.Remove(stale);
        while (_entries.Count > MaxEntries)
            _entries.Remove(_entries.Values.OrderBy(e => e.CreatedAt).First().Id);
    }
}

internal sealed record PreviewEntry(
    string Id, IntentBatch Batch, string DocumentKey, string DocumentTitle, long Revision, BatchResult Result, DateTimeOffset CreatedAt);
