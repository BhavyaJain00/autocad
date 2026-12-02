import { PROVIDERS, LEARN_STYLE_PROMPT, REVIEW_PROMPT } from "./data";
import type { AgentEvent, ApprovalDecision, CopilotBackend, ProviderId, TurnRequest } from "./types";

/**
 * Browser stand-in for the C# CopilotBackend. It plays realistic turns (plan, AutoCAD commands typed through
 * run_commands, looking at the drawing, approvals, streamed answer) so the panel can be built and reviewed without
 * AutoCAD. Replace it with a WebView2 bridge implementation of CopilotBackend to drive the real thing.
 */

class AbortedError extends Error {
  constructor() {
    super("Stopped");
    this.name = "AbortError";
  }
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(new AbortedError());
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", onAbort);
      resolve();
    }, ms);
    const onAbort = () => {
      clearTimeout(timer);
      reject(new AbortedError());
    };
    signal.addEventListener("abort", onAbort, { once: true });
  });
}

let rowCounter = 0;
const nextRowId = () => `row-${++rowCounter}`;

interface Step {
  tool: string;
  title?: string;
  summary?: string;
  commands?: string[];
  outcome?: string;
  preview?: boolean;
  /** Plan step this row completes. */
  completesStep?: number;
}

interface Scenario {
  plan?: { title: string; steps: string[] };
  approval?: { command: string; reason: string; details: string };
  steps: Step[];
  answer: string;
  rejectedAnswer?: string;
}

function providerName(id: ProviderId) {
  return PROVIDERS.find((p) => p.id === id)?.displayName ?? "The AI";
}

