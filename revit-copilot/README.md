# AI Copilot for Revit 2027

A Revit 2027 add-in (.NET 10) that adds an AI chat panel, docked on the right of Revit. You describe what you want in
plain words ("a G+1 house on a 30x40 east-facing plot, 2 bedrooms, dog-legged stair") and the AI builds it in the open
model step by step while you watch: levels, walls, doors and windows, floors and roof, stair, rooms, dimensions and
tags, views and sheets. Every AI call is **one Undo step** named `AI Copilot: <title>`.

**No API keys.** The panel drives the official CLIs with the user's own sign-in: **Claude Code** (`claude`), **OpenAI
Codex CLI** (`codex`, ChatGPT login) or **Gemini CLI** (`gemini`, Google login). The CLIs reach Revit through an MCP
server shipped with the add-in (`RevitCopilotMcp.exe`, MCP server name `revit`; tools appear as `mcp__revit__<tool>`).

Ported on 2026-12-04 from AI Copilot for AutoCAD (`../acad-copilot`): the panel, CLI runners, MCP bridge, learning,
chat tabs, voice, AI switching, review, web research and journals are shared code; the host and the tools are new for
Revit. User guide: [docs/USER-GUIDE.md](docs/USER-GUIDE.md). Adding tools: [ADDING-TOOLS.md](ADDING-TOOLS.md).
Developer spec (tool list, conventions, owners): [docs/DEV-SPEC.md](docs/DEV-SPEC.md).

```
 Revit 2027 (Revit.exe)                                         child processes (no windows)
 +-----------------------------------------------------+
 | AI Copilot dockable pane (WPF, docked right)        |
 |   ChatViewModel <-> CopilotBackend -----------------+-- runs --> claude / codex / gemini (user's own login)
 |     ^ questions, plan, approvals (ICopilotUi)        |                 | MCP server "revit" per turn (stdio)
 |     |                                                |                 v
 | PipeServer <-- \\.\pipe\RevitCopilot-<pid> ---------+----------- RevitCopilotMcp.exe (bridge)
 |   PluginPipeHandler: validate -> approve -> queue    |              bridge-only tools: ask_user, update_plan,
 |   ToolRegistry handler -> RevitDispatcher            |              revit_status, recall_knowledge, remember_rule,
 |   (ExternalEvent, API context; one TransactionGroup  |              save_recipe, save_lesson, forget,
 |    = one undo step per call)                         |              list_recordings, read_recording
 +-----------------------------------------------------+
```

The same MCP server works from the user's own Claude Desktop / Claude Code / Codex / Gemini sessions too (see the
user guide, Troubleshooting).

## Status (0.1.0, 2026-12-04)

