using System.Text.Json;

namespace RevitWrite.Protocol;

public sealed record ValidationIssue(int? Index, string Field, string Message)
{
    public override string ToString() =>
        Index is null ? $"{Field}: {Message}" : $"intents[{Index}].{Field}: {Message}";
}

/// <summary>
/// Checks a batch for everything that can be known without Revit: shape, required fields,
/// value forms, and intents that contradict each other. The add-in runs this again before
/// touching the model, then checks the rest (elements exist, parameters resolve, units fit).
/// </summary>
public static class IntentValidator
{
    public const int MaxIntents = 500;
    /// <summary>1 km. A bigger move is almost certainly a units mistake.</summary>
    public const double MaxMoveMm = 1_000_000;

    public static IReadOnlyList<ValidationIssue> Validate(IntentBatch batch)
    {
        var issues = new List<ValidationIssue>();
        Unknown(null, "", batch.UnknownFields, "job, document, finding_register, atomic, schema, intents", issues);
        if (string.IsNullOrWhiteSpace(batch.Job))
            issues.Add(new(null, "job", "required: a short name for this batch."));
        if (string.IsNullOrWhiteSpace(batch.Document))
            issues.Add(new(null, "document", "required: the title or path of the model these edits are for."));
        if (batch.Intents is null || batch.Intents.Count == 0)
        {
            issues.Add(new(null, "intents", "at least one intent is required."));
            return issues;
        }
        if (batch.Intents.Count > MaxIntents)
            issues.Add(new(null, "intents", $"{batch.Intents.Count} intents; the limit is {MaxIntents} per batch."));

        for (var i = 0; i < batch.Intents.Count; i++)
            ValidateIntent(i, batch.Intents[i], issues);

        CheckConflicts(batch.Intents, issues);
        return issues;
    }

    private static void ValidateIntent(int i, Intent? intent, List<ValidationIssue> issues)
    {
        if (intent is null) { issues.Add(new(i, "", "is null.")); return; }
        Unknown(i, "", intent.UnknownFields,
            "action, target, reason, parameter, parameter_guid, builtin, scope, value, unit, value_mm, expect, expect_unit, delta_mm, name, allow_pinned",
            issues);
        Unknown(i, "target.", intent.Target?.UnknownFields, "id, unique_id", issues);

        if (!Actions.All.Contains(intent.Action ?? ""))
        {
            issues.Add(new(i, "action", $"'{intent.Action}' is not one of: {string.Join(", ", Actions.All)}."));
            return;
        }
        if (string.IsNullOrWhiteSpace(intent.Reason) || intent.Reason.Trim().Length < 3)
            issues.Add(new(i, "reason", "required: why this edit is proposed (cite the finding)."));

        if (intent.Action != Actions.Comment)
        {
            var t = intent.Target;
            if (t is null || (string.IsNullOrWhiteSpace(t.UniqueId) && (t.Id is null || t.Id <= 0)))
                issues.Add(new(i, "target", "required: unique_id (preferred) or a positive id."));
        }

        switch (intent.Action)
        {
            case Actions.SetParameter: ValidateSetParameter(i, intent, issues); break;
            case Actions.MoveElement: ValidateMove(i, intent, issues); break;
            case Actions.RenameElement:
                if (string.IsNullOrWhiteSpace(intent.Name))
                    issues.Add(new(i, "name", "required for rename_element."));
                else if (intent.Name != intent.Name.Trim())
                    issues.Add(new(i, "name", "has leading or trailing whitespace; is that intended? Trim it."));
                break;
        }

        // Fields that don't belong to the action are a sign the intent was mis-written.
        void Stray(bool present, string field)
        {
            if (present) issues.Add(new(i, field, $"does not apply to {intent.Action}."));
        }
        var isSet = intent.Action == Actions.SetParameter;
        Stray(!isSet && intent.Parameter is not null, "parameter");
        Stray(!isSet && intent.ParameterGuid is not null, "parameter_guid");
        Stray(!isSet && intent.Builtin is not null, "builtin");
        Stray(!isSet && intent.Scope is not null, "scope");
        Stray(!isSet && intent.Value is not null, "value");
        Stray(!isSet && intent.ValueMm is not null, "value_mm");
        Stray(!isSet && intent.Unit is not null, "unit");
        Stray(!isSet && intent.Expect is not null, "expect");
        Stray(!isSet && intent.ExpectUnit is not null, "expect_unit");
        Stray(intent.Action != Actions.MoveElement && intent.DeltaMm is not null, "delta_mm");
        Stray(intent.Action != Actions.RenameElement && intent.Name is not null, "name");
    }

    private static void Unknown(int? i, string prefix, Dictionary<string, JsonElement>? fields, string accepted, List<ValidationIssue> issues)
    {
        if (fields is null) return;
        foreach (var name in fields.Keys)
            issues.Add(new(i, prefix + name, $"is not a field of this format (a typo?). Accepted: {accepted}."));
    }

