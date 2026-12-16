using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using RevitWrite.Protocol;

namespace RevitWrite.McpServer;

[McpServerToolType]
public static class Tools
{
    [McpServerTool(Name = "revit_status", ReadOnly = true, Idempotent = true)]
    [Description("Which Revit is connected, the active model (title, path, central path, workshared, read-only, change count), " +
                 "other open models, previews waiting, and the newest change manifests. Call this first.")]
    public static Task<string> Status(RevitClient revit, CancellationToken ct) =>
        Call(revit, Methods.Status, null, ct);

    [McpServerTool(Name = "revit_find_elements", ReadOnly = true, Idempotent = true)]
    [Description("List elements of one category in the active model: id, unique_id, name, family, type, level (and elevation_mm for Levels). Paginated.")]
    public static Task<string> FindElements(
        RevitClient revit,
        [Description("BuiltInCategory name without OST_, e.g. Doors, Walls, Rooms, Windows, StructuralColumns, GenericModel.")] string category,
        [Description("Optional: only elements whose name or type name contains this text (case-insensitive).")] string? name_contains = null,
        [Description("Page size, 1-500 (default 50).")] int limit = 50,
        [Description("Skip this many matches (for paging).")] int offset = 0,
        [Description("true to list element types (e.g. door types) instead of placed elements.")] bool types = false,
        CancellationToken ct = default) =>
        Call(revit, Methods.FindElements, new JsonObject
        {
            ["category"] = category, ["name_contains"] = name_contains, ["limit"] = limit, ["offset"] = offset, ["types"] = types,
        }, ct);

