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
    /// <summary>10 km from the internal origin. Further out is almost certainly a units or coordinate-system mistake.</summary>
    public const double MaxCoordinateMm = 10_000_000;

    private const string IntentFields =
        "action, target, reason, parameter, parameter_guid, builtin, scope, value, unit, value_mm, value_element, " +
        "expect, expect_unit, expect_element, delta_mm, name, type, level, location_mm, offset_mm, host, rotation_deg, set, allow_pinned";

    /// <summary>Which actions each optional field belongs to.</summary>
    private static readonly (string Field, Func<Intent, bool> Present, string[] Actions)[] FieldOwners =
    {
        ("parameter", i => i.Parameter is not null, new[] { Actions.SetParameter }),
        ("parameter_guid", i => i.ParameterGuid is not null, new[] { Actions.SetParameter }),
        ("builtin", i => i.Builtin is not null, new[] { Actions.SetParameter }),
        ("scope", i => i.Scope is not null, new[] { Actions.SetParameter }),
        ("value", i => i.Value is not null, new[] { Actions.SetParameter }),
        ("value_mm", i => i.ValueMm is not null, new[] { Actions.SetParameter }),
        ("unit", i => i.Unit is not null, new[] { Actions.SetParameter }),
        ("value_element", i => i.ValueElement is not null, new[] { Actions.SetParameter }),
        ("expect", i => i.Expect is not null, new[] { Actions.SetParameter }),
        ("expect_unit", i => i.ExpectUnit is not null, new[] { Actions.SetParameter }),
        ("expect_element", i => i.ExpectElement is not null, new[] { Actions.SetParameter, Actions.ChangeType }),
        ("delta_mm", i => i.DeltaMm is not null, new[] { Actions.MoveElement }),
        ("name", i => i.Name is not null, new[] { Actions.RenameElement }),
        ("type", i => i.Type is not null, new[] { Actions.ChangeType, Actions.PlaceFamily }),
        ("level", i => i.Level is not null, new[] { Actions.PlaceFamily }),
        ("location_mm", i => i.LocationMm is not null, new[] { Actions.PlaceFamily }),
        ("offset_mm", i => i.OffsetMm is not null, new[] { Actions.PlaceFamily }),
        ("host", i => i.Host is not null, new[] { Actions.PlaceFamily }),
        ("rotation_deg", i => i.RotationDeg is not null, new[] { Actions.PlaceFamily }),
        ("set", i => i.Set is not null, new[] { Actions.PlaceFamily }),
        ("allow_pinned", i => i.AllowPinned, new[] { Actions.MoveElement, Actions.DeleteElement, Actions.ChangeType }),
    };

    private enum RefUse { ValueElement, Type, Level, Host }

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
        Unknown(i, "", intent.UnknownFields, IntentFields, issues);
        Unknown(i, "target.", intent.Target?.UnknownFields, "id, unique_id", issues);

        if (!Actions.All.Contains(intent.Action ?? ""))
        {
            issues.Add(new(i, "action", $"'{intent.Action}' is not one of: {string.Join(", ", Actions.All)}."));
            return;
        }
        if (string.IsNullOrWhiteSpace(intent.Reason) || intent.Reason.Trim().Length < 3)
            issues.Add(new(i, "reason", "required: why this edit is proposed (cite the finding)."));

        if (intent.Action == Actions.PlaceFamily)
        {
            if (intent.Target is not null)
                issues.Add(new(i, "target", "does not apply to place_family, which creates a new element; give type, level and location_mm."));
        }
        else if (intent.Action != Actions.Comment)
        {
            var t = intent.Target;
            if (t is null || (string.IsNullOrWhiteSpace(t.UniqueId) && (t.Id is null || t.Id <= 0)))
                issues.Add(new(i, "target", "required: unique_id (preferred) or a positive id."));
        }

        switch (intent.Action)
        {
            case Actions.SetParameter: ValidateSetParameter(i, intent, issues); break;
            case Actions.MoveElement: ValidateMove(i, intent, issues); break;
            case Actions.ChangeType: ValidateChangeType(i, intent, issues); break;
            case Actions.PlaceFamily: ValidatePlace(i, intent, issues); break;
            case Actions.RenameElement:
                if (string.IsNullOrWhiteSpace(intent.Name))
                    issues.Add(new(i, "name", "required for rename_element."));
                else if (intent.Name != intent.Name.Trim())
                    issues.Add(new(i, "name", "has leading or trailing whitespace; is that intended? Trim it."));
                break;
        }

        // Fields that don't belong to the action are a sign the intent was mis-written.
        foreach (var (field, present, owners) in FieldOwners)
            if (present(intent) && !owners.Contains(intent.Action))
                issues.Add(new(i, field, $"does not apply to {intent.Action}."));
    }

    // ------------------------------------------------------------------ set_parameter

    private static void ValidateSetParameter(int i, Intent intent, List<ValidationIssue> issues)
    {
        CheckSelector(i, "", intent.Parameter, intent.ParameterGuid, intent.Builtin, issues);
        if (intent.Scope is not null && intent.Scope != Scopes.Instance && intent.Scope != Scopes.Type)
            issues.Add(new(i, "scope", "must be 'instance' or 'type'."));

        CheckValue(i, "", intent.Value, intent.ValueMm, intent.ValueElement, intent.Unit, issues);

        if (intent.ValueElement is not null)
        {
            if (intent.Expect is not null)
                issues.Add(new(i, "expect", "for an element reference, guard with expect_element instead."));
            if (intent.ExpectUnit is not null)
                issues.Add(new(i, "expect_unit", "does not apply to an element reference."));
            if (intent.ExpectElement is not null)
                CheckRef(i, "expect_element", intent.ExpectElement, RefUse.ValueElement, issues);
            return;
        }

        if (intent.ExpectElement is not null)
            issues.Add(new(i, "expect_element", "only guards element references (with value_element); use expect for other values."));
        if (intent.Expect is not null)
        {
            var expectUnit = intent.ExpectUnit ?? intent.Unit ?? (intent.ValueMm is not null ? "mm" : null);
            CheckValueForm(i, "expect", intent.Expect.Value, expectUnit, "expect_unit", issues);
            if (intent.ExpectUnit is not null && !UnitNames.IsKnown(intent.ExpectUnit))
                issues.Add(new(i, "expect_unit", $"'{intent.ExpectUnit}' is not a known unit."));
        }
        else if (intent.ExpectUnit is not null)
            issues.Add(new(i, "expect_unit", "given without expect."));
    }

    private static void CheckSelector(int i, string prefix, string? name, string? guid, string? builtin, List<ValidationIssue> issues)
    {
        var selectors = new[] { name, guid, builtin }.Count(s => !string.IsNullOrWhiteSpace(s));
        if (selectors != 1)
            issues.Add(new(i, prefix + "parameter", "give exactly one of parameter (name), parameter_guid or builtin."));
        if (guid is not null && !Guid.TryParse(guid, out _))
            issues.Add(new(i, prefix + "parameter_guid", $"'{guid}' is not a GUID."));
    }

    /// <summary>One new value: value (+ unit), value_mm, or value_element.</summary>
    private static void CheckValue(int i, string prefix, JsonElement? value, double? valueMm, ElementRef? valueElement, string? unit,
        List<ValidationIssue> issues)
    {
        var forms = (value is not null ? 1 : 0) + (valueMm is not null ? 1 : 0) + (valueElement is not null ? 1 : 0);
        if (forms != 1)
            issues.Add(new(i, prefix + "value", "give exactly one of value, value_mm or value_element."));
        if (valueMm is not null)
        {
            if (unit is not null)
                issues.Add(new(i, prefix + "unit", "value_mm is already in millimetres; drop unit or use value + unit."));
            if (!double.IsFinite(valueMm.Value))
                issues.Add(new(i, prefix + "value_mm", "must be a finite number."));
        }
        if (value is not null)
            CheckValueForm(i, prefix + "value", value.Value, unit, prefix + "unit", issues);
        if (valueElement is not null)
        {
            CheckRef(i, prefix + "value_element", valueElement, RefUse.ValueElement, issues);
            if (unit is not null)
                issues.Add(new(i, prefix + "unit", "an element reference takes no unit."));
        }
        if (unit is not null && !UnitNames.IsKnown(unit))
            issues.Add(new(i, prefix + "unit", $"'{unit}' is not a known unit ({string.Join(", ", UnitNames.Known)}, or forge:<unit type id>)."));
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
                issues.Add(new(i, field, $"must be a string, number or true/false, not {v.ValueKind}. " +
                                         "For a parameter that points at another element, use value_element."));
                break;
        }
    }

    private static void CheckRef(int i, string field, ElementRef r, RefUse use, List<ValidationIssue> issues)
    {
        Unknown(i, field + ".", r.UnknownFields, "unique_id, id, name, family, kind, none", issues);
        var none = r.None == true;
        var ways = (string.IsNullOrWhiteSpace(r.UniqueId) ? 0 : 1) + (r.Id is null ? 0 : 1)
                 + (string.IsNullOrWhiteSpace(r.Name) ? 0 : 1) + (none ? 1 : 0);
        var allowed = use switch
        {
            RefUse.ValueElement => "unique_id, id, name or none",
            RefUse.Host => "unique_id or id",
            _ => "unique_id, id or name",
        };
        if (ways != 1)
            issues.Add(new(i, field, $"give exactly one of {allowed}."));
        if (r.Id is <= 0)
            issues.Add(new(i, field + ".id", "must be positive."));
        if (r.None == false)
            issues.Add(new(i, field + ".none", "only none: true means anything; leave it out otherwise."));
        if (none && use != RefUse.ValueElement)
            issues.Add(new(i, field + ".none", "only an element-valued parameter can be cleared."));
        if (r.Name is not null && use == RefUse.Host)
            issues.Add(new(i, field + ".name", "a host must be given by unique_id or id: names are not unique enough."));
        if (r.Family is not null && (use != RefUse.Type || string.IsNullOrWhiteSpace(r.Name)))
            issues.Add(new(i, field + ".family", "only narrows a type given by name."));
        if (r.Kind is not null)
        {
            if (use != RefUse.ValueElement || string.IsNullOrWhiteSpace(r.Name))
                issues.Add(new(i, field + ".kind", "only applies to a value_element given by name."));
            else if (!ElementKinds.All.Contains(r.Kind))
                issues.Add(new(i, field + ".kind", $"must be one of: {string.Join(", ", ElementKinds.All)}."));
        }
    }

    // ------------------------------------------------------------------ move, change_type, place_family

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

    private static void ValidateChangeType(int i, Intent intent, List<ValidationIssue> issues)
    {
        if (intent.Type is null)
            issues.Add(new(i, "type", "required: the type to change to (unique_id, id, or name with family)."));
        else
            CheckRef(i, "type", intent.Type, RefUse.Type, issues);
        if (intent.ExpectElement is not null)
            CheckRef(i, "expect_element", intent.ExpectElement, RefUse.Type, issues);
    }

    private static void ValidatePlace(int i, Intent intent, List<ValidationIssue> issues)
    {
        if (intent.Type is null)
            issues.Add(new(i, "type", "required: the family type to place (unique_id, id, or name with family)."));
        else
            CheckRef(i, "type", intent.Type, RefUse.Type, issues);

        if (intent.Level is null)
            issues.Add(new(i, "level", "required: the level to place on (unique_id, id or name)."));
        else
            CheckRef(i, "level", intent.Level, RefUse.Level, issues);

        var p = intent.LocationMm;
        if (p is null || p.Length is not (2 or 3))
            issues.Add(new(i, "location_mm", "required: [x, y] (or [x, y, z]) in millimetres, in the project's internal coordinates."));
        else if (p.Any(c => !double.IsFinite(c)))
            issues.Add(new(i, "location_mm", "every component must be a finite number."));
        else if (p.Any(c => Math.Abs(c) > MaxCoordinateMm))
            issues.Add(new(i, "location_mm", $"is more than {MaxCoordinateMm:N0} mm (10 km) from the internal origin; " +
                                             "check the units and that these are internal, not survey, coordinates."));

        if (intent.OffsetMm is { } offset && (!double.IsFinite(offset) || Math.Abs(offset) > MaxMoveMm))
            issues.Add(new(i, "offset_mm", "must be a finite number of millimetres within 1 km."));

        if (intent.Host is not null)
        {
            CheckRef(i, "host", intent.Host, RefUse.Host, issues);
            if (intent.RotationDeg is not null)
                issues.Add(new(i, "rotation_deg", "a hosted element takes its orientation from its host; leave rotation out."));
        }
        if (intent.RotationDeg is { } rotation && !double.IsFinite(rotation))
            issues.Add(new(i, "rotation_deg", "must be a finite number of degrees."));

        if (intent.Set is null) return;
        var seen = new HashSet<string>();
        for (var k = 0; k < intent.Set.Count; k++)
        {
            var s = intent.Set[k];
            var prefix = $"set[{k}].";
            if (s is null) { issues.Add(new(i, prefix, "is null.")); continue; }
            Unknown(i, prefix, s.UnknownFields, "parameter, parameter_guid, builtin, value, unit, value_mm, value_element", issues);
            CheckSelector(i, prefix, s.Parameter, s.ParameterGuid, s.Builtin, issues);
            CheckValue(i, prefix, s.Value, s.ValueMm, s.ValueElement, s.Unit, issues);
            if (!seen.Add($"{s.Parameter}|{s.ParameterGuid}|{s.Builtin}"))
                issues.Add(new(i, prefix + "parameter", "is set twice on the new element; keep one."));
        }
    }

    // ------------------------------------------------------------------ shared

    private static void Unknown(int? i, string prefix, Dictionary<string, JsonElement>? fields, string accepted, List<ValidationIssue> issues)
    {
        if (fields is null) return;
        foreach (var name in fields.Keys)
            issues.Add(new(i, prefix + name, $"is not a field of this format (a typo?). Accepted: {accepted}."));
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
        var seenOnce = new Dictionary<string, int>();
        for (var i = 0; i < intents.Count; i++)
        {
            var it = intents[i];
            if (it is null || it.Action is Actions.Comment or Actions.PlaceFamily || Key(it.Target) is not { } k) continue;
            if (it.Action != Actions.DeleteElement && deleted.TryGetValue(k, out var d))
                issues.Add(new(i, "target", $"is also deleted by intents[{d}]; editing an element in the same batch that deletes it is contradictory."));
            if (it.Action == Actions.SetParameter)
            {
                var pk = $"{k}|{it.Scope ?? Scopes.Instance}|{it.Parameter}|{it.ParameterGuid}|{it.Builtin}";
                if (seenParams.TryGetValue(pk, out var first))
                    issues.Add(new(i, "parameter", $"is set twice on the same element (also intents[{first}]); keep one."));
                else seenParams[pk] = i;
            }
            if (it.Action is Actions.RenameElement or Actions.ChangeType)
            {
                var ok = it.Action + "|" + k;
                if (seenOnce.TryGetValue(ok, out var first))
                    issues.Add(new(i, "target", $"has {it.Action} twice (also intents[{first}])."));
                else seenOnce[ok] = i;
            }
        }
    }
}
