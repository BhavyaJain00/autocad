# AI Copilot for Revit 2027: User Guide

AI Copilot adds an **AI chat panel on the right of Revit 2027**. You type (or say) what you want, for example *"a G+1
house on a 30x40 east-facing plot with car parking, 2 bedrooms and a dog-legged stair"*, and the AI builds it in your
open model step by step while you watch: levels, walls, doors and windows, floors and roof, the stair, rooms with their
names, dimensions and tags, then views and sheets.

A Revit model is 3D: the AI builds real walls, floors, doors, windows, stairs and rooms. Plans, elevations, sections and
3D views are **views of that model**, so an elevation is created as a view, never drawn by hand, and it updates when
the model changes.

**No API keys.** The panel uses the official command-line apps of the three AI companies, signed in with **your own
accounts**:

| In the panel | Runs | Signs in with |
|---|---|---|
| **Claude** | Claude Code (`claude`) | your Claude Pro / Max (or Team / Enterprise) account |
| **ChatGPT** | OpenAI Codex CLI (`codex`) | your ChatGPT account (Plus / Pro / Team ...) |
| **Gemini** | Gemini CLI (`gemini`) | your Google account |

Usage counts against that account's normal plan limits. AI Copilot does not bill anything.

How it works:

```
 AI Copilot panel -> claude / codex / gemini (your login) -> RevitCopilotMcp.exe -> AI Copilot add-in inside Revit -> your model
```

The panel starts the chosen app in the background (no window). That app reaches Revit through the small **Revit MCP
server** that comes with the add-in (`RevitCopilotMcp.exe`). **Every request the AI sends to Revit is one Undo step**,
named `AI Copilot: <what it did>` in Revit's Undo list.

