using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace RevitWrite.Addin.Revit;

/// <summary>
/// Counts changes to each open model (edits, undo, redo, sync). A preview records the count;
/// apply refuses if it has moved, because the previewed result may no longer be what happens.
/// The add-in's own preview transactions are not counted.
/// </summary>
internal sealed class RevisionTracker
{
    private readonly Dictionary<string, long> _revisions = new();

    public bool Suppressed { get; set; }

    public static string KeyOf(Document doc) =>
        string.IsNullOrEmpty(doc.PathName) ? "unsaved:" + doc.Title : doc.PathName;

    public void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        if (Suppressed) return;
        Bump(e.GetDocument());
    }

    public void Bump(Document doc)
    {
        var key = KeyOf(doc);
        _revisions[key] = Get(key) + 1;
    }

    public long Get(Document doc) => Get(KeyOf(doc));

    private long Get(string key) => _revisions.TryGetValue(key, out var r) ? r : 0;

    public IDisposable Suppress()
    {
        var previous = Suppressed;
        Suppressed = true;
        return new Restore(() => Suppressed = previous);
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
