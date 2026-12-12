using Autodesk.Revit.DB;

namespace RevitWrite.Addin.Revit;

internal sealed record FailureRecord(string Severity, string Message, IReadOnlyList<long> ElementIds);

/// <summary>
/// Captures every warning and error Revit raises while a transaction commits, instead of
/// letting them pop up as dialogs nobody sees. Any error rolls the transaction back.
/// </summary>
internal sealed class FailureCollector : IFailuresPreprocessor
{
    public List<FailureRecord> Warnings { get; } = new();
    public List<FailureRecord> Errors { get; } = new();

    public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
    {
        foreach (var message in accessor.GetFailureMessages())
        {
            var record = new FailureRecord(
                message.GetSeverity().ToString(),
                message.GetDescriptionText(),
                message.GetFailingElementIds().Select(id => id.Value).ToList());
            if (message.GetSeverity() == FailureSeverity.Warning)
            {
                Warnings.Add(record);
                accessor.DeleteWarning(message);
            }
            else
            {
                Errors.Add(record);
            }
        }
        return Errors.Count > 0 ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
    }

    public static FailureCollector AttachTo(Transaction t)
    {
        var collector = new FailureCollector();
        var options = t.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(collector);
        options.SetClearAfterRollback(true);
        options.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(options);
        return collector;
    }
}