    [McpServerTool(Name = "revit_get_element", ReadOnly = true, Idempotent = true)]
    [Description("Everything about one element: location, pinned, worksharing state, and every instance and type parameter with " +
                 "its builtin name or shared GUID, read-only flag, exact value and unit (lengths mm, areas m2, volumes m3, angles deg, " +
                 "converted from Revit's internal units, never rounded to display settings) and the display text; parameters that point at " +
                 "other elements give {id, unique_id, name}; valid_types lists the types change_type can switch it to. " +
                 "Read an element with this before proposing any change to it, and copy exact values into 'expect'.")]
    public static Task<string> GetElement(
        RevitClient revit,
        [Description("The element's UniqueId (preferred).")] string? unique_id = null,
        [Description("The element's numeric id.")] long? id = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(unique_id) && id is null)
            return Task.FromResult("Error: give unique_id or id.");
        return Call(revit, Methods.GetElement, new JsonObject { ["unique_id"] = unique_id, ["id"] = id }, ct);
    }

    [McpServerTool(Name = "revit_validate_intents", ReadOnly = true, Idempotent = true)]
    [Description("Check a batch of intents offline, without Revit: required fields, value forms, units, contradictions " +
                 "(e.g. editing an element the same batch deletes). Preview runs this too.")]
    public static string Validate([Description(BatchDescription)] IntentBatch batch)
    {
        var issues = IntentValidator.Validate(batch);
        return issues.Count == 0
            ? "Valid: no problems found offline. Preview it to check it against the model."
            : $"{issues.Count} problem(s):\n" + string.Join("\n", issues.Select(i => "- " + i));
    }

    [McpServerTool(Name = "revit_preview_intents", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("Dry-run a batch against the open model: every intent is carried out and checked, then the whole thing is " +
                 "rolled back, so NOTHING is changed. Returns per-intent before/requested/actual, warnings Revit raised, elements a " +
                 "delete would take with it, instance counts for type edits, and a preview_id for revit_apply_intents. " +
                 "Show the user the summary before applying.")]
    public static async Task<string> Preview(
        RevitClient revit,
        [Description(BatchDescription)] IntentBatch? batch = null,
        [Description("Alternatively, the path of a JSON file holding the batch (e.g. an intents.json from the compliance pipeline).")] string? batch_path = null,
        CancellationToken ct = default)
    {
        if ((batch is null) == string.IsNullOrWhiteSpace(batch_path))
            return "Error: give exactly one of batch or batch_path.";
        if (batch is null)
        {
            try { batch = Json.Deserialize<IntentBatch>(await File.ReadAllTextAsync(batch_path!, ct)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return $"Error: could not read a batch from {batch_path}: {ex.Message}";
            }
        }
        var issues = IntentValidator.Validate(batch);
        if (issues.Count > 0)
            return $"Not sent to Revit: {issues.Count} problem(s) in the batch:\n" + string.Join("\n", issues.Select(i => "- " + i));
        return await Call(revit, Methods.PreviewIntents,
            new JsonObject { ["batch"] = JsonSerializer.SerializeToNode(batch, Json.Options) }, ct);
    }

    [McpServerTool(Name = "revit_apply_intents", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("Apply a previewed batch. Revit shows the person at the computer the full list of changes and they click Apply " +
                 "or Reject; this call waits for them (up to 30 minutes). Applies exactly what was previewed, only if the model has " +
                 "not changed since; re-checks every change and keeps nothing that comes out differently. Everything is one undo " +
                 "step, and a manifest is written. Only call after the user has seen the preview and asked to apply. Report the " +
                 "outcome exactly as returned: never say changes were made unless outcome is 'applied' or 'partially_applied'.")]
    public static Task<string> Apply(
        RevitClient revit,
        [Description("The preview_id from revit_preview_intents.")] string preview_id,
        CancellationToken ct = default) =>
        Call(revit, Methods.ApplyIntents, new JsonObject { ["preview_id"] = preview_id }, ct);

    private const string BatchDescription =
        "The batch: {job, document (model title or path - required), finding_register?, atomic? (default true: all or nothing), intents: [...]}. " +
        "Each intent has action (set_parameter | move_element | delete_element | rename_element | change_type | place_family | comment), " +
        "target {unique_id (preferred) or id} (not for place_family), and reason (cite the finding). " +
        "set_parameter: one of parameter (name) / parameter_guid / builtin; scope 'instance' (default) or 'type' (changes every instance - " +
        "say so to the user); exactly one of: value (string for text, number for numbers, true/false for Yes/No) with unit for measurable " +
        "numbers (mm, cm, m, mm2, m2, mm3, m3, deg, rad, percent, none, internal); value_mm; or value_element for a parameter that points at " +
        "another element (level, material, phase): {unique_id} | {id} | {name, kind?: level|material|phase} | {none: true}. Optional guard: " +
        "expect (+ expect_unit) = the value you read, or expect_element for element references, so a model that changed since is refused. " +
        "move_element: delta_mm [x,y,z]. rename_element: name. change_type: type {unique_id} or {name, family?} - one of the element's " +
        "valid_types from revit_get_element; optional expect_element = the current type. place_family (creates an element, no target): " +
        "type {unique_id} or {name, family?} (a loaded family type), level {unique_id} or {name}, location_mm [x,y] in the project's internal " +
        "coordinates, offset_mm? above the level, host? {unique_id} (wall for a door/window; the point must be on the host; no rotation, no " +
        "offset_mm), rotation_deg? about the vertical, set? [{parameter|parameter_guid|builtin, value|value_mm|value_element, unit?}] instance " +
        "parameters for the new element. allow_pinned: true to move, delete or change the type of a pinned element.";

    private static async Task<string> Call(RevitClient revit, string method, JsonObject? parameters, CancellationToken ct)
    {
        try
        {
            var (response, note) = await revit.CallAsync(method, parameters, ct);
            var prefix = note is null ? "" : $"Note: {note}\n";
            if (response.Ok)
                return prefix + (response.Result?.ToJsonString(Json.Indented) ?? "{}");
            var error = response.Error!;
            var detail = error.Detail is null ? "" : "\n" + error.Detail.ToJsonString(Json.Indented);
            return $"{prefix}Error ({error.Code}): {error.Message}{detail}";
        }
        catch (RevitUnavailableException ex)
        {
            return "Error: " + ex.Message;
        }
    }
}
