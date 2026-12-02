/**
 * Types of the AI Copilot panel. They mirror the WPF panel's view models (src/AcadCopilot.Plugin/ViewModels) so a real
 * AutoCAD bridge can feed the same shapes later; the browser build uses the mock backend in ./mock-backend.ts.
 */

export type ProviderId = "claude" | "chatgpt" | "gemini";

export type ProviderState = "signed-in" | "signed-out" | "not-installed" | "checking";

export interface ModelChoice {
  /** CLI model id; null = the CLI's own default. */
  id: string | null;
  label: string;
}

export interface Provider {
  id: ProviderId;
  displayName: string;
  /** Official command-line app it drives ("claude", "codex", "gemini"). */
  cli: string;
  state: ProviderState;
  /** Account shown when signed in. */
  account?: string;
  /** Subscription shown when signed in ("Claude Max"). */
  plan?: string;
  models: ModelChoice[];
}

export type Speed = "watch" | "fast";

export type ThemeChoice = "dark" | "light" | "system";

export type ApprovalMode = "ask" | "never";

export interface PanelSettings {
  theme: ThemeChoice;
  approvals: ApprovalMode;
  askBeforeDrawing: boolean;
  switchAiWhenOneStops: boolean;
  secondOpinion: boolean;
  tutorMode: boolean;
  webResearch: boolean;
  focusMode: boolean;
  followDrawing: boolean;
  quickAskButton: boolean;
  voiceAutoSend: boolean;
  voiceLanguage: string;
  speed: Speed;
}

export interface QuickPrompt {
  id: string;
  title: string;
  text: string;
  builtIn: boolean;
}

export interface Drawing {
  name: string;
  isClosed: boolean;
}

export interface Attachment {
  id: string;
  name: string;
  kind: "image" | "pdf" | "file";
  size: number;
  /** Object URL for image previews (revoked when removed). */
  previewUrl?: string;
}

export type ActivityState = "running" | "succeeded" | "failed" | "stopped";

export interface ActivityRow {
  id: string;
  /** Tool name (run_commands, capture_view, get_drawing_info ...). */
  tool: string;
  title: string;
  /** Muted text after the title: "12 commands", "layer A-WALL". */
  summary?: string;
  /** Outcome after it finished: "Created 14 objects". */
  outcome?: string;
  state: ActivityState;
  /** AutoCAD commands typed by run_commands, shown when the row is expanded. */
  commands?: string[];
  /** capture_view: show the drawing preview. */
  preview?: boolean;
}

export type PlanStepState = "pending" | "active" | "done";

export interface PlanStep {
  id: string;
  text: string;
  state: PlanStepState;
}

export type ApprovalDecision = "approved" | "rejected" | "always";

export type ChatItem =
  | { kind: "user"; id: string; text: string; attachments: Attachment[]; queued?: boolean }
  | { kind: "assistant"; id: string; text: string; streaming: boolean; provider: ProviderId }
  | { kind: "thinking"; id: string; provider: ProviderId }
  | { kind: "activity"; id: string; rows: ActivityRow[]; collapsed: boolean }
  | { kind: "plan"; id: string; title: string; steps: PlanStep[]; collapsed: boolean }
  | {
      kind: "approval";
      id: string;
      command: string;
      reason: string;
      details: string;
      decision?: ApprovalDecision;
    }
  | { kind: "notice"; id: string; text: string; tone: "info" | "warning" | "error" | "success" };

export interface QueuedRequest {
  id: string;
  text: string;
}

export interface ChatTab {
  id: string;
  title: string;
  drawing: Drawing;
  items: ChatItem[];
  busy: boolean;
  queue: QueuedRequest[];
  /** Message box text, kept per tab. */
  draft: string;
  attachments: Attachment[];
}

export type LearningState = "off" | "recording" | "paused" | "confirm-discard" | "saving";

/** Events a turn streams back to the panel (same idea as the C# AgentEvent stream). */
export type AgentEvent =
  | { type: "thinking" }
  | { type: "plan"; title: string; steps: string[] }
  | { type: "plan-step"; index: number; state: PlanStepState }
  | { type: "activity-start"; row: Omit<ActivityRow, "state"> }
  | { type: "activity-end"; rowId: string; state: ActivityState; outcome?: string }
  | { type: "approval"; command: string; reason: string; details: string }
  | { type: "text"; delta: string }
  | { type: "done" }
  | { type: "failed"; message: string };

export interface TurnRequest {
  provider: ProviderId;
  model: string | null;
  text: string;
  attachments: Attachment[];
  drawing: Drawing;
  speed: Speed;
  webResearch: boolean;
  tutorMode: boolean;
  approvals: ApprovalMode;
}

/**
 * What the panel needs from the host. The browser preview uses the mock; inside AutoCAD a WebView2 bridge would forward
 * these calls to the C# CopilotBackend (CLI runners + MCP bridge).
 */
export interface CopilotBackend {
  /** Runs one turn; resolves approvals through waitForApproval. Stops when signal aborts. */
  runTurn(
    request: TurnRequest,
    signal: AbortSignal,
    waitForApproval: () => Promise<ApprovalDecision>,
  ): AsyncIterable<AgentEvent>;
  /** Lets the user click points in the drawing; resolves with the text inserted into the message. */
  pickPoints(signal: AbortSignal): Promise<string | null>;
  /** Opens the official CLI sign-in (a terminal window inside AutoCAD). */
  signIn(provider: ProviderId): Promise<void>;
}