function scenarioFor(request: TurnRequest): Scenario {
  const text = request.text.toLowerCase();
  const drawing = request.drawing.name;

  if (text.trim() === LEARN_STYLE_PROMPT.toLowerCase()) {
    return {
      steps: [
        { tool: "get_drawing_info", summary: drawing },
        { tool: "list_layers", summary: "18 layers" },
        { tool: "learn_style_from_drawing", outcome: "Saved 6 style rules" },
      ],
      answer:
        "I learned your drawing style from **" +
        drawing +
        "** and saved it on this PC. I'll use it in every chat:\n\n" +
        "- **Walls:** 9\" outer, 4½\" inner, on `A-WALL` (colour 7)\n" +
        "- **Text:** `ROMANS` style, 6\" high room names on `A-ANNO-TEXT`\n" +
        "- **Dimensions:** `ARCH-48` style on `A-ANNO-DIMS`\n" +
        "- **Doors:** 3'-0\" main, 2'-6\" toilets, with swing arcs on `A-DOOR`\n\n" +
        'Say "forget ..." any time to remove a rule.',
    };
  }

  if (/\brecording\b/.test(text)) {
    return {
      steps: [
        { tool: "list_recordings", title: "Looked at your recordings", summary: "1 new" },
        { tool: "read_recording", title: "Read your recording", outcome: "Found 3 habits" },
      ],
      answer:
        "Learned from your recording and saved it on this PC:\n\n" +
        "- You draw walls with `PLINE` then `OFFSET` 9\", not `MLINE`\n" +
        "- You put doors in with `BREAK` + `ARC`, swing towards the wall\n" +
        "- Room names go in the room centre, 6\" high, size on a second line\n\n" +
        "I'll draft the same way from now on.",
    };
  }

  if (text.trim() === REVIEW_PROMPT.toLowerCase()) {
    return {
      steps: [
        { tool: "get_drawing_info", summary: drawing },
        { tool: "check_drawing", outcome: "2 findings" },
        { tool: "capture_view", preview: true },
      ],
      answer:
        "**Second opinion:** the plan works, with two things to fix.\n\n" +
        "- **[major]** The toilet door opens into the kitchen → move it to the passage wall.\n" +
        "- **[minor]** Bedroom 2 window is 3'-0\" wide → make it 4'-0\" for light and air.\n\n" +
        "Say **Fix these** and I'll correct them stage by stage.",
    };
  }

  // "Plot" as a verb ("plot to PDF", "plot the sheets"), not the land plot in "30' x 40' east-facing plot".
  if (/\bplot(ting)? (to|the|this|it|all|sheets?|layouts?)\b|\bpdf\b|\bexport\b|\bprint\b/.test(text)) {
    return {
      approval: {
        command: "PLOT",
        reason: "Plotting writes a PDF file to your Documents folder.",
        details: `-PLOT  Layout: A3 sheet  Device: DWG To PDF.pc3  File: Documents\\AcadCopilot Exports\\${drawing.replace(/\.dwg$/i, "")}.pdf`,
      },
      steps: [
        { tool: "get_drawing_info", summary: drawing },
        { tool: "plot_to_pdf", summary: "1 sheet, A3", outcome: "Saved 1 page" },
      ],
      answer:
        "Plotted the sheet to **" +
        drawing.replace(/\.dwg$/i, ".pdf") +
        "** in *Documents\\AcadCopilot Exports* (A3, monochrome, 1:48).",
      rejectedAnswer: "Okay, nothing was plotted. Tell me when you want the PDF.",
    };
  }

  if (/what('?s| is) in|describe|explain this drawing/.test(text)) {
    return {
      steps: [
        { tool: "get_drawing_info", summary: drawing },
        { tool: "list_layers", summary: "18 layers" },
        { tool: "list_entities", summary: "model space" },
        { tool: "capture_view", preview: true },
      ],
      answer:
        "**" +
        drawing +
        "** has a ground floor plan of a 30' × 40' east-facing house:\n\n" +
        "- **Rooms:** car parking, living, kitchen, 2 bedrooms, 1 toilet and a dog-legged stair\n" +
        "- **Walls:** 214 lines and polylines on `A-WALL` (9\" outer, 4½\" inner)\n" +
        "- **Openings:** 7 doors and 9 windows\n" +
        "- **Annotation:** room names and sizes; no dimensions yet\n\n" +
        "Want me to add dimensions?",
    };
  }

  if (/dimension/.test(text)) {
    return {
      plan: { title: "Add dimensions", steps: ["Set up the dimension layer and style", "Overall sizes", "Rooms and openings"] },
      steps: [
        { tool: "get_drawing_info", summary: drawing },
        {
          tool: "run_commands",
          title: "Dimension layer and style",
          commands: ["-LAYER M A-ANNO-DIMS C 2  ", "-DIMSTYLE R ARCH-48"],
          outcome: "Set layer A-ANNO-DIMS",
          completesStep: 0,
        },
        {
          tool: "run_commands",
          title: "Overall dimensions",
          commands: ["DIMLINEAR 0,0 30',0 @0,-4'", "DIMLINEAR 30',0 30',40' @4',0", "DIMCONTINUE"],
          outcome: "Created 4 dimensions",
          completesStep: 1,
        },
        {
          tool: "run_commands",
          title: "Room and opening dimensions",
          commands: ["DIMLINEAR 9\",9\" 12'-9\",9\" @0,-2'", "DIMCONTINUE 23'-3\",9\"", "DIMCONTINUE 29'-3\",9\""],
          outcome: "Created 22 dimensions",
          completesStep: 2,
        },
        { tool: "capture_view", preview: true },
      ],
      answer:
        "Added **26 dimensions** on `A-ANNO-DIMS` with the `ARCH-48` style: overall sizes on all four sides, every room, and the wall openings. Ctrl+Z undoes any step.",
    };
  }

  if (/elevation/.test(text)) {
    return {
      plan: {
        title: "Front elevation",
        steps: ["Read the plan's openings", "Ground and plinth", "Walls, openings and slabs", "Parapet and finishes"],
      },
      steps: [
        { tool: "list_entities", summary: "doors and windows", completesStep: 0 },
        {
          tool: "run_commands",
          title: "Ground line and plinth",
          commands: ["-LAYER M A-ELEV  ", "PLINE 0,-60' 30',-60'", "RECTANG 0,-60' 30',-58'-6\""],
          outcome: "Created 2 objects",
          completesStep: 1,
        },
        {
          tool: "run_commands",
          title: "Walls, windows and slab bands",
          commands: ["RECTANG 0,-58'-6\" 30',-48'", "RECTANG 4',-55'-6\" 8',-51'-6\"", "-ARRAY L  R 1 3 8'"],
          outcome: "Created 19 objects",
          completesStep: 2,
        },
        {
          tool: "run_commands",
          title: "Parapet and hatches",
          commands: ["RECTANG 0,-48' 30',-45'", "-HATCH P AR-SAND S L  "],
          outcome: "Created 6 objects",
          completesStep: 3,
        },
        { tool: "capture_view", preview: true },
      ],
      answer:
        "Drew the **front elevation** below the plan: plinth (1'-6\"), 10'-6\" floor height, the windows and main door from the plan, slab bands and a 3' parapet. Hatches are on `A-ELEV-PATT` so you can switch them off.",
    };
  }

  // Default: draw a plan, stage by stage.
  const steps: Step[] = [
    { tool: "get_drawing_info", summary: drawing },
    { tool: "list_layers", summary: "0 layers in use" },
    {
      tool: "run_commands",
      title: "Layers and units",
      commands: ["-UNITS 4 16 1 2 0 N", "-LAYER M A-WALL C 7  ", "-LAYER M A-DOOR C 3  ", "-LAYER M A-ANNO-TEXT C 2  "],
      outcome: "Created 6 layers",
      completesStep: 0,
    },
    {
      tool: "run_commands",
      title: "Outer walls",
      summary: "9\" thick",
      commands: ["PLINE 0,0 30',0 30',40' 0,40' C", "OFFSET 9\" (pick the outline) (inside)"],
      outcome: "Created 2 polylines",
      completesStep: 1,
    },
    {
      tool: "run_commands",
      title: "Inner walls",
      summary: "4½\" thick",
      commands: ["LINE 12',9\" 12',39'-3\"", "OFFSET 4-1/2\"", "TRIM", "FILLET R 0"],
      outcome: "Created 18 lines",
    },
    {
      tool: "run_commands",
      title: "Doors and windows",
      commands: ["BREAK 12',14' 12',17'", "ARC C 12',14' 15',14' A 90", "-INSERT WIN-4 30',8' 1 1 90"],
      outcome: "Created 16 openings",
      completesStep: 2,
    },
    {
      tool: "run_commands",
      title: "Room names and sizes",
      commands: ['TEXT J MC 6\',30\' 6" 0 LIVING 12\'X15\'', 'TEXT J MC 22\',30\' 6" 0 KITCHEN 9\'X10\''],
      outcome: "Created 14 texts",
      completesStep: 3,
    },
    { tool: "capture_view", preview: true },
  ];
  if (request.webResearch && /\b(plan|house|vastu|plot)\b/.test(text)) {
    steps.unshift({ tool: "web_search", summary: "30x40 east facing house plan Vastu" });
  }
  return {
    plan: {
      title: "Ground floor plan",
      steps: ["Set units and layers", "Outer walls", "Inner walls and openings", "Room names and sizes"],
    },
    steps,
    answer:
      "Done: the **ground floor plan** of the 30' × 40' east-facing plot is in **" +
      drawing +
      "**.\n\n" +
      "| Room | Size |\n|---|---|\n| Car parking | 11'-3\" × 15' |\n| Living | 12' × 15' |\n| Kitchen | 9' × 10' |\n| Bedroom 1 | 11' × 12' |\n| Bedroom 2 | 10' × 11' |\n| Toilet | 5' × 7' |\n\n" +
      "Walls are on `A-WALL`, doors and windows on `A-DOOR` / `A-GLAZ`. Ctrl+Z undoes any step. Next: **Add dimensions** or **Draw the front elevation**?",
  };
}

function* chunks(text: string): Generator<string> {
  // Streams a few characters at a time, never splitting markdown markers awkwardly mid-word too often.
  let i = 0;
  while (i < text.length) {
    const size = 3 + ((i * 7) % 5);
    yield text.slice(i, i + size);
    i += size;
  }
}

export class MockCopilotBackend implements CopilotBackend {
  async *runTurn(
    request: TurnRequest,
    signal: AbortSignal,
    waitForApproval: () => Promise<ApprovalDecision>,
  ): AsyncIterable<AgentEvent> {
    const pace = request.speed === "watch" ? 2.2 : 1;
    const wait = (ms: number) => sleep(ms * pace, signal);

    try {
      yield { type: "thinking" };
      await sleep(700, signal);

      if (request.drawing.isClosed) {
        yield {
          type: "failed",
          message: `${request.drawing.name} is closed. Open a drawing in AutoCAD, then send your message again.`,
        };
        return;
      }

      const scenario = scenarioFor(request);
      if (scenario.plan) {
        yield { type: "plan", title: scenario.plan.title, steps: scenario.plan.steps };
        yield { type: "plan-step", index: 0, state: "active" };
        await sleep(300, signal);
      }

      let approved = true;
      for (const [index, step] of scenario.steps.entries()) {
        if (scenario.approval && index === 1) {
          if (request.approvals === "ask") {
            yield { type: "approval", ...scenario.approval };
            const decision = await waitForApproval();
            approved = decision !== "rejected";
          }
          if (!approved) break;
        }

        const id = nextRowId();
        yield {
          type: "activity-start",
          row: {
            id,
            tool: step.tool,
            title: step.title ?? "",
            summary: step.summary ?? (step.commands ? `${step.commands.length} commands` : undefined),
            commands: step.commands,
            preview: step.preview,
          },
        };
        await wait(step.tool === "run_commands" ? 1100 + (step.commands?.length ?? 0) * 260 : 650);
        yield { type: "activity-end", rowId: id, state: "succeeded", outcome: step.outcome };

        if (scenario.plan && step.completesStep !== undefined) {
          yield { type: "plan-step", index: step.completesStep, state: "done" };
          const next = step.completesStep + 1;
          if (next < scenario.plan.steps.length) yield { type: "plan-step", index: next, state: "active" };
        }
      }

      const answer = approved ? scenario.answer : (scenario.rejectedAnswer ?? "Okay, I stopped there.");
      const prefix =
        request.tutorMode && approved && scenario.steps.some((s) => s.tool === "run_commands")
          ? "> **Tutor:** `PLINE` draws connected segments as one object; `OFFSET` copies it at a set distance, which is how the wall thickness is made.\n\n"
          : "";
      for (const delta of chunks(prefix + answer)) {
        yield { type: "text", delta };
        await sleep(18, signal);
      }
      yield { type: "done" };
    } catch (error) {
      if (error instanceof AbortedError || signal.aborted) return;
      yield { type: "failed", message: `${providerName(request.provider)} stopped: ${String(error)}` };
    }
  }

  async pickPoints(signal: AbortSignal): Promise<string | null> {
    try {
      await sleep(900, signal);
      return `[point 12'-6",30'-0" (150,360)]`;
    } catch {
      return null;
    }
  }

  async signIn(): Promise<void> {
    // Inside AutoCAD this opens the CLI's official sign-in in a terminal window.
  }
}
