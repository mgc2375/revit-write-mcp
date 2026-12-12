# Working in revit-write-mcp

- C# only. `RevitWrite.Protocol` (net8.0, no Revit refs) is shared by `RevitWrite.McpServer`
  (net8.0 exe) and `RevitWrite.Addin` (net8.0-windows for Revit 2025/2026, net10.0-windows
  for 2027; `-p:RevitVersion=`).
- Build and test anywhere: `dotnet build RevitWriteMcp.sln -c Release && dotnet test tests/RevitWrite.Tests`.
  The add-in can't be run off Windows/Revit; say so rather than claim it was tested.
- Accuracy rules: never round numbers through `AsValueString()`, never infer type vs instance,
  never apply anything that wasn't previewed and approved, refuse rather than guess.
- When the intent format changes, update `IntentValidator`, `schema/intents-v2.schema.json`,
  the batch description in `Tools.cs`, `examples/`, and the README together.
- Revit API calls only on Revit's thread (via `Dispatcher`); the socket threads must not touch it.
