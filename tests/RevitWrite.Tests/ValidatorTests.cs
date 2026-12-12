using System.Text.Json;
using RevitWrite.Protocol;

namespace RevitWrite.Tests;

public class ValidatorTests
{
    private static IntentBatch Parse(string json) => Json.Deserialize<IntentBatch>(json);

    private static IReadOnlyList<ValidationIssue> Issues(string json) => IntentValidator.Validate(Parse(json));

    private const string Door = "\"target\": {\"unique_id\": \"abc-123\"}, \"reason\": \"Part B: FD30 required on this door\"";

    private static string Batch(params string[] intents) =>
        $$"""{"job": "fix doors", "document": "105428-Model", "intents": [{{string.Join(",", intents)}}]}""";

    [Fact]
    public void A_well_formed_batch_has_no_issues()
    {
        var issues = Issues(Batch(
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Fire Rating", "value": "FD30", "expect": ""}""",
            $$"""{"action": "set_parameter", {{Door}}, "builtin": "DOOR_WIDTH", "scope": "type", "value": 926, "unit": "mm", "expect": 900}""",
            """{"action": "move_element", "target": {"id": 42}, "reason": "clear the escape route", "delta_mm": [0, 150, 0]}""",
            """{"action": "rename_element", "target": {"id": 43}, "reason": "naming standard", "name": "D-01"}""",
            """{"action": "comment", "reason": "door 44 needs a site check"}"""));
        Assert.Empty(issues);
    }

    [Fact]
    public void Job_and_document_are_required()
    {
        var issues = Issues("""{"intents": [{"action": "comment", "reason": "note"}]}""");
        Assert.Contains(issues, i => i.Field == "job");
        Assert.Contains(issues, i => i.Field == "document");
    }

    [Fact]
    public void Empty_batches_are_refused() =>
        Assert.Contains(Issues("""{"job": "j", "document": "d", "intents": []}"""), i => i.Field == "intents");

    [Fact]
    public void Unknown_actions_are_refused() =>
        Assert.Contains(Issues(Batch($$"""{"action": "purge", {{Door}}}""")), i => i.Field == "action");

    [Fact]
    public void Every_intent_needs_a_reason() =>
        Assert.Contains(Issues(Batch("""{"action": "delete_element", "target": {"id": 5}, "reason": ""}""")), i => i.Field == "reason");

    [Fact]
    public void Edits_need_a_target() =>
        Assert.Contains(Issues(Batch("""{"action": "delete_element", "reason": "duplicate element"}""")), i => i.Field == "target");

