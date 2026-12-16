using System.Text.Json;
using System.Text.Json.Serialization;

namespace RevitWrite.Protocol;

/// <summary>
/// A batch of proposed edits. Superset of the compliance-check repo's
/// "HLN Revit edit intents v1" (revit-local/intents-schema.json): every v1 field keeps
/// its meaning, and v2 adds the fields that make an edit unambiguous
/// (scope, parameter_guid/builtin, unit, expect, document, atomic, allow_pinned),
/// element-valued parameters, change_type and place_family.
/// </summary>
public sealed class IntentBatch
{
    /// <summary>Optional schema marker, e.g. "revit-write/intents-v2". Informational.</summary>
    public string? Schema { get; set; }

    /// <summary>Short job name, shown in the approval dialog, the undo history and the manifest.</summary>
    public string Job { get; set; } = "";

    /// <summary>Optional reference to the findings these edits answer.</summary>
    public string? FindingRegister { get; set; }

    /// <summary>
    /// The model these edits are for: its title (e.g. "105428-HLN-ZZ-XX-M3-A-0001") or full path.
    /// Required: an edit meant for one model must never land in another that happens to be active.
    /// </summary>
    public string? Document { get; set; }

    /// <summary>
    /// true (default): if any intent fails, or comes out differently from the preview,
    /// nothing is kept. false: failed intents are skipped and the rest are kept.
    /// </summary>
    public bool Atomic { get; set; } = true;

    public List<Intent> Intents { get; set; } = new();

