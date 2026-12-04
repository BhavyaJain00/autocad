# Adding a tool

The AI builds in Revit only through the tools of the add-in's `ToolRegistry` (MCP server `revit`; the CLIs see
`mcp__revit__<tool>`). The full tool list, the conventions and who owns which file are in
[docs/DEV-SPEC.md](docs/DEV-SPEC.md). The MCP bridge lists the tools dynamically (`tools.list` over the pipe), so a new
tool needs **no change in the bridge**: build, restart Revit, and every CLI sees it.

Prefer extending an existing general tool (a new `type` for `create_elements`, a new `op` for `modify_elements`, a new
`kind` for `create_views`) over a new tool: fewer tools keep the AI's choices clear. New behaviour of the AI ("tag the
rooms after placing them") usually belongs in the **instructions** (`src/RevitCopilot.Core/Agents/CopilotInstructions.cs`,
or a guide in `DraftingGuides.cs`), not in a tool.

## Where tools live

| File | What |
|---|---|
| `src/RevitCopilot.Plugin/Tools/ToolRegistry.cs` | `ToolSpec`, the registry, `CreateDefault()` (calls one `static partial void AddXxxTools(List<ToolSpec>)` per family, in a fixed order) |
| `src/RevitCopilot.Plugin/Tools/ToolRegistry.<Family>.cs` + `Tools/<Family>/**` | one family each: Model, Edit, Inspect, Views, Accuracy, Learning, Interaction, Recovery, Services |
| `src/RevitCopilot.Plugin/Tools/ToolContext.cs` | what a handler gets (`ToolContext`), plus `RevitUnits` and `RevitIds` |
| `src/RevitCopilot.Plugin/Revit/RevitDispatcher.cs` | the ExternalEvent dispatcher and `WriteScope` (one undo step per call) |
| `src/RevitCopilot.Core/Tools/` | `ToolDefinition`, `ToolRisk`, `Schema`, `JsonSchemaValidator`, `ToolArguments`, `ToolException`, `ToolResult`, `ToolImage` (pure, unit-tested) |
| `src/RevitCopilot.Core/Interaction/BridgeTools.cs`, `Core/Learning/KnowledgeTools.cs` | bridge-only tools (`ask_user`, `update_plan`, `revit_status`, the learning tools), answered by the bridge itself |

Each `ToolRegistry.<Family>.cs` is a `public sealed partial class ToolRegistry` that implements its
`static partial void Add<Family>Tools(List<ToolSpec> tools)`. For a new family, declare another partial method in
`ToolRegistry.cs` and call it from `CreateDefault()`.

A tool that never touches Revit (it only reads or writes the knowledge files) belongs in the **bridge**: in the add-in
every non-Read tool waits its turn in the chats' queue. Bridge tools are listed in `BridgeToolService.ListToolsAsync`,
answered in `CallToolAsync`, and their names go into `BridgeTools.ReservedNames` (the registry refuses reserved names).

## What happens on every call (do not do it yourself)

`PluginPipeHandler` (`src/RevitCopilot.Plugin/Ipc/`) runs each `tools.call`:

1. **Unknown name**: a failed result listing the available tools.
2. **Validation**: the arguments are checked against `InputSchema` (`JsonSchemaValidator`). Invalid arguments never
   reach your handler; the AI gets the errors (`$.items[0].type: must be one of ...`) and fixes the call.
3. **Approval**: `Risk = Destructive` shows the panel's **Approval needed** card first; if the user rejects, the handler
   never runs and the AI is told not to retry. A Write tool that only sometimes needs approval calls
   `ctx.ApproveAsync(title, details, ct)` itself.
4. **Queue**: Read tools run at once; any other risk waits its turn in the chats' queue (one writer at a time) and acts
   on the chat tab's model (`RevitDispatcher.RequireDocument`).
5. **Your handler** runs on a thread-pool thread with a `ToolContext`, the arguments and a cancellation token (Stop in
   the panel, or the bridge abandoning the call).
6. **Errors**: `throw new ToolException("clear, actionable message")` becomes a failed result with that message (for
   problems the AI can fix); `RevitBusyException` becomes the "Revit is busy" error; an
   `Autodesk.Revit.Exceptions.ApplicationException` becomes `Revit error in <tool> (...)`; anything else is logged with
   its stack trace and becomes `Unexpected error in <tool>`.
7. **Revision and log**: the model revision is added to every result; each call is logged in
   `%LOCALAPPDATA%\RevitCopilot\logs\addin.log` (`scripts\copilot-log.ps1` shows it).

## ToolContext in one minute

