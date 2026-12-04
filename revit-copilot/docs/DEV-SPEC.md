# Revit copilot: development spec (for the people and agents building it)

`revit-copilot/` is AI Copilot for **Revit 2027** (.NET 10). It was ported on 2026-12-04 from `acad-copilot/` (AI Copilot
for AutoCAD 2027) by copying and renaming (AcadCopilot -> RevitCopilot, AutoCAD -> Revit). The chat panel, CLI runners
(Claude Code / Codex / Gemini CLI with the user's own logins, no API keys), MCP bridge, knowledge/learning, chat tabs,
voice, AI switching, review, web research, journals are shared code that already compiles. The AutoCAD-specific host
was replaced by a Revit host. **Never edit anything under `acad-copilot/`** (read it freely as the reference for how
each feature works in AutoCAD: `acad-copilot/src/AcadCopilot.Plugin/...`).

## Build

- `powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1` builds the add-in (+ Core + bridge) into
  `artifacts\dev` under a build lock (one build at a time on this 4-core PC) and prints `BUILD OK` or the unique errors.
  `-Project <csproj>` builds another project; `-Test <csproj> [-Filter ...]` runs tests.
- Never run `dotnet` without that script (RAM is tight and builds would clash). Never start Revit, never open windows.
- The add-in project does not treat warnings as errors; Core, bridge and tests do.
- Revit 2027 API docs are on disk: `C:\Program Files\Autodesk\Revit 2027\RevitAPI.xml` and `RevitAPIUI.xml`. **Check every
  Revit API member you use** there (grep `name="M:Autodesk.Revit.DB.Wall.Create`), since the API changes between
  releases (e.g. `ElementId.Value` is a long; `ElementId.IntegerValue` is gone; `BuiltInParameter`/`ForgeTypeId` units:
  `UnitTypeId`, `SpecTypeId`).
- If the build fails only in files that are not yours, another agent is mid-edit: wait a minute and build again. Never
  edit another part's files to "fix" them; keep your own files compiling at every build.

## Host core (done; use it, do not rewrite it)

- `Revit/RevitApp.cs` IExternalApplication; `Revit/RevitDispatcher.cs` ExternalEvent queue: every Revit API call runs
  inside `InvokeAsync(app => ...)`; `ReadAsync(doc => ...)`; `WriteAsync(title, scope => ...)` = ONE undo step named
  `"AI Copilot: <title>"` (TransactionGroup assimilated; Revit warnings are deleted and returned in `scope.Warnings`;
  errors roll everything back and throw `ToolException` with Revit's message). `scope.Checkpoint()` commits so far,
  refreshes the active view and pauses `scope.StepPause` (Watch mode) so the user SEES elements appear one by one, then
  continues in the same undo step. Call it after each visible item in Watch mode.
- `RevitDispatcher.RequireDocument(app)` = the chat tab's model (Revit can change a model that is not active) or the
  active one. `DrawingDirectory` = ids "rvt-N" for open models (chat tabs bind to one). `RevisionTracker` counts model
  changes and raises `Changed(ModelChange)` (added/modified/deleted ids, transaction names, undo/redo, `ByCopilot`).
- `Tools/ToolContext.cs`: `ctx.ReadAsync`, `ctx.WriteAsync`, `ctx.InvokeAsync`, `ctx.ApproveAsync(title, details)`,
  `ctx.Log/Warn`; `RevitUnits.ParseLength / ParsePoint / Length / Point / FeetInchText / PointInput`; `RevitIds.Text /
  TryParse / Get`.
- `Tools/ToolRegistry.cs` calls one `static partial void AddXxxTools(List<ToolSpec>)` per family; each family lives in
  its own `Tools/ToolRegistry.<Family>.cs` (+ helper files in `Tools/<Family>/`). Tool = `new ToolSpec(definition,
  handler)`; definitions use `RevitCopilot.Core.Tools.Schema` (see existing usage in acad-copilot's
  `Tools/ToolRegistry.*.cs` and `Core/Tools/Schema.cs`); handlers return `ToolResult.Ok(message, data, ...)` /
  `ToolResult.Fail(...)`, or throw `ToolException` for problems the AI can fix.
- `Revit/HostServices.cs`: partial-method hooks for optional parts (recorder, interaction, focus mode, resume cards,
  Quick Ask button/startup/shutdown). Implement your hook in `Revit/HostServices.<Part>.cs`.
- `Pane/PaneHost.cs`: the dockable pane (docked right) with the WPF `Views/CopilotPane`. `Commands/CopilotCommands.cs`:
  ribbon commands. Ribbon tab "AI Copilot" is made in `RevitApp.CreateRibbon`.
- `Ipc/PluginPipeHandler.cs`: Read tools run at once; any other risk waits its turn in the chats' queue.

## Conventions every tool follows

- **Units in and out**: lengths are text with units, exactly like validate_plan: `"12'6"` / `"12'-6\""` (feet-inches),
  bare numbers and `"9\""` are INCHES, `"3.5m"`, `"350cm"`, `"3500mm"`, `"12.5ft"`. Points `"x,y"` or `"x,y,z"` (x east,
  y north, z up; project internal coordinates; an empty project has the origin at 0,0). Results report lengths with
  `RevitUnits.Length` ({ft, ftIn, mm}) and points with `RevitUnits.Point`. Angles in degrees, counter-clockwise from +X.
- **Ids**: element ids are decimal text ("312456") in every result (`RevitIds.Text`); accept number or text.
- **Names**: types, levels and views can be given by name (case-insensitive, also "Family: Type") or id.
- **Results**: short `message` the AI can act on, `data` with what was created/changed (ids + compact summaries), lists
  in `CreatedIds` / `ModifiedIds` / `DeletedIds` (as `long`), `Warnings` = Revit's warnings. Never huge: page lists
  (`offset`, `limit`, `total`, `nextOffset`).
- **One call = one undo step** (`ctx.WriteAsync`), all or nothing. Title from the `title` argument when there is one.
- **Risk**: `Read` (no change), `Write` (changes the model; no approval), `Destructive` (deletes user work, writes
  files, restores): the panel asks the user first. Use `ctx.ApproveAsync` for conditional approval inside a Write tool.
- **Errors**: explain the fix ("No wall type 9\" exists: give thickness and the copilot creates it, or call list_types").
- **Watch mode**: after each visible item in a write, `scope.Checkpoint()` (no-op pause in Fast mode).
- Never save, close, open or switch models yourself; never touch files outside `%LOCALAPPDATA%\RevitCopilot` and
  `Documents\RevitCopilot Exports` (exports need approval).

## Tools (name -> owner part, file)

MCP server name `revit`; the CLIs see `mcp__revit__<tool>`. Bridge-only tools (already working, in Core/bridge):
`ask_user`, `update_plan`, `revit_status`, `recall_knowledge`, `remember_rule`, `save_recipe`, `save_lesson`, `forget`,
`list_recordings`, `read_recording`.

| Tool | Risk | Part | What |
|---|---|---|---|
| get_model_info | Read | Inspect | title/path/saved, units, project info, levels (name, elevation), active view, phases, counts by category, open models, revision, product |
| list_elements | Read | Inspect | `{category?, level?, view?, type_name?, name_contains?, within?{min,max}, offset?, limit?}` compact summaries with geometry (walls: ends, length, thickness, height, location line; doors/windows: host, point, width, height, sill, flips, from/to room; rooms: name, number, area, level, point, bbox; floors/roofs: bbox, thickness; text) |
| get_element | Read | Inspect | `{id, include_type?}` summary + all instance (and type) parameters, bbox, hosted elements |
| list_types | Read | Inspect | `{category}` family types with key sizes (wall width, door/window w x h, floor thickness) + loaded families |
| list_views | Read | Inspect | `{kind?}` views (id, name, type, level, scale, template, on sheet) and sheets (number, name, viewports) |
| capture_view | Read | Inspect | `{view?, width_px?}` PNG of a view (`Document.ExportImage`, works for non-active views) as MCP image + view facts |
| pick_point | Write | Inspect/Interaction | `{prompt, count?, timeoutSeconds?}` the USER clicks points in the active view |
| get_selection | Read | Inspect/Interaction | the user's current selection (ids + summaries, counts by category) |
| select_elements | Write | Inspect/Interaction | `{ids[]}` selects/highlights for the user (`[]` clears) |
| create_elements | Write | Model | `{title, level?, items:[{type, ...}]}` level, grid, wall, walls (chain: points + closed), floor, ceiling, roof, door, window, opening, room, room_separator, column, beam, stair (straight / dog_legged / L), component (any family instance), model_line, detail_line, text_note |
| modify_elements | Write | Edit | `{title, operations:[{op: move/copy/rotate/mirror/change_type/flip_hand/flip_facing/join/unjoin/attach_top, ids, ...}]}` |
| set_parameters | Write | Edit | `{title, items:[{id, parameters:{name: value}}]}` values parsed by the parameter's spec (lengths with units, yes/no, text, element by name) |
| create_types | Write | Edit | `{items:[{category: walls/floors/roofs/doors/windows/ceilings, name, from?, thickness? / width?, height?, material?}]}` duplicate types with sizes (9" brick wall, 3'x7' door ...) |
| delete_elements | Destructive | Edit | `{ids[]}` |
| undo | Write | Edit/Recovery | `{count?}` undoes the copilot's last N calls (PostCommand Undo, verified with RevisionTracker; refuses when the newest undo step is the user's) |
| create_checkpoint / list_checkpoints / restore_checkpoint / get_resume_info | Write / Read / Destructive / Read | Recovery | checkpoints = marks in the copilot's undo history (+ optional saved copy when the model is saved); crash-recovery journal and Resume card |
| create_views | Write | Views | `{title, items:[{kind: floor_plan/ceiling_plan/site_plan/elevation/section/3d/drafting/schedule/legend, ...}]}` |
| set_active_view | Write | Views | `{view}` |
| set_view_properties | Write | Views | `{view, name?, scale?, detail_level?, visual_style?, crop?, view_range?, template?, hide_categories?, show_categories?}` |
| add_dimensions | Write | Views | `{title, view?, items:[{kind: wall_chain/overall/points, line:{from,to}, offset?}]}` dimension strings through walls (face references) |
| tag_elements | Write | Views | `{view?, categories:[rooms, doors, windows, walls ...], untagged_only?}` |
| create_sheets | Write | Views | `{title, sheets:[{number, name, title_block?, views:[{view, at?}]}]}` with auto layout |
| plan_drawing_set | Read | Views | proposes the architect's drawing set from the model (site, floor plans per level, furniture, wall/door/window layouts, 4 elevations, section through the stair, stair plan, schedules, area statement): what exists, what is missing |
| create_drawing_set | Write | Views | `{title, include?, paper?, scale?}` creates the missing views and sheets |
| export_pdf | Destructive | Views | sheets/views -> one PDF in `Documents\RevitCopilot Exports` (never overwrites) |
| validate_plan | Read | Accuracy | same as AutoCAD (Core `Accuracy/*`, pure); the accepted plan is saved per model |
| check_model | Read | Accuracy | the model against the saved plan: walls, rooms (names, clear sizes), doors/windows (count, widths, positions), stair |
| setup_project | Write | Accuracy | feet-inch units, levels (Ground/First/Second/Terrace from floor height), 9" and 4-1/2" wall types, door/window types, floor type, project info |
| learn_style_from_model | Write | Accuracy/Learning | the model's habits (wall types and thicknesses, door/window sizes, level heights, text/dimension types, view templates) -> knowledge `style.md` |
| load_family | Write | Services | `{search? / path?}` loads an .rfa from the Revit library (`C:\ProgramData\Autodesk\RVT 2027\Libraries\...`) |
| place_services_legend | Write | Services | electrical / plumbing first draft: legend schedule of placed fixtures + "DRAFT - TO BE CHECKED BY A QUALIFIED ... ENGINEER" note |
| set_presentation_style | Write | Services | colour presentation views: visual style, shadows, sun, background, per-category/element colours (graphic overrides) |
| export_view_png | Write | Services | PNG of a view (default 2400 px) to `Documents\RevitCopilot Exports`, with a preview image in the result |

## Parts and owners (one agent each; stay in your files)

1. **Model** - `Tools/ToolRegistry.Model.cs`, `Tools/Model/**`.
2. **Edit + Recovery** - `Tools/ToolRegistry.Edit.cs`, `Tools/Edit/**`, `Tools/ToolRegistry.Recovery.cs`, `Recovery/**`,
   `Revit/HostServices.Recovery.cs`; may add journaling of non-Read calls in `Ipc/PluginPipeHandler.cs` (only this part
   edits that file).
3. **Inspect + Interaction + Learn from me + Focus** - `Tools/ToolRegistry.Inspect.cs`, `Tools/Inspect/**`,
   `Tools/ToolRegistry.Interaction.cs`, `Interaction/RevitDrawingInteraction.cs`, `Learning/RevitActionRecorder.cs`,
   `Palette/RevitLayoutSurface.cs`, `Revit/HostServices.Interaction.cs`.
4. **Views & sheets** - `Tools/ToolRegistry.Views.cs`, `Tools/Views/**`.
5. **Accuracy + Learning style + Services/presentation** - `Tools/ToolRegistry.Accuracy.cs`, `Tools/Accuracy/**`,
   `Tools/ToolRegistry.Learning.cs`, `Tools/ToolRegistry.Services.cs`, `Tools/Services/**`.
6. **Quick Ask** - `QuickAsk/RevitQuickAskHost.cs`, `QuickAsk/QuickAskService.cs`, `QuickAsk/QuickAskWindows.cs`,
   `Commands/QuickAskCommands.cs`, `Revit/HostServices.QuickAsk.cs`.
7. **Instructions, knowledge, panel texts, docs, scripts, tests** - `src/RevitCopilot.Core/**` (instructions, guides,
   built-in recipes, bridge tool texts; pruning AutoCAD-only Core code), `src/RevitCopilot.McpBridge/**`,
   `Plugin/ViewModels/**`, `Plugin/Views/**` (texts only), `tests/**`, `scripts/**` (except dev-build.ps1), `deploy/**`,
   `README.md`, `docs/USER-GUIDE.md`, `ADDING-TOOLS.md`.