| What | State |
|---|---|
| Build | Core, MCP bridge, add-in and the three test projects compile against the Revit 2027 assemblies in `C:\Program Files\Autodesk\Revit 2027\`. |
| Tests (no Revit, no windows) | `tests\RevitCopilot.Core.Tests` (instructions, plan validation, learning, recovery, CLI runners, pipe), `tests\RevitCopilot.McpBridge.Tests` (the built `RevitCopilotMcp.exe` driven by the official MCP client against a stand-in Revit), `tests\RevitCopilot.Plugin.Ui.Tests` (panel rendered off-screen; tool schemas and labels of the registered tools; the built-in recipes checked against those schemas). |
| Inside Revit | **Not run yet.** Everything that runs inside Revit (start-up, ribbon, dockable pane, dispatcher, every tool body, Quick Ask, recorder) is compile-verified only. The first session in Revit is the real test. |

## Repository layout

| Path | What |
|---|---|
| `src/RevitCopilot.Core` (net10.0, no Revit references) | tool contracts and JSON-schema validator, pipe JSON-RPC and discovery files, CLI runners, panel backend, **system instructions** (`Agents/CopilotInstructions.cs`, guides in `Agents/DraftingGuides.cs`), feet-inch parsing, **plan validation** (`Accuracy/`), **learning** (`Learning/`), **recovery** (`Recovery/`), drawing-set planning (`Sheets/`) |
| `src/RevitCopilot.McpBridge` (net10.0 exe `RevitCopilotMcp.exe`) | stdio MCP server (official MCP C# SDK); lists the add-in's tools over the pipe and answers the bridge-only tools itself |
| `src/RevitCopilot.Plugin` (net10.0-windows, WPF, `RevitCopilot.Plugin.dll`) | the add-in: `Revit/` (IExternalApplication `RevitApp`, ExternalEvent dispatcher, revision tracker, model directory, bridge locator), `Commands/` (ribbon commands), `Pane/` (dockable pane), `Ipc/` (pipe handler), `Tools/` (registry and tool bodies), `QuickAsk/`, `Recovery/`, `Learning/`, `ViewModels/`, `Views/`, `Voice/` |
| `deploy/RevitCopilot.addin` | Revit add-in manifest (Application, `RevitCopilot.Plugin.Revit.RevitApp`, AddInId `D3DC54FC-95FA-44E3-881E-5CB9A132171C`) |
| `scripts/` | `dev-build.ps1` (development build/test), `build.ps1` (package), `install.ps1`, `uninstall.ps1`, `copilot-log.ps1` |
| `tests/` | xUnit test projects (see Status) |

## Tools the AI sees

Add-in tools (listed by the bridge from the add-in at run time). Risk: Read = no change; Write = changes the model,
one undo step, no approval; Destructive = the panel asks the user first.

| Tool | Risk | What |
|---|---|---|
| `get_model_info` | Read | title, path, units, project info, levels, active view, phases, counts by category, open models |
| `list_elements` | Read | elements by category / level / view / type / name / box, with geometry summaries, paged |
| `get_element` | Read | one element: instance (and type) parameters, bounding box, hosted elements |
| `list_types` | Read | family types of a category with key sizes, loaded families |
| `list_views` | Read | views and sheets (type, level, scale, template, placed on sheet) |
| `capture_view` | Read | PNG of a view (also non-active views) + view facts |
| `pick_point` | Write | the user clicks points in the active view |
| `get_selection` / `select_elements` | Read / Write | the user's selection; highlight elements for the user |
| `create_elements` | Write | levels, grids, walls (chains), floors, ceilings, roofs, doors, windows, openings, rooms, room separators, columns, beams, stairs (straight, dog-legged, L), components, model/detail lines, text notes |
| `modify_elements` | Write | move, copy, rotate, mirror, change type, flip, join / unjoin, attach top |
| `set_parameters` | Write | parameter values parsed by their spec (lengths with units, yes/no, text, element by name) |
| `create_types` | Write | duplicate wall / floor / roof / door / window / ceiling types with sizes |
| `delete_elements` | Destructive | delete elements |
| `undo` | Write | undo the copilot's last N calls (refuses when the newest undo step is the user's) |
| `create_checkpoint` / `list_checkpoints` / `restore_checkpoint` / `get_resume_info` | Write / Read / Destructive / Read | checkpoints in the copilot's undo history; crash-recovery journal and Resume card |
| `create_views` / `set_active_view` / `set_view_properties` | Write | floor / ceiling / site plans, elevations, sections, 3D, drafting, schedules, legends; view scale, detail level, crop, range, template, visibility |
| `add_dimensions` / `tag_elements` | Write | wall-chain, overall and point dimensions; room, door, window, wall tags |
| `create_sheets` | Write | sheets with title block and auto-placed views |
| `plan_drawing_set` / `create_drawing_set` | Read / Write | proposes the architect's drawing set from the model; creates the missing views and sheets |
| `export_pdf` | Destructive | sheets/views to one PDF in `Documents\RevitCopilot Exports` (never overwrites) |
| `validate_plan` / `check_model` | Read | a plan in numbers (rooms, walls, openings, stair) checked against Indian residential sizes; the model checked against the accepted plan |
| `setup_project` | Write | feet-inch units, levels from floor height, 9" and 4-1/2" wall types, floor type, door/window types (skipped when no door/window family is loaded), project info |
| `learn_style_from_model` | Write | the model's habits (types, sizes, level heights, view templates) -> knowledge `style.md` |
| `load_family` | Write | loads an .rfa by name from the Revit content library, or from a path; the local library is often nearly empty, so the instructions use the model's loaded types first (`list_types`) and ask the user to load missing families (Insert > Load Autodesk Family / Load Family) |
| `place_services_legend` | Write | electrical / plumbing first-draft legend + "DRAFT - TO BE CHECKED BY A QUALIFIED ... ENGINEER" note |
| `set_presentation_style` / `export_view_png` | Write | colour presentation views (visual style, shadows, colours); PNG of a view to `Documents\RevitCopilot Exports` |

Bridge-only tools (work without Revit, never wait for a turn): `ask_user` (option cards in the panel), `update_plan`
(Task Progress checklist), `revit_status` (connection), `recall_knowledge`, `remember_rule`, `save_recipe`,
`save_lesson`, `forget`, `list_recordings`, `read_recording`.

## Build, test, install

The .NET 10 SDK lives at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`; the scripts find it. Every `dotnet` run goes
through a script, under the shared build lock `<repo>\.build.lock` (one build at a time on this PC; older than 12 minutes
= stale; `-m:1 -nodeReuse:false`, no shared compiler server).