> **Status:** this version has been built and tested without Revit (compiler and automated tests). It has **not run
> inside Revit yet**. The first session in Revit is the real test; see [section 16](#16-verification-status-and-first-run-checklist).

---

## 1. Requirements

- **Windows 10 or 11 with Revit 2027** (.NET 10). The add-in is built for the 2027 release only. Revit LT cannot load
  add-ins.
- **Node.js** and at least one of the three apps, installed with npm:

  ```powershell
  npm install -g @anthropic-ai/claude-code   # claude
  npm install -g @openai/codex               # codex
  npm install -g @google/gemini-cli          # gemini
  ```

- **A one-time sign-in** for each app you want to use, in a normal PowerShell window:

  | Provider | Command | What happens |
  |---|---|---|
  | Claude | `claude` | Claude Code opens the browser to sign in (or type `/login`). Check with `claude auth status`. `/exit` when done. |
  | ChatGPT | `codex login` | The browser opens; choose **Sign in with ChatGPT**. Check with `codex login status`. |
  | Gemini | `gemini` | Choose **Sign in with Google** (or type `/auth`). `/quit` when done. |

  The **Sign in** button in the panel opens exactly that command in a terminal window for you. Your logins stay inside
  each app. AI Copilot never sees or stores passwords or tokens, and never changes the apps' own settings.

---

## 2. Install

From the `revit-copilot` folder, in PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1            # Release build -> dist\RevitCopilot
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -WhatIf  # preview: shows every step, changes nothing
powershell -ExecutionPolicy Bypass -File scripts\install.ps1          # install for your Windows user
```

The installer copies the add-in here (only for you; no administrator rights needed):

```
%APPDATA%\Autodesk\Revit\Addins\2027\
    RevitCopilot.addin                        Revit reads this at start-up
    RevitCopilot\RevitCopilot.Plugin.dll       the add-in (and RevitCopilot.Core.dll, voice files)
    RevitCopilot\bridge\RevitCopilotMcp.exe    the Revit MCP server the AI apps start
```

Revit's own DLLs are never copied. **Revit loads add-ins only when it starts**, so you can install while Revit is
open and then restart Revit to load it. The installer refuses only when the running Revit has the installed copy loaded
(close Revit then). It also removes Windows' "downloaded from the internet" mark from the files.

**Uninstall:**

```powershell
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -WhatIf
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1                  # the add-in only
powershell -ExecutionPolicy Bypass -File scripts\uninstall.ps1 -RemoveUserData  # also settings, logs, knowledge (%LOCALAPPDATA%\RevitCopilot)
```

Uninstalling never touches the AI apps, their logins or their settings, and never deletes your exports.

---

## 3. First start

1. Start **Revit 2027**. Because the add-in is not digitally signed, Revit asks once whether to load **AI Copilot**:
   choose **Always Load** (Revit remembers it). **Load Once** asks again next time; **Do Not Load** skips it until the
   next start.
2. Open a model or start a new project.
3. The **AI Copilot** panel is docked on the **right**. The ribbon tab **AI Copilot** has:
   - **AI Copilot**: shows the panel when it is hidden and hides it when it is shown;
   - **Quick Ask**: a small ask box over the view, without the side panel (section 10);
   - **AI Button**: shows or hides the round AI button in the top-right corner of the view (section 10);
   - **Status**: the add-in's state (version, connection, tools, chats, log and knowledge folders). Use it when
     something does not work.
4. At the top of the panel pick **Claude**, **ChatGPT** or **Gemini**, and optionally a model ("Default" = the app's
   own default). Each provider shows whether it is signed in. Use **Sign in** if needed, then **Check again**.
5. Type your request and press Enter.

---

## 4. How to work with it

### A typical session

1. **You ask:** *"G+1 house on a 30x40 east-facing plot: car parking, 2 bedrooms, kitchen, dog-legged stair."*
2. **It looks first.** It reads the model (levels, units, what is already there) and what it learned from you.
3. **Few questions.** It decides what it can from your rules and the usual Indian residential defaults and states its
   assumptions in one line (*"Assumed: 10'-6" floor to floor, 5' front setback"*). It asks with clickable option cards
   only for facts it cannot assume (plot size, road side, number of floors).
4. **The plan in numbers, then "Shall I build this?".** Before building a new plan it writes the plan as numbers
   (plot, setbacks, every room's clear size, walls, doors, windows, stair), has it checked (section 12) and shows a room
   table with sizes and areas. Then it asks **"Shall I build this?"**: *Build it* / *Change sizes* / *Change rooms*.
   Nothing is built until you say OK.
5. **You watch it build**, in stages shown as a checklist (**Task Progress**): set-up (units, levels, wall / door /
   window / floor types) > levels > outer walls > inner walls > doors and windows > floors, roof and slab > stair >
   rooms with names > dimensions and tags > views and sheets. It does not stop between stages.
6. **It checks its own work.** After stages it looks at a picture of the view and runs an automatic check of the model
   against the agreed plan (room sizes, doors, windows, stair), and fixes what is wrong.
7. **Next step.** When a floor or drawing is finished it asks what to do next (*First floor*, *Elevations*, *Section*,
   *Drawing set*, *Stop here*). It never starts the next floor without asking.

### What it builds, and how

- **Units:** you think in feet and inches, and so does the AI (`12'6"`, `9"`, `4-1/2"`; metric works too: `3500mm`).
  In a new project it sets feet-and-inch units and tells you.
- **Walls** are real Revit walls placed by their centre lines: 9" outer walls and 4-1/2" inner walls (it creates those
  wall types when your project has none), joined at the corners.
- **Doors and windows** are hosted in their walls at the right place: room doors with the hinge near a corner, swinging
  into the room; windows centred unless you say otherwise. Typical sizes: main door 3'6", room doors 3'0", toilet
  doors 2'6", windows 4'-6' (rooms), 3'-4' (kitchen), ventilators 2' (toilets).
- **Families:** doors, windows, furniture, fixtures and lights are Revit families. The AI uses the families already
  loaded in your model first; when none fits it tries to load one from Revit's library, and when that has none it asks
  you to load it (see [Troubleshooting](#15-troubleshooting)). It never says something was placed when it was not.
- **Stair:** a dog-legged stair with risers of 7" or less and treads of 10" or more, fitted to the floor height.
- **Rooms** are placed with their names (and numbers), so areas and room tags come from the model.
- **Annotation:** dimension chains through the walls plus overall dimensions on two sides, room / door / window tags.
- **Views and sheets:** floor plans per level, elevations, sections, 3D views and sheets are created as Revit views.

### Good requests

- *"Ground floor plan for a 30x50 north-facing plot, 3 bedrooms, 2 toilets, car parking, dog-legged stair."*
- *"Now the first floor with the same outline."*
- *"Make the kitchen 9 feet wide and move the dining next to it."*
- *"Add dimensions and tags to the first floor plan."*
- *"Create the four elevations and a section through the stair."*
- *"Make the drawing set on A3 sheets."*

You can attach a photo or a scan of a hand sketch with the attach button: the AI reads the room sizes from it and
confirms them with you. If the AI gets something wrong, just tell it ("the door of bedroom 2 should open the other
way"): it looks at the model again and fixes it.

---

## 5. Watch and Fast

| Mode | What you see |
|---|---|
| **Watch** (default) | Elements appear one by one: after each wall, door or window the view refreshes with a short pause, so you can follow every step. It is still one Undo step per request. |
| **Fast** | No pauses: each request appears at once. |

Use the **Watch / Fast** switch in the panel. It applies to the next request the AI sends to Revit.

---

## 6. Stop and undo

- **Stop** (or **Esc** while the panel has the focus) stops the AI straight away. What it already built stays.
- **Ctrl+Z** in Revit undoes the AI's work **one request at a time**: each request ("Outer walls", "Doors and
  windows" ...) is one Undo step named `AI Copilot: <title>`.
- Ask *"undo that"* and the AI undoes its own last requests. It refuses when the newest Undo step is yours, so your
  own work is never undone by it.
- **New chat** starts a fresh conversation.

---

## 7. Several chats at once (tabs)

The row at the top of the panel holds **chat tabs**. Each tab is its own conversation: its own AI app and model, its own
history, Task Progress, approvals and **Stop**. Tabs think and answer **at the same time**.

- **+** opens a new tab, tied to the model that is **active when you click +** (its name shows under the tab title).
  Everything that tab does acts on that model, even when you look at another one.
- **Changes take turns.** When two tabs want to change a model at the same time, one goes first and the other waits
  (its tab says **2nd in line**). Reading the model does not wait.
- A tab that needs you (a question or an approval) shows **Needs your answer**; if the panel was closed, it opens on
  that tab.
- **x** closes a tab (a working tab asks first). Tabs stay while Revit runs; they are not kept after Revit closes.
- At most **4 tabs work at once** (each runs its own AI app). If a tab's model is closed, the tab says so; open a new
  tab on another model.
- **Watch / Fast** and the approval setting are the same for all tabs.

---

## 8. Speak, point, select, queue and quick prompts

**Speak.** Click the **microphone** in the message box (or press **Ctrl+Space**) and speak; click again or pause about
2 seconds to stop, check the text, then press **Send**. Sizes are written the way the AI understands them ("30 by 40
feet" becomes `30' x 40'`, "9 inch" becomes `9"`). Settings > **Voice input**: send automatically, language (English
India / US / UK, Hindi). It uses the speech recognition built into Windows (Settings > Privacy > Microphone must allow
desktop apps; Online speech recognition gives the best quality). If something is missing, the panel says what.

**Point.** Click **Point** in the message box, then click one or more points in the view; each point goes into your
message (for example `Put the kitchen here [point 12'-6",30'-0"]`). The AI can also ask you to click a point.

**Select and ask.** Select elements in Revit, then type your request: a chip **5 elements selected · goes with your
message** sends their ids and a short description, so you can say *"make these walls 9 inch"* or *"what is this?"*.
The AI can also select elements to show you what it means.

**Queue.** While a chat is working, type the next request and press Enter: it waits in **Queue (n)** and starts by
itself when the current answer is done. Reorder, remove or clear it; **Stop** pauses the queue.

**Quick prompts.** The lightning button opens ready-made requests (a standard 30x40 G+1 plan, dimensions, a review,
learn my style, PDF of the sheets, an electrical draft, a colour presentation view, the full drawing set). A click puts
the text in the message box so you can change it first. You can save your own.

---

## 9. AI behaviour

Settings (gear icon) > **AI BEHAVIOUR**, shared by all tabs, from your next message:

- **Switch AI when one stops** (on). When the AI hits its usage limit, loses its sign-in or fails twice, the next
  signed-in AI takes the job over and continues from the first unfinished stage (an amber line says so). It looks at
  the model first, so nothing is built twice.
- **Ask before building** (on): the "Shall I build this?" question for a new plan. Off: the AI builds right after the
  room table (it still asks for really missing facts).
- **Second opinion after each floor** (off). Another AI checks the result (it can only read the model) and a
  **review card** lists problems with fixes; **Fix these** sends them back. Or type "Review this plan" any time.
- **Web research** (off). The globe **Web** button under the message box turns it on: the AI may search the internet
  and read pages for ideas (2-3 layout ideas with sizes and links), nothing else. It adapts ideas, never copies a
  published plan, and never sends your model anywhere.
- **Tutor mode** (off). For people learning Revit: the AI explains each tool and element step in one short line (for
  example *"Walls by centre line: a 9" brick wall placed on the grid line"*).

---

## 10. Quick Ask

Ask without the side panel: open the small Quick Ask box (the **Quick Ask** button on the AI Copilot ribbon tab, or the
shortcut, default **Ctrl+Shift+Space**, Settings > QUICK ASK), type or speak your request (*"make the kitchen 10 by
12"*) and press Enter. It goes to the chat of the active model as a normal message (a tab is opened in the background
when the model has none). Your selection and a picked point can go with it. A small status bubble shows what the AI is
doing, then **Done** with **Undo** (takes back that request's changes, never yours) and **Open chat**. When the AI needs
an answer or an approval, the side panel opens on that chat.

The round **AI button** in the top-right corner of the view opens the same box; the **AI Button** on the ribbon (or
Settings > QUICK ASK) shows or hides it, and the shortcut keeps working either way. You can also give the **Quick Ask**
ribbon button your own Revit keyboard shortcut (View > User Interface > Keyboard Shortcuts). Settings are kept in
`%LOCALAPPDATA%\RevitCopilot\quickask.json`.

---

## 11. It learns from you

The AI models themselves cannot be retrained. Instead AI Copilot keeps a small **knowledge base on your PC** that the AI
reads before every reply and writes to while it works. It is plain text you can open in Notepad:

```
%LOCALAPPDATA%\RevitCopilot\knowledge\
    rules.md        your preferences and corrections ("toilets 5'x7' minimum", "dimensions outside the walls")
    style.md        your style: wall types and thicknesses, door / window sizes, level heights, text and dimension
                    types, view templates (plus a "My notes" section that is only yours)
    lessons.md      mistakes the AI made and how it fixed them
    recipes\*.md    step sequences that worked well (built-in: electrical and plumbing first drafts, colour presentation)
    recordings\*.md what you did by hand while "Learn from me" was on
```

- **Corrections stick.** When you correct the AI or say how you like things, it saves a rule and follows it in every
  later chat, every tab and every provider (they share the files). A newer rule on the same subject replaces the older.
- **Your style.** Open one of your own finished models and ask *"learn my style from this model"* (the AI may offer it).
  It reads your wall types, door and window sizes, level heights, text and dimension types and view templates into
  `style.md`. It does not change the model.
- **Recipes and lessons.** When a stage came out right, the AI may save the steps as a recipe; when it fixes a mistake,
  it writes a lesson. It tells you in one line when it saved something.
- **You are in charge.** Edit or delete any line, or tell the AI *"forget the rule about ..."*. Only a short summary goes
  into every reply; it is sent to the AI provider you picked, like your messages.

**Teach it by doing ("Learn from me").** Below the chat tabs is the **Learning** bar. **Start learning** records your
own work in Revit (the elements you add, change or delete, with their types, sizes and levels); **Pause** / **Resume**;
**Stop & learn** saves the recording in `knowledge\recordings\`, learns your style from it and asks the AI (in the
tab you are looking at) to save recipes and rules from it; **Discard** throws it away. The AI's own changes are never
recorded. Shorter recordings teach better: one thing at a time ("my toilet layout", "my dimensions").

---

## 12. Exact plans, checks and set-up

- **validate_plan.** Before it shows the room table the AI writes the plan in numbers and AI Copilot checks it: rooms
  and walls fill the building without gaps or overlaps, usual minimum sizes (bedroom 10'x10', master 11'x12', kitchen
  7'x10', toilet 4'6"x7', living 11'x12', passage 3'6"), every room reachable, doors not clashing and swinging into the
  rooms, windows for light and air, the stair (risers 6"-7", treads 10"+, width 3'+), floors stacked, setbacks kept,
  areas worked out. The AI fixes every error before you see the table. These are typical sizes, not a bylaw check;
  change them by telling the AI (*"bedrooms can be 9 by 10 in my plans"*). Vastu hints only when you ask.
- **check_model.** The accepted plan is kept per model (`%LOCALAPPDATA%\RevitCopilot\plans`). After stages the AI
  checks the model against it: walls, room names and clear sizes, door and window counts, widths and positions, stair.
- **setup_project.** In a new project one step (one Undo) sets feet-and-inch units, the levels (Ground / First /
  Second / Terrace from the floor height), 9" and 4-1/2" wall types, door, window and floor types and the project
  information. Door and window types need a door / window family in the model: without one they are skipped (the AI
  says so) until you load one (see Troubleshooting).

---

## 13. Drawing set, services drafts, presentation

**Drawing set.** *"Make the drawing set"* (or the quick prompt):

1. **plan_drawing_set** proposes the architect's set from the model: site plan, floor plans per level, furniture
   layouts, wall / door / window layouts, the four elevations, a section through the stair, the stair plan, schedules
   and an area statement, and says what exists and what is missing.
2. **create_drawing_set** creates the missing views and sheets (A3 unless you ask for another paper) in one step;
   **create_sheets** makes individual sheets with a title block and the views placed on them.
3. **export_pdf** (*"export the sheets to PDF"*): an **Approval needed** card comes first, because it writes a file.
   The PDF is saved in `Documents\RevitCopilot Exports` and never overwrites an existing file; the AI tells you the path.

**Electrical and plumbing first drafts.** On a finished plan ask for *"a first-draft electrical layout"* or *"a
plumbing layout"*. The AI makes a separate plan view (ELECTRICAL LAYOUT - GROUND FLOOR ...), places the fixtures and
devices room by room from the families loaded in the model (it loads missing ones from the Revit library when it finds
them, otherwise it asks you to load them), draws the wiring or pipe runs as lines in that view, and adds a legend with
the note **DRAFT - TO BE CHECKED BY A QUALIFIED ... ENGINEER**. If no family can be loaded it can draw simple 2D
symbols instead and calls them symbols. Loads, wire and pipe sizes, MCB ratings, slopes and venting are never designed
or checked by the AI.

**Colour presentation and PNG.** *"Make a colour presentation of the front elevation"*: the AI makes a second
elevation of that side (your line elevation stays as it is) and sets its visual style, shadows, sky background and
colours (walls, slab bands, glass, doors, railings; accent walls by element). *"Export it as a PNG"* saves a sharp picture (about 2400 px) in
`Documents\RevitCopilot Exports`, shown as a preview in the panel.

---

## 14. Approvals and what it cannot do

The AI asks first, with an **Approval needed** card (**Approve** / **Reject**), before it:

- deletes elements (`delete_elements`),
- exports files (`export_pdf`),
- restores a checkpoint (`restore_checkpoint`: undoes everything done after it; it says what will be lost).

If you reject, it does not try again. In the panel settings you can switch to **Never ask (auto-approve)**.

The AI **never**: deletes or changes your own work unless you ask; saves, opens, closes or switches models; writes
files outside `%LOCALAPPDATA%\RevitCopilot` and `Documents\RevitCopilot Exports`; runs scripts, programs or other
add-ins. In the panel the AI apps get only the Revit tools (no file editing, no shell, no web unless you turn Web
research on).

**Checkpoints and resume.** Before risky changes the AI can make a checkpoint (*"make a checkpoint called walls
done"*), a mark in its undo history; *"go back to the checkpoint walls done"* restores it after your approval. If
Revit closes or crashes in the middle of a job, the next time you open that model the panel shows a **Resume previous
job** card: what was done, what is left. **Resume** continues only what is left; **Dismiss** forgets it. Journals and
checkpoint data are deleted after 7 days.

### Limits (please read)

- **It is not perfect every time.** Check the model, especially sizes, door swings and dimensions, and correct it by
  telling it.
- **No code compliance, no structural design.** Sizes are typical values or yours. The AI never claims that a plan meets
  building codes or bylaws, or that a structure is safe. Columns, beams, footings, slabs and stairs must be designed by
  a structural engineer; setbacks and FAR need local approval. Sheets carry a "not for construction" note.
- **Revit must be free.** While you are in an edit mode (sketching, editing a family, a dialog open), the AI waits and
  tells you what to finish or close.
- **Watch mode is slower on purpose.** A full floor uses many requests and your AI plan's message limits.

---

## 15. Troubleshooting

| Symptom | What to do |
|---|---|
| No **AI Copilot** ribbon tab | The add-in did not load. Check that `%APPDATA%\Autodesk\Revit\Addins\2027\RevitCopilot.addin` and the `RevitCopilot\` folder exist (run `install.ps1` again). If you chose **Do Not Load**, restart Revit and choose **Always Load**. Revit's journal (`%LOCALAPPDATA%\Autodesk\Revit\Autodesk Revit 2027\Journals`) lists add-in load errors. |
| The tab is there but the panel does not work | Click **Status** and read `%LOCALAPPDATA%\RevitCopilot\logs\addin.log`. Revit keeps working without the add-in. |
| A provider shows **Not installed** | Install its app with npm (section 1). It must be on PATH for your Windows user (`where claude`). |
| A provider shows **Sign in** | Click **Sign in**, finish in the browser, then **Check again**. |
| The AI says Revit is busy | Finish your edit mode (Finish / Cancel), close any dialog, then ask again. |
| The AI cannot reach Revit | Ask it to check the connection (it calls `revit_status`), or click **Status**. See `logs\bridge.log`. |
| A stage looks wrong | Tell the AI what is wrong, or press Ctrl+Z to remove that whole request and ask again. |
| The answer stops with a usage-limit message | That account's limit was reached: switch provider or wait (or let **Switch AI when one stops** do it). |
| The installer says the add-in is in use | Revit has the installed copy loaded: close Revit, run it again, then start Revit. |
| The AI says no door, window, furniture or fixture family is loaded, or asks you to load one | Revit's local content library may hold almost nothing (a fresh Revit 2027 install can have only a few structural families and a pointer to Autodesk's online content), so the AI cannot load those families from disk. Load them yourself: **Insert > Load Autodesk Family** (Autodesk's online content) or **Insert > Load Family** (your own or your office's .rfa files), then answer the AI (*"loaded"*): it checks the loaded types again and continues. You can also give it the path of an .rfa file. |
| Door and window types were skipped in the set-up | `setup_project` makes door / window sizes only from a loaded door / window family. Load one (row above) and ask *"add the door and window types"*. |
| A piece of furniture or a fixture is missing | The AI never pretends something was placed: it says which families were missing. Load them (row above) and ask it to place them again. |

**Watching the log.** `powershell -ExecutionPolicy Bypass -File scripts\copilot-log.ps1` follows the add-in log live in
colour (every tool the AI calls, its result and time, the AI runs, warnings); `-Report` summarises the session (tool
calls, failures, slow tools, problems, hints); `-Bridge` reads the MCP server's log.

Logs: `%LOCALAPPDATA%\RevitCopilot\logs\addin.log` (add-in) and `bridge.log` (MCP server). Settings (no secrets):
`%LOCALAPPDATA%\RevitCopilot\settings.json` and `panel.json`. If the AI keeps doing something you do not want, look
for a wrong line in `knowledge\rules.md` or `style.md` and delete it.

### Using the Revit MCP server from your own apps

With Revit open and the add-in loaded you can also drive Revit from your own Claude Desktop, Claude Code, Codex or
Gemini sessions. Point them at
`C:\Users\<you>\AppData\Roaming\Autodesk\Revit\Addins\2027\RevitCopilot\bridge\RevitCopilotMcp.exe`:

- Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`, full path):
  `{ "mcpServers": { "revit": { "command": "C:\\Users\\<you>\\AppData\\Roaming\\Autodesk\\Revit\\Addins\\2027\\RevitCopilot\\bridge\\RevitCopilotMcp.exe", "args": [] } } }`
- Claude Code: `claude mcp add --scope user revit -- "<path>"`. Codex: `codex mcp add revit -- "<path>"`. Gemini:
  `gemini mcp add --scope user revit "<path>"`.

Approvals still appear in the Revit panel. These apps do not get the panel's building instructions, so the panel is
the better place to build.

---

## 16. Verification status and first-run checklist

| Part | State |
|---|---|
| Build | Compiles with the .NET 10 SDK against the Revit 2027 assemblies; `scripts\build.ps1` assembles and checks the package (manifest, required files, no Autodesk DLLs, `RevitCopilotMcp.exe --version`). Install and uninstall were checked in preview mode (`-WhatIf`) only. |
| Without Revit | Automated tests cover the instructions, plan validation, learning, recovery journals, the pipe connection, the MCP server (driven by the official MCP client against a stand-in Revit), the AI apps' command lines and output parsing, and the panel (rendered off-screen). |
| **Inside Revit** | **Not run yet:** loading, the ribbon tab and dockable panel, every tool that reads or changes the model, undo grouping, approvals, Quick Ask and Learn from me are compile-verified only. |

First run:

1. Run `scripts\install.ps1` (section 2), then start Revit 2027 and choose **Always Load**.
2. Open a new project. The panel should be docked on the right; the **AI Copilot** tab should show **AI Copilot**,
   **Quick Ask**, **AI Button** and **Status**. Click **Status**: it should show the pipe, the tool count and the bridge
   as found. Ask *"which door and window families are loaded?"*: when the answer is none, load some
   (Troubleshooting) before building.
3. Pick **Claude** (signed in). Ask *"What is in this model?"*: expect the levels, units and element counts.
4. Ask *"Make a 10 x 12 ft room with 9 inch walls, a door and a window."* Expect the room table and "Shall I build
   this?". Choose *Build it* and watch (Watch mode: walls appear one by one). Press **Ctrl+Z** once and check that one
   whole request disappears (Undo list: `AI Copilot: ...`).
5. Ask *"Delete the window."*: expect an **Approval needed** card; **Reject** and check the window is still there.
6. Ask for a full plan (*"Ground floor plan for a 30x40 east-facing plot, 2 bedrooms, parking, dog-legged stair"*),
   then *"dimensions and tags"*, *"the four elevations and a section through the stair"* (views, not drawn lines), and
   *"make the drawing set on A3 and export it to PDF"* (approve; the PDF is in `Documents\RevitCopilot Exports`).
7. Repeat step 3 with **ChatGPT** and **Gemini**.
8. Tabs: open a second model, click **+**, ask for a small room there while the first tab is working; check
   **2nd in line** and that **Stop** in one tab does not stop the other.
9. Learning: say *"toilets must be at least 5 by 7 feet"* and check `knowledge\rules.md`; try **Start learning**, place a
   wall and a door by hand, **Stop & learn**, and check the file in `knowledge\recordings\`.
10. If anything fails, keep `%LOCALAPPDATA%\RevitCopilot\logs\addin.log` and `bridge.log` (or run
    `scripts\copilot-log.ps1 -Report -Save report.txt`) and describe what you saw.