    private static void ValidateSetParameter(int i, Intent intent, List<ValidationIssue> issues)
    {
        var selectors = new[] { intent.Parameter, intent.ParameterGuid, intent.Builtin }
            .Count(s => !string.IsNullOrWhiteSpace(s));
        if (selectors != 1)
            issues.Add(new(i, "parameter", "give exactly one of parameter (name), parameter_guid or builtin."));
        if (intent.ParameterGuid is not null && !Guid.TryParse(intent.ParameterGuid, out _))
            issues.Add(new(i, "parameter_guid", $"'{intent.ParameterGuid}' is not a GUID."));
        if (intent.Scope is not null && intent.Scope != Scopes.Instance && intent.Scope != Scopes.Type)
            issues.Add(new(i, "scope", "must be 'instance' or 'type'."));

        var hasValue = intent.Value is not null;
        var hasMm = intent.ValueMm is not null;
        if (hasValue == hasMm)
            issues.Add(new(i, "value", "give exactly one of value or value_mm."));
        if (hasMm)
        {
            if (intent.Unit is not null)
                issues.Add(new(i, "unit", "value_mm is already in millimetres; drop unit or use value + unit."));
            if (!double.IsFinite(intent.ValueMm!.Value))
                issues.Add(new(i, "value_mm", "must be a finite number."));
        }
        if (hasValue)
            CheckValueForm(i, "value", intent.Value!.Value, intent.Unit, "unit", issues);
        if (intent.Unit is not null && !UnitNames.IsKnown(intent.Unit))
            issues.Add(new(i, "unit", $"'{intent.Unit}' is not a known unit ({string.Join(", ", UnitNames.Known)}, or forge:<unit type id>)."));

        if (intent.Expect is not null)
        {
            var expectUnit = intent.ExpectUnit ?? intent.Unit ?? (hasMm ? "mm" : null);
            CheckValueForm(i, "expect", intent.Expect.Value, expectUnit, "expect_unit", issues);
            if (intent.ExpectUnit is not null && !UnitNames.IsKnown(intent.ExpectUnit))
                issues.Add(new(i, "expect_unit", $"'{intent.ExpectUnit}' is not a known unit."));
        }
        else if (intent.ExpectUnit is not null)
            issues.Add(new(i, "expect_unit", "given without expect."));
    }

    private static void CheckValueForm(int i, string field, JsonElement v, string? unit, string unitField, List<ValidationIssue> issues)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                if (unit is not null)
                    issues.Add(new(i, unitField, $"a text {field} takes no unit; send a number if the parameter is numeric."));
                break;
            case JsonValueKind.Number:
                if (!v.TryGetDouble(out var d) || !double.IsFinite(d))
                    issues.Add(new(i, field, "must be a finite number."));
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                if (unit is not null)
                    issues.Add(new(i, unitField, $"a Yes/No {field} takes no unit."));
                break;
            default:
                issues.Add(new(i, field, $"must be a string, number or true/false, not {v.ValueKind}."));
                break;
        }
    }

    private static void ValidateMove(int i, Intent intent, List<ValidationIssue> issues)
    {
        var d = intent.DeltaMm;
        if (d is null || d.Length != 3)
        {
            issues.Add(new(i, "delta_mm", "required: [x, y, z] in millimetres."));
            return;
        }
        if (d.Any(c => !double.IsFinite(c)))
            issues.Add(new(i, "delta_mm", "every component must be a finite number."));
        else if (d.All(c => c == 0))
            issues.Add(new(i, "delta_mm", "is zero; there is nothing to move."));
        else if (d.Any(c => Math.Abs(c) > MaxMoveMm))
            issues.Add(new(i, "delta_mm", $"a component exceeds {MaxMoveMm:N0} mm (1 km); check the units."));
    }

    /// <summary>Intents that would fight each other inside one batch.</summary>
    private static void CheckConflicts(List<Intent> intents, List<ValidationIssue> issues)
    {
        static string? Key(IntentTarget? t) =>
            t is null ? null : !string.IsNullOrWhiteSpace(t.UniqueId) ? "u:" + t.UniqueId : t.Id is > 0 ? "i:" + t.Id : null;

        var deleted = new Dictionary<string, int>();
        for (var i = 0; i < intents.Count; i++)
            if (intents[i]?.Action == Actions.DeleteElement && Key(intents[i].Target) is { } k)
            {
                if (deleted.TryGetValue(k, out var first))
                    issues.Add(new(i, "target", $"is deleted twice (also intents[{first}])."));
                else deleted[k] = i;
            }

        var seenParams = new Dictionary<string, int>();
        var seenRenames = new Dictionary<string, int>();
        for (var i = 0; i < intents.Count; i++)
        {
            var it = intents[i];
            if (it is null || it.Action == Actions.Comment || Key(it.Target) is not { } k) continue;
            if (it.Action != Actions.DeleteElement && deleted.TryGetValue(k, out var d))
                issues.Add(new(i, "target", $"is also deleted by intents[{d}]; editing an element in the same batch that deletes it is contradictory."));
            if (it.Action == Actions.SetParameter)
            {
                var pk = $"{k}|{it.Scope ?? Scopes.Instance}|{it.Parameter}|{it.ParameterGuid}|{it.Builtin}";
                if (seenParams.TryGetValue(pk, out var first))
                    issues.Add(new(i, "parameter", $"is set twice on the same element (also intents[{first}]); keep one."));
                else seenParams[pk] = i;
            }
            if (it.Action == Actions.RenameElement)
            {
                if (seenRenames.TryGetValue(k, out var first))
                    issues.Add(new(i, "target", $"is renamed twice (also intents[{first}])."));
                else seenRenames[k] = i;
            }
        }
    }
}
