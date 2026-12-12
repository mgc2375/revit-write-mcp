using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.DB;
using RevitWrite.Protocol;

namespace RevitWrite.Addin.Revit;

internal static class Statuses
{
    /// <summary>Done and verified (in a preview: would be done).</summary>
    public const string Ok = "ok";
    /// <summary>A comment intent: nothing to change.</summary>
    public const string Noted = "noted";
    /// <summary>Refused or rejected by Revit; nothing changed for this intent.</summary>
    public const string Failed = "failed";
    /// <summary>Revit did not end up with the requested result.</summary>
    public const string Mismatch = "mismatch";
    /// <summary>Apply came out differently from the approved preview.</summary>
    public const string Diverged = "diverged_from_preview";
    /// <summary>Not attempted because an earlier intent in an atomic batch failed.</summary>
    public const string Skipped = "skipped";
}

internal sealed class IntentOutcome
{
    public int Index { get; set; }
    public string Action { get; set; } = "";
    public string Status { get; set; } = Statuses.Failed;
    public string Summary { get; set; } = "";
    public string Reason { get; set; } = "";
    public IntentTarget? Target { get; set; }
    public object? Element { get; set; }
    public string? Parameter { get; set; }
    public string? Scope { get; set; }
    public int? AffectedInstances { get; set; }
    public object? Before { get; set; }
    public object? Requested { get; set; }
    public object? Actual { get; set; }
    public bool? Match { get; set; }
    public List<object>? DeletedElements { get; set; }
    public List<FailureRecord>? Warnings { get; set; }
    public List<FailureRecord>? Errors { get; set; }
    public string? Error { get; set; }

    /// <summary>True once this intent's own transaction has been committed (inside the batch group).</summary>
    [JsonIgnore] public bool Committed { get; set; }
    [JsonIgnore] public List<long>? DeletedIds { get; set; }

    [JsonIgnore]
    public bool IsFailure => Status is Statuses.Failed or Statuses.Mismatch or Statuses.Diverged or Statuses.Skipped;

    /// <summary>What must come out the same in apply as it did in the preview.</summary>
    public string Fingerprint() => Json.Serialize(new
    {
        Status,
        Actual,
        AffectedInstances,
        deleted = DeletedIds?.OrderBy(x => x).ToList(),
    });
}

internal sealed class BatchResult
{
    public string Mode { get; set; } = "";
    public string Job { get; set; } = "";
    public bool Atomic { get; set; }
    public string Outcome { get; set; } = "";
    public Dictionary<string, int> Counts { get; set; } = new();
    public List<IntentOutcome> Intents { get; set; } = new();

    [JsonIgnore] public bool AnyFailure => Intents.Any(i => i.IsFailure);
}

/// <summary>
/// Runs a batch inside one TransactionGroup, each intent in its own Transaction.
/// Preview: everything is rolled back at the end. Apply: the group is assimilated into a single
/// undo step, or rolled back if the batch is atomic and anything failed.
/// Every change is checked before it is committed and again after: a change Revit does not
/// carry out exactly as asked is rolled back, not kept and reported.
/// </summary>
internal static class IntentExecutor
{
    private const double MoveToleranceMm = 0.01;

    public static BatchResult Run(Document doc, IntentBatch batch, bool apply, IReadOnlyList<IntentOutcome>? preview)
    {
        var result = new BatchResult { Mode = apply ? "apply" : "preview", Job = batch.Job, Atomic = batch.Atomic };
        using var group = new TransactionGroup(doc, $"Claude: {batch.Job}");
        if (group.Start() != TransactionStatus.Started)
            throw new InvalidOperationException("Revit would not start a transaction group. Is the model read-only, or is an edit mode (sketch, group edit) open?");
        try
        {
            var stop = false;
            for (var i = 0; i < batch.Intents.Count; i++)
            {
                var intent = batch.Intents[i];
                IntentOutcome outcome;
                if (stop)
                {
                    outcome = new IntentOutcome
                    {
                        Index = i, Action = intent.Action, Reason = intent.Reason, Target = intent.Target,
                        Status = Statuses.Skipped, Summary = "Not attempted: an earlier change in this atomic batch failed.",
                    };
                }
                else
                {
                    outcome = ExecuteOne(doc, i, intent);
                    if (apply && preview is not null && i < preview.Count)
                        CompareWithPreview(outcome, preview[i]);
                }
                result.Intents.Add(outcome);
                if (apply && batch.Atomic && outcome.IsFailure) stop = true;
            }

            var anyCommitted = result.Intents.Any(o => o.Committed);
            if (!apply)
            {
                group.RollBack();
                result.Outcome = result.AnyFailure ? "preview_has_failures" : "preview_ok";
            }
            else if (batch.Atomic && result.AnyFailure)
            {
                group.RollBack();
                result.Outcome = "rolled_back";
            }
            else if (!anyCommitted)
            {
                group.RollBack();
                result.Outcome = result.AnyFailure ? "nothing_applied" : "nothing_to_apply";
            }
            else
            {
                var status = group.Assimilate();
                if (status != TransactionStatus.Committed)
                    throw new InvalidOperationException($"Revit did not commit the batch ({status}).");
                result.Outcome = result.AnyFailure ? "partially_applied" : "applied";
            }
        }
        finally
        {
            if (group.HasStarted() && !group.HasEnded()) group.RollBack();
        }

        result.Counts = result.Intents.GroupBy(o => o.Status).ToDictionary(g => g.Key, g => g.Count());
        return result;
    }

