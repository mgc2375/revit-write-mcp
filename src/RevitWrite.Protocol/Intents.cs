using System.Text.Json;
using System.Text.Json.Serialization;

namespace RevitWrite.Protocol;

/// <summary>
/// A batch of proposed edits. Superset of the compliance-check repo's
/// "HLN Revit edit intents v1" (revit-local/intents-schema.json): every v1 field keeps
/// its meaning, and v2 adds the fields that make an edit unambiguous
/// (scope, parameter_guid/builtin, unit, expect, document, atomic, allow_pinned).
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
    /// <summary>set_parameter | move_element | delete_element | rename_element | comment</summary>
    public string Action { get; set; } = "";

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

    // ---- set_parameter: the new value ----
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
    /// Optional guard: the value the parameter must currently have, in the same form as
    /// value/unit. If the model has changed since it was read, the intent is refused
    /// instead of overwriting something nobody looked at.
    /// </summary>
    public JsonElement? Expect { get; set; }
    /// <summary>Unit for a numeric expect. Defaults to the intent's unit.</summary>
    public string? ExpectUnit { get; set; }

    // ---- move_element ----
    /// <summary>Translation [x, y, z] in millimetres.</summary>
    public double[]? DeltaMm { get; set; }

    // ---- rename_element ----
    public string? Name { get; set; }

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

public static class Actions
{
    public const string SetParameter = "set_parameter";
    public const string MoveElement = "move_element";
    public const string DeleteElement = "delete_element";
    public const string RenameElement = "rename_element";
    public const string Comment = "comment";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string> { SetParameter, MoveElement, DeleteElement, RenameElement, Comment };
}

public static class Scopes
{
    public const string Instance = "instance";
    public const string Type = "type";
}