    /// <summary>Fields this format does not have (usually a typo). Captured so the validator can name them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class Intent
{
    /// <summary>set_parameter | move_element | delete_element | rename_element | change_type | place_family | comment</summary>
    public string Action { get; set; } = "";

    /// <summary>The existing element to edit. Not used by place_family, which makes a new one.</summary>
    public IntentTarget? Target { get; set; }

    // ---- set_parameter: which parameter (exactly one of these three) ----
    /// <summary>The parameter's name as displayed. Refused if the name is ambiguous on the element.</summary>
    public string? Parameter { get; set; }
    /// <summary>A shared parameter's GUID: exact, survives renames.</summary>
    public string? ParameterGuid { get; set; }
    /// <summary>A BuiltInParameter name, e.g. "DOOR_WIDTH" or "ALL_MODEL_INSTANCE_COMMENTS".</summary>
    public string? Builtin { get; set; }

    /// <summary>
    /// "instance" (default) or "type". Never inferred: a type edit changes every instance
    /// of that type, so it has to be asked for explicitly.
    /// </summary>
    public string? Scope { get; set; }

    // ---- set_parameter: the new value (exactly one of value, value_mm, value_element) ----
    /// <summary>New value: string for text, number for numbers, true/false for Yes/No.</summary>
    public JsonElement? Value { get; set; }
    /// <summary>
    /// Unit of a numeric value: mm, cm, m, mm2, m2, mm3, m3, deg, rad, percent, none,
    /// internal (Revit internal units, i.e. feet), or "forge:&lt;unit type id&gt;".
    /// Required for any measurable number.
    /// </summary>
    public string? Unit { get; set; }
    /// <summary>v1 shorthand for value + unit "mm".</summary>
    public double? ValueMm { get; set; }
    /// <summary>
    /// For parameters that point at another element (a level, material, phase...): which element.
    /// {"none": true} clears it.
    /// </summary>
    public ElementRef? ValueElement { get; set; }

    /// <summary>
    /// Optional guard: the value the parameter must currently have, in the same form as
    /// value/unit. If the model has changed since it was read, the intent is refused
    /// instead of overwriting something nobody looked at.
    /// </summary>
    public JsonElement? Expect { get; set; }
    /// <summary>Unit for a numeric expect. Defaults to the intent's unit.</summary>
    public string? ExpectUnit { get; set; }
    /// <summary>
    /// Guard for element references: with value_element, the element the parameter must point at
    /// now; with change_type, the type the element must have now.
    /// </summary>
    public ElementRef? ExpectElement { get; set; }

    // ---- move_element ----
    /// <summary>Translation [x, y, z] in millimetres.</summary>
    public double[]? DeltaMm { get; set; }

    // ---- rename_element ----
    public string? Name { get; set; }

    // ---- change_type and place_family ----
    /// <summary>The element type (family type) to change to, or to place.</summary>
    public ElementRef? Type { get; set; }

    // ---- place_family ----
    /// <summary>The level the new instance is placed on. Required.</summary>
    public ElementRef? Level { get; set; }
    /// <summary>
    /// Insertion point [x, y] or [x, y, z] in millimetres, in the project's internal coordinates
    /// (the coordinates revit_get_element reports). z is ignored; height comes from level + offset_mm.
    /// </summary>
    public double[]? LocationMm { get; set; }
    /// <summary>Height above the level, in millimetres. Default 0.</summary>
    public double? OffsetMm { get; set; }
    /// <summary>For hosted families (doors, windows): the host element, e.g. the wall.</summary>
    public ElementRef? Host { get; set; }
    /// <summary>Rotation about the vertical axis through the insertion point, in degrees. Not for hosted families.</summary>
    public double? RotationDeg { get; set; }
    /// <summary>Instance parameters to set on the new element, checked like set_parameter.</summary>
    public List<InitialParameter>? Set { get; set; }

    /// <summary>Why this edit is proposed. Shown to the reviewer and kept in the manifest.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Pinned elements are refused unless this is true.</summary>
    public bool AllowPinned { get; set; }

    /// <summary>Fields this format does not have (usually a typo). Captured so the validator can name them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

public sealed class IntentTarget
{
    public long? Id { get; set; }
    /// <summary>Preferred: survives across sessions and synchronisation, unlike the numeric id.</summary>
    public string? UniqueId { get; set; }

    /// <summary>Fields this format does not have (usually a typo). Captured so the validator can name them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public override string ToString() =>
        UniqueId is { Length: > 0 } ? $"unique_id {UniqueId}" : $"id {Id}";
}

/// <summary>
/// Points at an existing element other than the target: a level, a material, a family type, a host.
/// Exactly one of unique_id, id, name (or none, where clearing is allowed). A name must match
/// exactly one element of the expected kind; anything else is refused, never guessed.
/// </summary>
public sealed class ElementRef
{
    public string? UniqueId { get; set; }
    public long? Id { get; set; }
    /// <summary>Exact name (case-sensitive).</summary>
    public string? Name { get; set; }
    /// <summary>For a type given by name: its family name, to tell apart same-named types in different families.</summary>
    public string? Family { get; set; }
    /// <summary>
    /// For value_element by name, when the parameter does not say what it points at: level, material or phase.
    /// </summary>
    public string? Kind { get; set; }
    /// <summary>true clears an element-valued parameter (sets it to none).</summary>
    public bool? None { get; set; }

    /// <summary>Fields this format does not have (usually a typo). Captured so the validator can name them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    public override string ToString() =>
        None == true ? "none" :
        UniqueId is { Length: > 0 } ? $"unique_id {UniqueId}" :
        Id is not null ? $"id {Id}" :
        Family is { Length: > 0 } ? $"'{Family}: {Name}'" : $"'{Name}'";
}

/// <summary>An instance parameter to set on an element place_family creates.</summary>
public sealed class InitialParameter
{
    public string? Parameter { get; set; }
    public string? ParameterGuid { get; set; }
    public string? Builtin { get; set; }
    public JsonElement? Value { get; set; }
    public string? Unit { get; set; }
    public double? ValueMm { get; set; }
    public ElementRef? ValueElement { get; set; }

    /// <summary>Fields this format does not have (usually a typo). Captured so the validator can name them.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? UnknownFields { get; set; }

    /// <summary>The same parameter and value as a set_parameter intent, so one code path checks both.</summary>
    public Intent AsIntent(string reason) => new()
    {
        Action = Actions.SetParameter,
        Parameter = Parameter, ParameterGuid = ParameterGuid, Builtin = Builtin,
        Scope = Scopes.Instance,
        Value = Value, Unit = Unit, ValueMm = ValueMm, ValueElement = ValueElement,
        Reason = reason,
    };
}

public static class Actions
{
    public const string SetParameter = "set_parameter";
    public const string MoveElement = "move_element";
    public const string DeleteElement = "delete_element";
    public const string RenameElement = "rename_element";
    public const string ChangeType = "change_type";
    public const string PlaceFamily = "place_family";
    public const string Comment = "comment";

    public static readonly IReadOnlySet<string> All = new HashSet<string>
        { SetParameter, MoveElement, DeleteElement, RenameElement, ChangeType, PlaceFamily, Comment };
}

public static class Scopes
{
    public const string Instance = "instance";
    public const string Type = "type";
}

/// <summary>What a value_element given by name may be looked up as.</summary>
public static class ElementKinds
{
    public const string Level = "level";
    public const string Material = "material";
    public const string Phase = "phase";

    public static readonly IReadOnlySet<string> All = new HashSet<string> { Level, Material, Phase };
}
