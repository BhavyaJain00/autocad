import type { PanelSettings, Provider, ProviderId, QuickPrompt } from "./types";

/** Texts and options copied from the WPF panel so both panels say the same thing. */

export const PRODUCT = "AutoCAD 2027";

export const PROVIDERS: Provider[] = [
  {
    id: "claude",
    displayName: "Claude",
    cli: "claude",
    state: "signed-in",
    account: "you@example.com",
    plan: "Claude Max",
    models: [
      { id: null, label: "Default" },
      { id: "fable", label: "Fable" },
      { id: "opus", label: "Opus" },
      { id: "sonnet", label: "Sonnet" },
      { id: "haiku", label: "Haiku" },
    ],
  },
  {
    id: "chatgpt",
    displayName: "ChatGPT",
    cli: "codex",
    state: "signed-in",
    account: "you@example.com",
    plan: "ChatGPT Plus",
    // The real list comes from the Codex CLI's model catalogue at run time.
    models: [{ id: null, label: "Default" }],
  },
  {
    id: "gemini",
    displayName: "Gemini",
    cli: "gemini",
    state: "signed-in",
    account: "you@example.com",
    plan: "Google account",
    models: [
      { id: null, label: "Default" },
      { id: "auto", label: "Auto" },
      { id: "pro", label: "Pro" },
      { id: "flash", label: "Flash" },
      { id: "flash-lite", label: "Flash-Lite" },
    ],
  },
];

/** Model each provider starts on (the WPF panel remembers the last choice). */
export const DEFAULT_MODEL: Record<ProviderId, string | null> = {
  claude: "opus",
  chatgpt: null,
  gemini: null,
};

export const LEARN_STYLE_PROMPT = "Learn my style from this drawing";

/** Exactly this short text: the session recognises it and runs a second-opinion review by another AI. */
export const REVIEW_PROMPT = "Review this plan";

export const EXAMPLE_PROMPTS = [
  "Draw the ground floor plan for a 30' x 40' east-facing plot: car parking, living, kitchen, 2 bedrooms, 1 toilet, staircase",
  "Draw the front elevation of this plan",
  "Add dimensions to the plan",
  "What is in this drawing?",
  LEARN_STYLE_PROMPT,
];

export const BUILT_IN_QUICK_PROMPTS: QuickPrompt[] = [
  {
    id: "builtin-plan-30x40",
    title: "30x40 G+1 standard plan",
    text: 'Draw a standard G+1 house for a 30\' x 40\' east-facing plot. Ground floor: car parking, living, kitchen, 1 bedroom, 1 toilet and the staircase. First floor: 2 bedrooms with attached toilets, a family lounge and a balcony. Show me the room schedule first and wait for "Draw it".',
    builtIn: true,
  },
  {
    id: "builtin-dimensions",
    title: "Add dimensions",
    text: "Add dimensions to this plan: overall sizes, every room and the wall openings, on layer A-ANNO-DIMS with the ARCH-48 style.",
    builtIn: true,
  },
  { id: "builtin-review", title: "Review this plan", text: REVIEW_PROMPT, builtIn: true },
  { id: "builtin-learn-style", title: "Learn my style from this drawing", text: LEARN_STYLE_PROMPT, builtIn: true },
  {
    id: "builtin-plot-pdf",
    title: "Plot to PDF",
    text: "Plot the sheets to one PDF with plot_to_pdf (create the sheets with create_sheets first if there are none).",
    builtIn: true,
  },
  {
    id: "builtin-electrical-draft",
    title: "Electrical layout (draft)",
    text: "Draw a first-draft electrical layout of this floor plan for my electrician: switchboards, lights, fans, sockets, AC and geyser points, DB, with the legend and the draft note.",
    builtIn: true,
  },
  {
    id: "builtin-colour-elevation",
    title: "Colour elevation + PNG",
    text: "Make a colour presentation version of this elevation (soft palette, sky, ground and shadows) and export it as a PNG I can share.",
    builtIn: true,
  },
  {
    id: "builtin-full-set",
    title: "Full drawing set from this plan",
    text: "Make the full drawing set from this approved ground floor plan: plan it with plan_full_set, then draft the other floors, front, rear and side elevations, the section through the stair, the site plan, furniture layouts, the door/window schedule and the area statement stage by stage, then arrange_drawings and create_sheets (A3). Ask me before the PDF.",
    builtIn: true,
  },
];

export const DEFAULT_SETTINGS: PanelSettings = {
  theme: "dark",
  approvals: "ask",
  askBeforeDrawing: true,
  switchAiWhenOneStops: true,
  secondOpinion: false,
  tutorMode: false,
  webResearch: true,
  focusMode: false,
  followDrawing: true,
  quickAskButton: true,
  voiceAutoSend: false,
  voiceLanguage: "en-IN",
  speed: "fast",
};

export const VOICE_LANGUAGES = [
  { id: "en-IN", label: "English (India)" },
  { id: "en-US", label: "English (United States)" },
  { id: "en-GB", label: "English (United Kingdom)" },
  { id: "hi-IN", label: "Hindi (India)" },
];

/** (running, done, plain) titles of tool rows, as in ToolActivityText. Plain is used for failed or stopped calls. */
export const TOOL_TITLES: Record<string, [running: string, done: string, plain: string]> = {
  capture_view: ["Looking at the drawing", "Looked at the drawing", "Look at the drawing"],
  get_drawing_info: ["Reading the drawing info", "Read the drawing info", "Read the drawing info"],
  list_layers: ["Listing layers", "Listed layers", "List layers"],
  list_entities: ["Listing objects", "Listed objects", "List objects"],
  get_entity: ["Reading an object", "Read an object", "Read an object"],
  get_sysvars: ["Reading system variables", "Read system variables", "Read system variables"],
  get_selection: ["Reading your selection", "Read your selection", "Read your selection"],
  web_search: ["Searching the web", "Searched the web", "Search the web"],
  plot_to_pdf: ["Plotting to PDF", "Plotted to PDF", "Plot to PDF"],
  learn_style_from_drawing: [
    "Learning your style from this drawing",
    "Learned your style from this drawing",
    "Learn your style from this drawing",
  ],
  check_drawing: ["Checking the drawing", "Checked the drawing", "Check the drawing"],
  list_recordings: ["Looking for your recordings", "Looked at your recordings", "Look at your recordings"],
  read_recording: ["Reading your recording", "Read your recording", "Read your recording"],
};

export const LEARNING_BANNER = "Teach it by drawing: it learns from your own commands";

export const LEARNING_TOOLTIP =
  "Records your own work in AutoCAD (commands, what you type, the objects you draw) until you stop it. The AI's own commands are never recorded. Stop & learn saves it on this PC and asks the AI to learn your way of drawing from it.";

export const COMPOSER_HINT = "Enter sends, Shift+Enter adds a new line";
