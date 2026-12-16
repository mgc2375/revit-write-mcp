using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RevitWrite.McpServer;
using RevitWrite.Protocol;

var builder = Host.CreateApplicationBuilder(args);

// stdout carries the MCP protocol; every log line must go to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton<RevitClient>();
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "revit-write", Version = typeof(RevitClient).Assembly.GetName().Version?.ToString() ?? "0.1.0" };
        options.ServerInstructions = ServerText.Instructions;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(Tools).Assembly, Json.Options);

await builder.Build().RunAsync();

internal static class ServerText
{
    public const string Instructions = """
        revit-write makes reviewed, verified edits to the model open in the user's Revit. Accuracy comes first.

        Workflow - always in this order:
        1. revit_status: confirm which model is active.
        2. Read before you write: revit_find_elements, then revit_get_element for every element you will change.
           Use the exact values it returns (value + unit); the display text is rounded to the project's settings.
        3. Draft one batch: document = the model's title, a reason on every intent citing the finding, targets by
           unique_id, and expect = the value you read, so a model that has changed since is refused, not overwritten.
           Prefer instance edits. Use scope "type" only when the user wants every instance changed, and say how many.
        4. revit_preview_intents: nothing is changed. Show the user what will change, including warnings, dependents a
           delete takes with it, and type edits. Fix and preview again if anything failed.
        5. Only when the user asks: revit_apply_intents with the preview_id. The person in Revit approves or rejects.
        6. Report the outcome exactly as returned, with the manifest path. Never say something changed unless the
           outcome is "applied" or "partially_applied". Everything applied is one undo step in Revit.

        Never guess units: send numbers with a unit (mm, m2, deg ...) or as value_mm.
        Parameters that point at other elements (levels, materials, phases) take value_element, never a raw number;
        read the current target from get_element and guard with expect_element.
        change_type: pick the new type from get_element's valid_types. place_family: find the type with
        find_elements (types: true), the level with find_elements (category Levels, which gives elevation_mm),
        and give the location in the model's internal coordinates (what get_element's location reports).
        A placed element's id only exists after apply: read created from the apply result.
        
        """;
}