    private static void CompareWithPreview(IntentOutcome applied, IntentOutcome previewed)
    {
        if (applied.IsFailure) return;
        if (applied.Fingerprint() == previewed.Fingerprint()) return;
        applied.Status = Statuses.Diverged;
        applied.Error = "This change came out differently from the approved preview " +
                        $"(preview: {previewed.Status}, actual {Json.Serialize(previewed.Actual)}; now: {Json.Serialize(applied.Actual)}).";
    }

    private static IntentOutcome ExecuteOne(Document doc, int index, Intent intent)
    {
        var o = new IntentOutcome { Index = index, Action = intent.Action, Reason = intent.Reason, Target = intent.Target };
        if (intent.Action == Actions.Comment)
        {
            o.Status = Statuses.Noted;
            o.Summary = $"Note: {intent.Reason}";
            return o;
        }

        var element = Elements.Find(doc, intent.Target, out var error);
        if (element is null) return Fail(o, error!);
        o.Element = Elements.Summary(element);

        try
        {
            return intent.Action switch
            {
                Actions.SetParameter => SetParameter(doc, element, intent, o),
                Actions.MoveElement => Move(doc, element, intent, o),
                Actions.DeleteElement => Delete(doc, element, intent, o),
                Actions.RenameElement => Rename(doc, element, intent, o),
                _ => Fail(o, $"unknown action '{intent.Action}'."),
            };
        }
        catch (Exception ex)
        {
            return Fail(o, ex.Message);
        }
    }

    // ------------------------------------------------------------------ set_parameter

    private static IntentOutcome SetParameter(Document doc, Element element, Intent intent, IntentOutcome o)
    {
        var p = Params.Resolve(doc, element, intent, out var holder, out var scope, out var error);
        o.Scope = scope;
        o.Parameter = intent.Parameter ?? intent.Builtin ?? intent.ParameterGuid;
        if (p is null || holder is null) return Fail(o, error!);
        o.Parameter = p.Definition.Name;

        if (p.IsReadOnly)
            return Fail(o, $"'{p.Definition.Name}' is read-only (calculated, or driven by the family or type).");
        if (Elements.WorksharingProblem(doc, holder) is { } ws) return Fail(o, ws);
        if (scope == Scopes.Type) o.AffectedInstances = CountInstances(doc, holder);

        var before = Params.Read(p);
        o.Before = before;

        if (!TryBuildValue(p, intent, out var newValue, out var requested, out error)) return Fail(o, error!);
        o.Requested = requested;

        if (intent.Expect is not null && !ExpectHolds(p, intent, before, out error)) return Fail(o, error!);

        var label = $"{(scope == Scopes.Type ? "type parameter" : "parameter")} '{p.Definition.Name}' on {Label(element)}";
        o.Summary = $"Set {label}: {Show(before)} -> {ShowRequested(requested)}" +
                    (scope == Scopes.Type ? $"  [TYPE EDIT: changes all {o.AffectedInstances} instance(s) of {Elements.NameOf(holder)}]" : "");

        RunTransaction(doc, o, $"set {p.Definition.Name}",
            perform: () =>
            {
                var ok = newValue switch
                {
                    double d => p.Set(d),
                    int n => p.Set(n),
                    string s => p.Set(s),
                    _ => false,
                };
                if (!ok) throw new InvalidOperationException($"Revit refused the value for '{p.Definition.Name}'.");
            },
            verify: () =>
            {
                var current = Reresolve(doc, element.Id, intent);
                if (current is null) return (null, false);
                return (Params.Read(current), ValueEquals(current, newValue));
            });
        return o;
    }