```powershell
# development: build the add-in (+ Core + bridge) into artifacts\dev, print BUILD OK or the unique errors
powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1
powershell -ExecutionPolicy Bypass -File scripts\dev-build.ps1 -Test tests\RevitCopilot.Core.Tests\RevitCopilot.Core.Tests.csproj [-Filter "FullyQualifiedName~Plan"]

# package: Release build into artifacts\build -> dist\RevitCopilot\ (RevitCopilot.addin + RevitCopilot\)
powershell -ExecutionPolicy Bypass -File scripts\build.ps1
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Test -Zip     # + the 3 test projects + dist\RevitCopilot-<version>.zip

# install for the current user into %APPDATA%\Autodesk\Revit\Addins\2027\ (no admin rights)
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -WhatIf      # preview, changes nothing
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 [-Source dist\RevitCopilot-0.1.0.zip]
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 [-RemoveUserData] [-WhatIf]

# follow the add-in log live, or a report of the session
powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1 [-Report] [-Bridge]
```

- Revit assemblies (`RevitAPI`, `RevitAPIUI`, `AdWindows`) come from `RevitInstallDir` in `Directory.Build.props`
  (default `C:\Program Files\Autodesk\Revit 2027\`; `build.ps1 -RevitInstallDir ...`). They are referenced with
  `Private=false` and never shipped; `build.ps1` also skips and rejects any Autodesk file.
- Warnings are errors in every project except the add-in.
- The add-in build copies the bridge into its `bridge\` output folder; `build.ps1` checks the package (manifest,
  required files, no Autodesk DLLs, `RevitCopilotMcp.exe --version`).
- Tests never open windows and never touch the real `%LOCALAPPDATA%\RevitCopilot` (temp folders, unique pipe names,
  `REVITCOPILOT_HOME`).
- Revit loads add-ins only at start-up. `install.ps1` therefore works while Revit runs unless the installed
  `RevitCopilot.Plugin.dll` is loaded (locked); it then refuses (close Revit). It also refuses while the installed
  `RevitCopilotMcp.exe` runs, copies into a staging folder, swaps it in, writes the manifest last and unblocks the files.

## Runtime layout

```
%APPDATA%\Autodesk\Revit\Addins\2027\          <- dist\RevitCopilot (per user, no admin rights)
    RevitCopilot.addin                           add-in manifest (Revit reads it at start-up)
    RevitCopilot\RevitCopilot.Plugin.dll, RevitCopilot.Core.dll, voice dependencies (System.Speech, WinRT.Runtime ...)
    RevitCopilot\bridge\RevitCopilotMcp.exe      MCP bridge (+ its dlls, runtimeconfig, deps)
%LOCALAPPDATA%\RevitCopilot\                     (REVITCOPILOT_HOME relocates it)
    instances\<revitPid>.json     discovery file (pipe + token), written at start-up, deleted at shutdown
    logs\addin.log, logs\bridge.log
    workspace\                    private working folders of the CLIs
    knowledge\                    rules.md, style.md, lessons.md, recipes\*.md (user-editable; built-in recipes seeded
                                  at start-up), recordings\*.md ("Learn from me")
    journal\                      crash-recovery job journals (Resume card), 7 days
    checkpoints\                  checkpoint data per model, 7 days
    plans\                        the plan validate_plan accepted per model (check_model compares with it)
    settings.json, panel.json, quickask.json, focus-layout.json   panel, Quick Ask and layout settings (no secrets)
%USERPROFILE%\Documents\RevitCopilot Exports\    PDFs and PNGs the copilot exports (never overwritten)
```

The add-in is not digitally signed: at the first start Revit asks whether to load it ("Always Load" remembers the
choice by the AddInId). The bridge is framework-dependent (.NET 10) and is started with `DOTNET_ROOT` set to the
runtime Revit itself runs on. Override its location with `REVITCOPILOT_BRIDGE`.

## Risks for the first run inside Revit

1. Start-up: manifest found, `RevitApp.OnStartup` registers the dockable pane and the ribbon tab (dockable panes can
   only be registered during start-up).
2. The ExternalEvent dispatcher: tool calls must reach the API context while Revit is idle, and time out cleanly when
   a modal dialog or an edit mode blocks it.
3. One undo step per call (TransactionGroup assimilated) and Revit warnings swallowed into results, errors rolled back.
4. Tool bodies against the real API (wall chains joining, hosted doors/windows flipping, stairs by component, room
   placement, dimension references, sheets and PDF export).
5. Voice (WinRT speech) and Quick Ask windows inside Revit's process.