    [Fact]
    public void Exactly_one_parameter_selector() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Width", "builtin": "DOOR_WIDTH", "value_mm": 926}""")),
            i => i.Field == "parameter");

    [Fact]
    public void Parameter_guid_must_be_a_guid() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter_guid": "nope", "value": "x"}""")),
            i => i.Field == "parameter_guid");

    [Fact]
    public void Value_and_value_mm_are_exclusive() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Width", "value": 926, "unit": "mm", "value_mm": 926}""")),
            i => i.Field == "value");

    [Fact]
    public void Value_mm_takes_no_unit() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Width", "value_mm": 926, "unit": "m"}""")),
            i => i.Field == "unit");

    [Fact]
    public void Unknown_units_are_refused() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Width", "value": 3, "unit": "feet"}""")),
            i => i.Field == "unit");

    [Fact]
    public void Forge_units_are_accepted() =>
        Assert.Empty(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Flow", "value": 3, "unit": "forge:autodesk.unit.unit:litersPerSecond-1.0.1"}""")));

    [Fact]
    public void Text_values_take_no_unit() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "D1", "unit": "mm"}""")),
            i => i.Field == "unit");

    [Fact]
    public void Objects_are_not_values() =>
        Assert.Contains(Issues(Batch($$$"""{"action": "set_parameter", {{{Door}}}, "parameter": "Mark", "value": {"a": 1}}""")),
            i => i.Field == "value");

    [Fact]
    public void Scope_must_be_instance_or_type() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "x", "scope": "family"}""")),
            i => i.Field == "scope");

    [Fact]
    public void Expect_unit_without_expect_is_a_mistake() =>
        Assert.Contains(Issues(Batch($$"""{"action": "set_parameter", {{Door}}, "parameter": "Width", "value_mm": 926, "expect_unit": "mm"}""")),
            i => i.Field == "expect_unit");

    [Theory]
    [InlineData("[0, 0, 0]")]
    [InlineData("[1, 2]")]
    [InlineData("[2000000, 0, 0]")]
    public void Bad_moves_are_refused(string delta) =>
        Assert.Contains(Issues(Batch($$"""{"action": "move_element", {{Door}}, "delta_mm": {{delta}}}""")), i => i.Field == "delta_mm");

    [Fact]
    public void Rename_with_stray_whitespace_is_flagged() =>
        Assert.Contains(Issues(Batch($$"""{"action": "rename_element", {{Door}}, "name": " D-01"}""")), i => i.Field == "name");

    [Fact]
    public void Fields_from_another_action_are_flagged() =>
        Assert.Contains(Issues(Batch($$"""{"action": "delete_element", {{Door}}, "delta_mm": [1, 0, 0]}""")), i => i.Field == "delta_mm");

    [Fact]
    public void Editing_an_element_the_batch_deletes_is_contradictory()
    {
        var issues = Issues(Batch(
            $$"""{"action": "delete_element", {{Door}}}""",
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "D1"}"""));
        Assert.Contains(issues, i => i.Index == 1 && i.Field == "target");
    }

    [Fact]
    public void Setting_the_same_parameter_twice_is_refused()
    {
        var issues = Issues(Batch(
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "D1"}""",
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "D2"}"""));
        Assert.Contains(issues, i => i.Index == 1 && i.Field == "parameter");
    }

    [Fact]
    public void Same_name_on_instance_and_type_is_not_a_duplicate() =>
        Assert.Empty(Issues(Batch(
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "value": "D1"}""",
            $$"""{"action": "set_parameter", {{Door}}, "parameter": "Mark", "scope": "type", "value": "D"}""")));

    [Fact]
    public void Unknown_fields_are_named_not_ignored()
    {
        var issues = Issues(Batch("""{"action": "comment", "reason": "note", "valu": 3, "target": {"uid": "x"}}"""));
        Assert.Contains(issues, i => i.Index == 0 && i.Field == "valu");
        Assert.Contains(issues, i => i.Index == 0 && i.Field == "target.uid");
        Assert.Contains(Issues("""{"job": "j", "document": "d", "atomc": false, "intents": [{"action": "comment", "reason": "note"}]}"""),
            i => i.Field == "atomc");
    }

    [Fact]
    public void A_v1_intents_file_reads_unchanged_once_it_names_its_model()
    {
        // Shape of compliance-check/revit-local/intents-schema.json (v1), plus the now-required document.
        var v1 = """
        {
          "job": "105428 fire doors",
          "finding_register": "findings-390002-C03-full.json",
          "document": "105428-HLN-ZZ-XX-M3-A-0001",
          "intents": [
            {"action": "set_parameter", "target": {"id": 1234, "unique_id": "u-1"}, "parameter": "Fire Rating", "value": "FD30", "reason": "Part B 3.x"},
            {"action": "set_parameter", "target": {"unique_id": "u-2"}, "parameter": "Width", "value_mm": 926, "reason": "Part M clear width"},
            {"action": "move_element", "target": {"unique_id": "u-3"}, "delta_mm": [0, 100, 0], "reason": "clearance"},
            {"action": "delete_element", "target": {"unique_id": "u-4"}, "reason": "duplicate"},
            {"action": "rename_element", "target": {"unique_id": "u-5"}, "name": "D-05", "reason": "naming"},
            {"action": "comment", "target": {"unique_id": "u-6"}, "reason": "check on site"}
          ]
        }
        """;
        Assert.Empty(IntentValidator.Validate(Parse(v1)));
    }
}

public class ExampleTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RevitWriteMcp.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    [Fact]
    public void Every_example_batch_is_valid()
    {
        var files = Directory.GetFiles(Path.Combine(RepoRoot(), "examples"), "*.json");
        Assert.NotEmpty(files);
        foreach (var file in files)
            Assert.Empty(IntentValidator.Validate(Json.Deserialize<IntentBatch>(File.ReadAllText(file))));
    }
}