| Member | Use |
|---|---|
| `ReadAsync(doc => ..., ct)` | Read the chat's model (or the active one) in Revit's API context. |
| `WriteAsync(title, scope => ..., ct)` | Change the model as **one undo step** `AI Copilot: <title>` (TransactionGroup, all or nothing). `scope.Document`, `scope.UiDocument`, `scope.Warnings` (Revit warnings, dismissed and collected), `scope.Checkpoint()` (commit so far, refresh the view, pause in Watch mode, continue in the same undo step: call it after each visible item), `scope.Regenerate()`, `scope.Suspend(action)` (for edit scopes such as `StairsEditScope` that open their own transactions; pass `scope.FailuresPreprocessor`). Revit errors roll everything back and throw `ToolException` with Revit's message. |
| `InvokeAsync(app => ..., ct)` | Anything else in the API context (`UIApplication`: views, selection, UI). |
| `ApproveAsync(title, details, ct)` | Ask the user in the panel; `false` = rejected, cancelled or no panel. Never call it inside the API context. |
| `RevitUnits.ParseLength / ParsePoint / Length / Point / FeetInchText / PointInput` | Lengths and points in and out (Revit's internal unit is the decimal foot). |
| `RevitIds.Text / TryParse / Get` | Element ids as decimal text; `Get(doc, node)` throws a helpful `ToolException` for missing elements. |
| `Log(...)`, `Warn(...)` | `addin.log`, tagged with the tool name and call id. |

Touch Revit objects only inside `ReadAsync` / `WriteAsync` / `InvokeAsync` (the Revit API throws on other threads).
Never block the API context waiting for something that needs it. Never show a dialog; never save, close, open or switch
models; never write files outside `%LOCALAPPDATA%\RevitCopilot` and `Documents\RevitCopilot Exports` (exports need
approval).

## Conventions the AI relies on

- **Names**: `snake_case`, verb first, 2-64 characters. `ask_user`, `update_plan`, `revit_status` and the learning tool
  names are reserved; the registry refuses them and duplicates at start-up.
- **Risk**: `Read` (no change), `Write` (changes the model, no approval), `Destructive` (deletes user work, writes
  files, restores: the panel asks first). Pick the lowest that is true.
- **Schemas**: strict and flat: `Schema.Object(Schema.Req(...), Schema.Opt(...))` sets `additionalProperties: false`.
  Use `Schema.Length` (text with units or a number of inches), `Schema.Point` (`"x,y"` / `"x,y,z"` or an array),
  `Schema.ElementId` / `ElementIds`, `Schema.NameOrId` (types, levels and views by name, case-insensitive, or id),
  `Schema.String(..., enumValues)`, `Schema.Integer`, `Schema.Boolean`, `Schema.Array`. Use only keywords
  `JsonSchemaValidator` supports and avoid allOf/anyOf/oneOf (Codex and Gemini are stricter than Claude).
  `definition.Lint()` must return no problems.
- **Units in and out**: lengths are text with units (`"12'6"`, `"9\""`, bare numbers = inches, `"3500mm"`); points are
  `"x,y"` (x east, y north, z up). Results report lengths with `RevitUnits.Length` (`{ft, ftIn, mm}`) and points with
  `RevitUnits.Point`. Angles in degrees, counter-clockwise from +X.
- **Ids**: decimal text in every result (`RevitIds.Text`); accept a number or text.
- **Results**: `ToolResult.Ok(message, data)` / `ToolResult.Fail(error)`; a short message the AI can act on; ids in
  `CreatedIds` / `ModifiedIds` / `DeletedIds` (`long`); `Warnings` = Revit's warnings (`scope.Warnings`). Never huge:
  page lists (`offset`, `limit`, `total`, `nextOffset`). Pictures go in `Images` (`ToolImage`); the bridge sends them as
  MCP image content.
- **Errors explain the fix**: "No wall type 9\" exists: give thickness and the copilot creates it, or call list_types".
- **Check every Revit API member** you use in `C:\Program Files\Autodesk\Revit 2027\RevitAPI.xml` / `RevitAPIUI.xml`
  (for example `grep 'name="M:Autodesk.Revit.DB.Wall.Create'`): the API changes between releases (`ElementId.Value` is
  a `long`; `IntegerValue` is gone; units are `UnitTypeId` / `SpecTypeId`).

## Example: a read tool and a write tool

An illustration (API members checked in `RevitAPI.xml`: `FilteredElementCollector(Document)`, `OfClass(Type)`,
`Level.Elevation`, `Level.Create(Document, Double)`, `Element.Name`, `Element.Id`); the snippet itself has not been
compiled. `list_levels` duplicates part of `get_model_info` and exists only as an example.

```csharp
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools;

public sealed partial class ToolRegistry
{
    private static ToolSpec ListLevelsTool() => new(
        new ToolDefinition
        {
            Name = "list_levels",
            Title = "List levels",
            Risk = ToolRisk.Read,
            Description = "List the model's levels (id, name, elevation in feet-inches), lowest first.",
            InputSchema = Schema.Object(
                Schema.Opt("name_contains", Schema.String("Only levels whose name contains this text (any case)."))),
        },
        async (ctx, arguments, ct) =>
        {
            var filter = new ToolArguments(arguments).GetStringOrNull("name_contains");
            var levels = await ctx.ReadAsync(
                doc =>
                {
                    var list = new JsonArray();
                    foreach (var level in new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation))
                    {
                        if (filter is null || level.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        {
                            list.Add(new JsonObject { ["id"] = RevitIds.Text(level.Id), ["name"] = level.Name, ["elevation"] = RevitUnits.Length(level.Elevation) });
                        }
                    }

                    return list;
                },
                ct).ConfigureAwait(false);
            return ToolResult.Ok($"{levels.Count} level(s).", new JsonObject { ["levels"] = levels });
        });

    private static ToolSpec AddLevelTool() => new(
        new ToolDefinition
        {
            Name = "add_level",
            Title = "Add level",
            Risk = ToolRisk.Write,
            Description = "Create a level at an elevation (one undo step). Returns its id.",
            InputSchema = Schema.Object(
                Schema.Req("name", Schema.String("Level name, e.g. \"First Floor\".", minLength: 1)),
                Schema.Req("elevation", Schema.Length("Elevation above the project base point, e.g. \"10'6\"."))),
        },
        async (ctx, arguments, ct) =>
        {
            var args = new ToolArguments(arguments);
            var name = args.GetString("name");
            var elevation = RevitUnits.ParseLength(args.Node("elevation"), "elevation");
            var (id, warnings) = await ctx.WriteAsync(
                "Level " + name,
                scope =>
                {
                    var level = Level.Create(scope.Document, elevation);
                    level.Name = name;   // throws on a duplicate name: the whole call rolls back
                    scope.Checkpoint();  // Watch mode: the user sees it appear
                    return (level.Id.Value, scope.Warnings);
                },
                ct).ConfigureAwait(false);
            return ToolResult.Ok($"Level {name} at {RevitUnits.FeetInchText(elevation)} created.", new JsonObject { ["id"] = id.ToString() })
                with { CreatedIds = [id], Warnings = warnings };
        });
}
```

Register them in their family, here `AddInspectTools` and `AddModelTools`: `tools.Add(ListLevelsTool());`.

Then:

- give the tool a friendly running / done title for the panel's activity rows in
  `src/RevitCopilot.Plugin/ViewModels/ActivityItems.cs` (`ToolActivityTests` fails for a registered tool without one);
- renaming a tool or an argument: update the built-in recipes (`src/RevitCopilot.Core/Learning/BuiltIn/*.md`, tool
  calls the AI repeats); `ServicesToolsTests` validates every recipe step against the registered tools' schemas;
- if it changes how the AI should work, add one line to `CopilotInstructions.Default` (keep it under 15,500 characters:
  a test checks it; every turn also appends the turn settings and the "WHAT YOU HAVE LEARNED" digest, and Codex gets the
  whole text on its command line) or a guide in `DraftingGuides.cs` (returned by `recall_knowledge` on demand);
- add the tool to the tools table in `README.md` and `docs/DEV-SPEC.md`, and to the first-run checklist in
  `docs/USER-GUIDE.md` when users will notice it.

## Testing

Tool bodies need Revit, so outside Revit they are **compile-verified only**: say so in your report. What you can test
without Revit:

- the definition: `definition.Lint()` is empty, and `JsonSchemaValidator.Validate(definition.InputSchema, args)` accepts
  typical arguments and rejects wrong ones;
- pure helpers kept free of Revit types (put them in `RevitCopilot.Core` and test them in `tests/RevitCopilot.Core.Tests`);
- the bridge side with the stand-in Revit in `tests/RevitCopilot.McpBridge.Tests`, the panel in
  `tests/RevitCopilot.Plugin.Ui.Tests` (off-screen).

Build and test only through the scripts (they share the build lock `.build.lock`, one build at a time on this PC):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1
powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1 -Test tests\RevitCopilot.Core.Tests\RevitCopilot.Core.Tests.csproj
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Test      # package + all three test projects
```

## Checklist

1. Can an existing tool do it with a new `type` / `op` / `kind`, or the instructions? Then do that instead.
2. Name, title, lowest true risk, strict flat schema (`Schema.Length` / `Point` / `ElementId` / `NameOrId`), an
   LLM-ready description (what, when, units, what it returns, limits).
3. Revit access only inside `ReadAsync` / `WriteAsync` / `InvokeAsync`; one `WriteAsync` per call; `scope.Checkpoint()`
   after each visible item; `ToolException` for fixable problems; every API member checked in `RevitAPI.xml`.
4. Results with decimal ids, `{ft, ftIn, mm}` lengths, Revit warnings, small paged lists.
5. Registered in its `Add<Family>Tools`; `Lint()` clean; tests for schemas and pure helpers.
6. Activity title, instructions (if needed), README / DEV-SPEC tool tables and the user guide updated.