    private static Parameter? Reresolve(Document doc, ElementId id, Intent intent)
    {
        var element = doc.GetElement(id);
        return element is null ? null : Params.Resolve(doc, element, intent, out _, out _, out _);
    }

    private static bool TryBuildValue(Parameter p, Intent intent, out object value, out object requested, out string? error)
    {
        value = ""; requested = ""; error = null;
        var v = intent.Value;
        switch (p.StorageType)
        {
            case StorageType.Double:
            {
                double number; string unit;
                if (intent.ValueMm is { } mm) { number = mm; unit = "mm"; }
                else if (v is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out number))
                {
                    var spec = UnitMap.SpecOf(p);
                    unit = intent.Unit ?? (UnitMap.IsMeasurable(spec) ? "" : UnitNames.None);
                    if (unit == "")
                    {
                        error = $"'{p.Definition.Name}' is a {UnitMap.SpecLabel(spec)}; give unit (e.g. mm) or use value_mm.";
                        return false;
                    }
                }
                else { error = $"'{p.Definition.Name}' is numeric; send a number with a unit (or value_mm), not {Kind(v)}."; return false; }

                var internalValue = UnitMap.ToInternal(number, unit, UnitMap.SpecOf(p), out error);
                if (error is not null) return false;
                value = internalValue;
                requested = new { value = number, unit, @internal = internalValue };
                return true;
            }
            case StorageType.Integer:
            {
                if (intent.ValueMm is not null || (intent.Unit is not null && intent.Unit != UnitNames.None))
                { error = $"'{p.Definition.Name}' is an integer or Yes/No parameter; it takes no unit."; return false; }
                if (UnitMap.IsYesNo(p))
                {
                    if (v is { ValueKind: JsonValueKind.True }) { value = 1; requested = true; return true; }
                    if (v is { ValueKind: JsonValueKind.False }) { value = 0; requested = false; return true; }
                    error = $"'{p.Definition.Name}' is Yes/No; send true or false.";
                    return false;
                }
                if (v is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var i)) { value = i; requested = i; return true; }
                error = $"'{p.Definition.Name}' is an integer; send a whole number, not {Kind(v)}.";
                return false;
            }
            case StorageType.String:
            {
                if (intent.ValueMm is not null) { error = $"'{p.Definition.Name}' is text; value_mm does not apply."; return false; }
                if (v is { ValueKind: JsonValueKind.String } s) { value = s.GetString() ?? ""; requested = value; return true; }
                error = $"'{p.Definition.Name}' is text; send a string (e.g. \"FD30\"), not {Kind(v)}.";
                return false;
            }
            case StorageType.ElementId:
                error = $"'{p.Definition.Name}' refers to another element (e.g. a level or material); that kind of parameter is not supported yet.";
                return false;
            default:
                error = $"'{p.Definition.Name}' has no settable value.";
                return false;
        }
    }

    private static bool ExpectHolds(Parameter p, Intent intent, ParamValue before, out string? error)
    {
        error = null;
        var e = intent.Expect!.Value;
        bool holds;
        switch (p.StorageType)
        {
            case StorageType.Double:
            {
                if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var x)) { error = "expect must be a number for a numeric parameter."; return false; }
                var spec = UnitMap.SpecOf(p);
                var unit = intent.ExpectUnit ?? intent.Unit ?? (intent.ValueMm is not null ? "mm" : UnitMap.IsMeasurable(spec) ? null : UnitNames.None);
                if (unit is null) { error = "expect needs expect_unit (or unit) for a measurable parameter."; return false; }
                var expected = UnitMap.ToInternal(x, unit, spec, out error);
                if (error is not null) return false;
                holds = p.HasValue && Math.Abs(p.AsDouble() - expected) <= 1e-6 * Math.Max(1, Math.Abs(expected));
                break;
            }
            case StorageType.Integer:
                holds = UnitMap.IsYesNo(p)
                    ? e.ValueKind is JsonValueKind.True or JsonValueKind.False && (p.AsInteger() != 0) == (e.ValueKind == JsonValueKind.True)
                    : e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) && p.AsInteger() == i;
                break;
            case StorageType.String:
                holds = e.ValueKind == JsonValueKind.String && (p.AsString() ?? "") == (e.GetString() ?? "");
                break;
            default:
                error = "expect is not supported for this kind of parameter.";
                return false;
        }
        if (!holds)
            error = $"expect failed: the model has {Show(before)} for '{p.Definition.Name}', not {e.GetRawText()}" +
                    (intent.ExpectUnit ?? intent.Unit) switch { null => "", var u => $" {u}" } +
                    ". The model has changed since it was read; re-read the element and preview again.";
        return holds;
    }

    private static bool ValueEquals(Parameter p, object requested) => requested switch
    {
        double d => p.StorageType == StorageType.Double && Math.Abs(p.AsDouble() - d) <= 1e-9 * Math.Max(1, Math.Abs(d)),
        int n => p.StorageType == StorageType.Integer && p.AsInteger() == n,
        string s => p.StorageType == StorageType.String && (p.AsString() ?? "") == s,
        _ => false,
    };

    private static int CountInstances(Document doc, Element type)
    {
        var collector = new FilteredElementCollector(doc).WhereElementIsNotElementType();
        if (type.Category is { } cat) collector = collector.OfCategoryId(cat.Id);
        return collector.Count(e => e.GetTypeId() == type.Id);
    }

    // ------------------------------------------------------------------ move_element

    private static IntentOutcome Move(Document doc, Element element, Intent intent, IntentOutcome o)
    {
        if (element.Pinned && !intent.AllowPinned)
            return Fail(o, $"{Label(element)} is pinned. Unpin it in Revit, or set allow_pinned if moving it is deliberate.");
        if (Elements.WorksharingProblem(doc, element) is { } ws) return Fail(o, ws);
        var start = Elements.ReferencePoint(element);
        if (start is null) return Fail(o, $"{Label(element)} has no location, so the move could not be verified.");

        var d = intent.DeltaMm!;
        o.Before = Elements.LocationMm(element) ?? Elements.BoundingBoxMm(element);
        o.Requested = new { delta_mm = d };
        o.Summary = $"Move {Label(element)} by [{d[0]:0.###}, {d[1]:0.###}, {d[2]:0.###}] mm";

        var id = element.Id;
        RunTransaction(doc, o, "move",
            perform: () => ElementTransformUtils.MoveElement(doc, id,
                new XYZ(d[0] / UnitNames.MmPerFoot, d[1] / UnitNames.MmPerFoot, d[2] / UnitNames.MmPerFoot)),
            verify: () =>
            {
                var e2 = doc.GetElement(id);
                var end = e2 is null ? null : Elements.ReferencePoint(e2);
                if (end is null) return (null, false);
                var moved = Elements.Mm(end - start);
                var match = Enumerable.Range(0, 3).All(k => Math.Abs(moved[k] - d[k]) <= MoveToleranceMm);
                return (new { location = Elements.LocationMm(e2!) ?? Elements.BoundingBoxMm(e2!), delta_mm = moved }, match);
            });
        return o;
    }

    // ------------------------------------------------------------------ delete_element

    private static IntentOutcome Delete(Document doc, Element element, Intent intent, IntentOutcome o)
    {
        if (element.Pinned && !intent.AllowPinned)
            return Fail(o, $"{Label(element)} is pinned. Unpin it in Revit, or set allow_pinned if deleting it is deliberate.");
        if (Elements.WorksharingProblem(doc, element) is { } ws) return Fail(o, ws);

        // Name everything that could go with it while it still exists.
        var known = new Dictionary<long, object> { [element.Id.Value] = Elements.Summary(element) };
        foreach (var depId in element.GetDependentElements(null))
            if (doc.GetElement(depId) is { } dep) known[depId.Value] = Elements.Summary(dep);

        o.Before = new { exists = true };
        o.Requested = new { deleted = true };
        o.Summary = $"Delete {Label(element)}";

        var id = element.Id;
        ICollection<ElementId>? deleted = null;
        RunTransaction(doc, o, "delete",
            perform: () => deleted = doc.Delete(id),
            verify: () =>
            {
                var exists = doc.GetElement(id) is not null;
                return (new { exists }, !exists);
            });

        if (deleted is not null)
        {
            o.DeletedIds = deleted.Select(x => x.Value).ToList();
            o.DeletedElements = o.DeletedIds
                .Select(x => known.TryGetValue(x, out var s) ? s : new { id = x, note = "not identifiable before deletion" })
                .ToList();
            if (o.DeletedIds.Count > 1)
                o.Summary += $" (and {o.DeletedIds.Count - 1} dependent element(s) Revit deletes with it)";
        }
        return o;
    }

    // ------------------------------------------------------------------ rename_element

    private static IntentOutcome Rename(Document doc, Element element, Intent intent, IntentOutcome o)
    {
        if (Elements.WorksharingProblem(doc, element) is { } ws) return Fail(o, ws);
        var before = Elements.NameOf(element);
        o.Before = before;
        o.Requested = intent.Name;
        o.Summary = $"Rename {Label(element)} to '{intent.Name}'";
        var id = element.Id;
        RunTransaction(doc, o, "rename",
            perform: () => element.Name = intent.Name!,
            verify: () =>
            {
                var now = Elements.NameOf(doc.GetElement(id));
                return (now, now == intent.Name);
            });
        return o;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>
    /// One intent, one transaction. The result is checked before commit (a mismatch rolls the
    /// transaction back, so nothing unverified is kept) and again after commit (Revit can still
    /// adjust things while resolving warnings).
    /// </summary>
    private static void RunTransaction(Document doc, IntentOutcome o, string label,
        Action perform, Func<(object? Actual, bool Match)> verify)
    {
        using var t = new Transaction(doc, $"Claude: {label}");
        var failures = FailureCollector.AttachTo(t);
        try
        {
            if (t.Start() != TransactionStatus.Started)
            {
                Fail(o, "Revit would not start a transaction (is the model read-only?).");
                return;
            }
            perform();
            doc.Regenerate();

            var (preActual, preMatch) = verify();
            if (!preMatch)
            {
                t.RollBack();
                o.Actual = preActual;
                o.Match = false;
                o.Status = Statuses.Mismatch;
                o.Error = "Revit did not end up with the requested result, so this change was rolled back and nothing was kept.";
                return;
            }

            var status = t.Commit();
            if (failures.Warnings.Count > 0) o.Warnings = failures.Warnings;
            if (status != TransactionStatus.Committed)
            {
                if (failures.Errors.Count > 0) o.Errors = failures.Errors;
                Fail(o, $"Revit rolled the change back ({status})" +
                        (failures.Errors.Count > 0 ? ": " + string.Join(" | ", failures.Errors.Select(e => e.Message)) : "."));
                return;
            }
            o.Committed = true;

            var (actual, match) = verify();
            o.Actual = actual;
            o.Match = match;
            o.Status = match ? Statuses.Ok : Statuses.Mismatch;
            if (!match)
                o.Error = "The change was committed but Revit then altered it (typically while resolving a warning); see actual.";
        }
        catch (Exception ex)
        {
            if (t.HasStarted() && !t.HasEnded()) t.RollBack();
            if (failures.Errors.Count > 0) o.Errors = failures.Errors;
            Fail(o, ex.Message);
        }
    }

    private static IntentOutcome Fail(IntentOutcome o, string error)
    {
        o.Status = Statuses.Failed;
        o.Error = error;
        if (string.IsNullOrEmpty(o.Summary)) o.Summary = $"{o.Action} on {o.Target}: {error}";
        return o;
    }

    private static string Label(Element e) =>
        $"{e.Category?.Name ?? "element"} '{Elements.NameOf(e)}' [{e.Id.Value}]";

    private static string Show(ParamValue v) =>
        v.Value is null ? "(empty)" :
        v.Unit is null || v.Unit == UnitNames.None || v.Unit.StartsWith(UnitNames.ForgePrefix) ? $"{v.Display ?? v.Value}" :
        $"{v.Value} {v.Unit}";

    private static string ShowRequested(object requested) => requested switch
    {
        string s => $"'{s}'",
        bool b => b ? "Yes" : "No",
        _ => JsonSerializer.SerializeToElement(requested, Json.Options) is { ValueKind: JsonValueKind.Object } obj
             && obj.TryGetProperty("value", out var val) && obj.TryGetProperty("unit", out var u)
            ? $"{val.GetRawText()} {u.GetString()}"
            : Json.Serialize(requested),
    };

    private static string Kind(JsonElement? v) => v is null ? "nothing" : v.Value.ValueKind switch
    {
        JsonValueKind.String => "text",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "true/false",
        _ => v.Value.ValueKind.ToString(),
    };
}
