using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

/// <summary>
/// The human gate: nothing Claude proposes is applied until the person in Revit reads the
/// list of changes and clicks Apply. The default button is Reject.
/// </summary>
internal static class Approval
{
    private const int InlineLines = 12;

    public static bool Ask(Document doc, IntentBatch batch, BatchResult preview)
    {
        var changes = preview.Intents.Where(o => o.Status == Statuses.Ok).ToList();
        var failing = preview.Intents.Where(o => o.IsFailure).ToList();
        var typeEdits = changes.Where(o => o.Scope == Scopes.Type).ToList();
        var deletes = changes.Where(o => o.Action == Actions.DeleteElement).ToList();
        var creates = changes.Where(o => o.Action == Actions.PlaceFamily).ToList();
        var typeChanges = changes.Where(o => o.Action == Actions.ChangeType).ToList();
        var warnings = preview.Intents.Sum(o => o.Warnings?.Count ?? 0);

        var lines = changes.Select(o => $"{o.Index + 1}. {o.Summary}\n    Why: {o.Reason}").ToList();
        var headline = new List<string> { $"Job: {batch.Job}" };
        if (!string.IsNullOrEmpty(batch.FindingRegister)) headline.Add($"Findings: {batch.FindingRegister}");
        if (typeEdits.Count > 0)
            headline.Add($"TYPE EDITS: {typeEdits.Count} change(s) apply to every instance of a type ({typeEdits.Sum(o => o.AffectedInstances ?? 0)} instance(s) in total).");
        if (deletes.Count > 0)
            headline.Add($"DELETIONS: {deletes.Count}, removing {deletes.Sum(o => o.DeletedElements?.Count ?? 1)} element(s) including dependents.");
        if (creates.Count > 0)
            headline.Add($"NEW ELEMENTS: {creates.Count} family instance(s) will be placed.");
        if (typeChanges.Count > 0)
            headline.Add($"TYPE CHANGES: {typeChanges.Count} element(s) will be switched to a different type.");
        if (warnings > 0) headline.Add($"Revit raised {warnings} warning(s) in the preview; they are listed in the details.");
        if (failing.Count > 0) headline.Add($"{failing.Count} intent(s) failed in the preview and will be skipped.");

        var dialog = new TaskDialog("Claude - proposed model changes")
        {
            TitleAutoPrefix = false,
            AllowCancellation = true,
            MainIcon = TaskDialogIcon.TaskDialogIconWarning,
            MainInstruction = $"Apply {changes.Count} change(s) to {doc.Title}?",
            MainContent = string.Join("\n", headline) + "\n\n" +
                          string.Join("\n", lines.Take(InlineLines)) +
                          (lines.Count > InlineLines ? $"\n... and {lines.Count - InlineLines} more (see details)." : "") +
                          $"\n\nEverything goes in as one undo step, \"Claude: {batch.Job}\".",
            ExpandedContent = Details(preview),
            FooterText = "A manifest of every change is saved in %LOCALAPPDATA%\\RevitWriteMcp\\manifests.",
            DefaultButton = TaskDialogResult.CommandLink2,
        };
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, $"Apply {changes.Count} change(s)",
            "Each change is checked again as it is made; anything that comes out differently from this preview is not kept.");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Reject", "Nothing in the model is changed.");
        return dialog.Show() == TaskDialogResult.CommandLink1;
    }

    private static string Details(BatchResult preview)
    {
        var parts = new List<string>();
        foreach (var o in preview.Intents)
        {
            var line = $"{o.Index + 1}. [{o.Status}] {o.Summary}";
            if (o.Error is not null) line += $"\n    Problem: {o.Error}";
            if (o.Warnings is { Count: > 0 } w)
                line += "\n    Warnings: " + string.Join(" | ", w.Select(x => x.Message));
            if (o.DeletedElements is { Count: > 1 } d)
                line += $"\n    Also deleted: {d.Count - 1} dependent element(s)";
            parts.Add(line);
        }
        return string.Join("\n", parts);
    }
}
