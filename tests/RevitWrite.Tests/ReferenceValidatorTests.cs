using RevitWrite.Protocol;

namespace RevitWrite.Tests;

/// <summary>value_element, change_type and place_family.</summary>
public class ReferenceValidatorTests
{
    private static IReadOnlyList<ValidationIssue> Issues(params string[] intents) =>
        IntentValidator.Validate(Json.Deserialize<IntentBatch>(
            $$"""{"job": "j", "document": "d", "intents": [{{string.Join(",", intents)}}]}"""));

    private const string Col = "\"target\": {\"unique_id\": \"col-1\"}, \"reason\": \"finding 21\"";
    private const string Place = "\"action\": \"place_family\", \"reason\": \"finding 30\", " +
                                 "\"type\": {\"family\": \"Desk\", \"name\": \"1600\"}, \"level\": {\"name\": \"Level 01\"}";

    private static void HasIssue(IReadOnlyList<ValidationIssue> issues, string field) =>
        Assert.True(issues.Any(i => i.Field == field), $"expected an issue on '{field}', got: {string.Join(" | ", issues)}");

    [Fact]
    public void Well_formed_references_types_and_placements_pass()
    {
        var issues = Issues(
            $$$"""{"action": "set_parameter", {{{Col}}}, "builtin": "STRUCTURAL_MATERIAL_PARAM", "value_element": {"name": "Concrete"}, "expect_element": {"name": "Default"}}""",
            $$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "Base Level", "value_element": {"name": "L1", "kind": "level"}}""",
            $$$"""{"action": "set_parameter", "target": {"id": 9}, "reason": "clear it", "parameter": "Phase Demolished", "value_element": {"none": true}}""",
            """{"action": "change_type", "target": {"id": 7}, "reason": "finding 12", "type": {"family": "Single-Flush", "name": "926"}, "expect_element": {"unique_id": "t-1"}}""",
            $$$"""{{{{Place}}}, "location_mm": [100, 200], "offset_mm": 450, "rotation_deg": 90, "set": [{"parameter": "Mark", "value": "FE-1"}, {"builtin": "INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM", "value_element": {"name": "Level 01", "kind": "level"}}]}""",
            $$$"""{{{{Place}}}, "location_mm": [100, 200, 0], "host": {"unique_id": "wall-1"}}""");
        Assert.Empty(issues);
    }

    [Fact]
    public void Set_parameter_takes_exactly_one_value_form()
    {
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "Material", "value": "Concrete", "value_element": {"name": "Concrete"}}"""), "value");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "Material"}"""), "value");
    }

    [Fact]
    public void Element_refs_need_exactly_one_way_in()
    {
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {}}"""), "value_element");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"id": 4, "name": "x"}}"""), "value_element");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"id": -4}}"""), "value_element.id");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"none": false}}"""), "value_element.none");
    }

    [Fact]
    public void Kind_only_with_a_name_and_must_be_known()
    {
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"unique_id": "u", "kind": "level"}}"""), "value_element.kind");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"name": "u", "kind": "wall"}}"""), "value_element.kind");
    }

    [Fact]
    public void Element_values_take_no_unit_and_no_plain_expect()
    {
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"name": "C"}, "unit": "mm"}"""), "unit");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"name": "C"}, "expect": "Default"}"""), "expect");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value": "x", "expect_element": {"name": "C"}}"""), "expect_element");
    }

    [Fact]
    public void An_object_value_points_to_value_element()
    {
        var issues = Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value": {"name": "Concrete"}}""");
        Assert.Contains(issues, i => i.Field == "value" && i.Message.Contains("value_element"));
    }

    [Fact]
    public void Change_type_needs_a_type_and_a_target()
    {
        HasIssue(Issues("""{"action": "change_type", "target": {"id": 7}, "reason": "finding 12"}"""), "type");
        HasIssue(Issues("""{"action": "change_type", "reason": "finding 12", "type": {"name": "926"}}"""), "target");
        HasIssue(Issues("""{"action": "change_type", "target": {"id": 7}, "reason": "finding 12", "type": {"none": true}}"""), "type.none");
        HasIssue(Issues("""{"action": "change_type", "target": {"id": 7}, "reason": "finding 12", "type": {"unique_id": "t", "family": "F"}}"""), "type.family");
    }

    [Fact]
    public void Change_type_twice_on_one_element_conflicts() =>
        HasIssue(Issues(
            """{"action": "change_type", "target": {"id": 7}, "reason": "finding 12", "type": {"name": "A"}}""",
            """{"action": "change_type", "target": {"id": 7}, "reason": "finding 12", "type": {"name": "B"}}"""), "target");

    [Fact]
    public void Place_family_needs_type_level_and_location_and_no_target()
    {
        HasIssue(Issues("""{"action": "place_family", "reason": "finding 30", "location_mm": [0, 0]}"""), "type");
        HasIssue(Issues("""{"action": "place_family", "reason": "finding 30", "location_mm": [0, 0]}"""), "level");
        HasIssue(Issues($$$"""{{{{Place}}}}"""), "location_mm");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [1]}"""), "location_mm");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "target": {"id": 5}}"""), "target");
    }

    [Fact]
    public void Place_family_catches_unit_mistakes() =>
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [50000000, 0]}"""), "location_mm");

    [Fact]
    public void Hosts_are_by_id_only_and_hosted_elements_do_not_rotate()
    {
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "host": {"name": "Wall 1"}}"""), "host.name");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "host": {"id": 5}, "rotation_deg": 90}"""), "rotation_deg");
    }

    [Fact]
    public void Levels_cannot_be_none() =>
        HasIssue(Issues("""{"action": "place_family", "reason": "finding 30", "type": {"name": "x"}, "level": {"none": true}, "location_mm": [0, 0]}"""), "level.none");

    [Fact]
    public void Initial_parameters_are_checked_like_set_parameter()
    {
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "set": [{"value": "x"}]}"""), "set[0].parameter");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "set": [{"parameter": "Mark"}]}"""), "set[0].value");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "set": [{"parameter": "Mark", "value": "a"}, {"parameter": "Mark", "value": "b"}]}"""), "set[1].parameter");
        HasIssue(Issues($$$"""{{{{Place}}}, "location_mm": [0, 0], "set": [{"parameter": "Mark", "valu": "a"}]}"""), "set[0].valu");
    }

    [Fact]
    public void Placement_fields_do_not_belong_to_other_actions()
    {
        HasIssue(Issues("""{"action": "move_element", "target": {"id": 4}, "reason": "clear route", "delta_mm": [1, 0, 0], "level": {"name": "L1"}}"""), "level");
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "Mark", "value": "x", "type": {"name": "A"}}"""), "type");
    }

    [Fact]
    public void Typos_inside_refs_are_named() =>
        HasIssue(Issues($$$"""{"action": "set_parameter", {{{Col}}}, "parameter": "M", "value_element": {"nmae": "Concrete"}}"""), "value_element.nmae");
}
