/**
 * Contract between the web panel and AutoCAD (src/AcadCopilot.Plugin/Web/WebPanelBridge.cs).
 *
 * Inside AutoCAD the panel runs in WebView2. The C# bridge owns all state (the WPF view models: tabs, CLI sessions,
 * approvals, queue, learning, voice) and posts a full {@link HostSnapshot} whenever it changes. The page renders it
 * and sends {@link HostCommand}s back with `window.chrome.webview.postMessage(command)`.
 *
 * Keep this file and the C# records in WebPanelProtocol.cs in step. Ids are opaque strings made by the host.
 */

export const PROTOCOL_VERSION = 1;

export type HostTheme = "dark" | "light";

/* ------------------------------------------------------------------ host -> page */

export type HostMessage =
  | { type: "snapshot"; snapshot: HostSnapshot }
  /** Short message shown over the message box (errors of commands that have no place in the chat). */
  | { type: "toast"; text: string; isError: boolean }
  /** Put the caret in the message box (the WPF panel's ComposerFocusRequested). */
  | { type: "focusComposer" };

export interface HostSnapshot {
  v: typeof PROTOCOL_VERSION;
  theme: HostTheme;
  /** "AutoCAD 2027". */
  product: string;
  tabs: HostTab[];
  selectedTabId: string;
  canAddTab: boolean;
  newTabToolTip: string;
  /** "2 of 3 chats working" (empty when not useful). */
  runningText: string;
  /** Close of a working tab waits for "Stop and close" / "Keep". */
  pendingClose: { tabId: string; text: string } | null;
  /** Null when "Learn from me" is not available. */
  learning: HostLearning | null;
  layout: HostLayout;
  /** Null when Quick Ask is not available. */
  quickAsk: { showButton: boolean; shortcut: string } | null;
  /** Null when quick prompts are off. */
  quickPrompts: { builtIns: HostQuickPrompt[]; saved: HostQuickPrompt[] } | null;
  /** The selected tab's conversation (other tabs only appear in {@link tabs}). */
  chat: HostChat;
}

export type HostTabState = "idle" | "working" | "waiting";

export interface HostTab {
  id: string;
  title: string;
  drawingTitle: string;
  isDrawingClosed: boolean;
  state: HostTabState;
  /** "Working", "Waiting for you", "Waiting for AutoCAD" ... null when idle. */
  statusText: string | null;
  toolTip: string;
}

export interface HostLearning {
  state: "off" | "recording" | "paused";
  saving: boolean;
  confirmingDiscard: boolean;
  /** "Learning from you" / "Paused". */
  headline: string;
  /** "0:42 · 12 actions". */
  counters: string;
  discardQuestion: string;
  startToolTip: string;
}

export interface HostLayout {
  canFocus: boolean;
  isFocusMode: boolean;
  focusToolTip: string;
  focusOnOpen: boolean;
  followAiDrawing: boolean;
}

export interface HostQuickPrompt {
  id: string;
  title: string;
  text: string;
  builtIn: boolean;
}

export type HostProviderState = "checking" | "ready" | "signed-out" | "not-installed";

export interface HostProvider {
  /** "Claude" | "Codex" | "Gemini" (C# ProviderId names). */
  id: string;
  /** "Claude", "ChatGPT", "Gemini". */
  name: string;
  state: HostProviderState;
  /** "Signed in · you@example.com", "Not signed in", "codex not installed". */
  statusText: string;
  /** "claude 2.1.3 · Claude Max". */
  detailText: string;
  toolTip: string;
  canSignIn: boolean;
  usable: boolean;
}

export interface HostModel {
  /** "" = the CLI's default model. */
  id: string;
  label: string;
}

export interface HostChat {
  id: string;
  title: string;
  drawingTitle: string;
  isDrawingClosed: boolean;
  providers: HostProvider[];
  selectedProviderId: string;
  models: HostModel[];
  selectedModelId: string;
  busy: boolean;
  /** Status line while the AI works: "Drawing: Outer walls" + "0:42". */
  activity: { text: string; elapsed: string } | null;
  /** Task progress pinned above the message box while the AI works. */
  pinnedPlan: HostPlan | null;
  items: HostItem[];
  /** No AI account is usable: show "Connect an AI account". */
  showSetup: boolean;
  showWelcome: boolean;
  examplePrompts: string[];
  notice: { text: string; isError: boolean } | null;
  composer: HostComposer;
  settings: HostChatSettings;
  hasKnowledgeFolder: boolean;
}

export interface HostComposer {
  text: string;
  /** Increases when the host changed the text itself (voice, Point, queue edit): the page then takes {@link text}. */
  textVersion: number;
  placeholder: string;
  attachments: HostAttachment[];
  canAttach: boolean;
  canSend: boolean;
  canAddToQueue: boolean;
  canPickPoint: boolean;
  isPickingPoint: boolean;
  /** "Click a point in the drawing" banner while a pick runs. */
  pick: { text: string; hint: string } | null;
  /** Objects selected in AutoCAD that go with the next message. */
  selection: { text: string; toolTip: string } | null;
  queue: HostQueue | null;
  voice: HostVoice | null;
  webResearch: boolean;
  webResearchToolTip: string;
  pace: "watch" | "fast";
}

export interface HostAttachment {
  /** Full path (also the id). */
  id: string;
  name: string;
  kind: "image" | "pdf" | "file";
  /** data: URL of a small preview for images, when available. */
  previewUrl: string | null;
}

export interface HostQueue {
  header: string;
  paused: boolean;
  statusText: string;
  items: { id: string; title: string; toolTip: string }[];
}

export interface HostVoice {
  state: "idle" | "starting" | "listening" | "stopping";
  statusText: string;
  micToolTip: string;
  engineNotice: string | null;
  problem: { text: string; isError: boolean; hasSettings: boolean } | null;
}

export interface HostChatSettings {
  approvalMode: "ask" | "never";
  hasFeatures: boolean;
  autoSwitchProvider: boolean;
  askBeforeDrawing: boolean;
  autoReview: boolean;
  tutorMode: boolean;
  webResearch: boolean;
  hasVoice: boolean;
  voiceAutoSend: boolean;
  voiceLanguage: string;
  voiceLanguages: { id: string; label: string }[];
  /** "Claude → ChatGPT → Gemini". */
  providerOrderText: string;
}

export type HostPlanTaskStatus = "pending" | "in-progress" | "completed" | "failed" | "skipped";

export interface HostPlan {
  title: string | null;
  /** "Task Progress (2/5)". */
  header: string;
  done: number;
  total: number;
  /** Task in progress. */
  current: string | null;
  expanded: boolean;
  tasks: { number: number; title: string; status: HostPlanTaskStatus }[];
}

export type ActivityRowState = "running" | "succeeded" | "failed" | "cancelled";
export type CommandStepState = "unknown" | "done" | "warning" | "failed" | "not-run";

export interface HostCommandStep {
  number: number;
  /** "PLINE  0,0 -> 30',0 -> ↵". */
  text: string;
  note: string | null;
  state: CommandStepState;
  problem: string | null;
  autoFixed: string | null;
  toolTip: string;
}

export interface HostActivityRow {
  id: string;
  /** Tool name (run_commands, capture_view ...). */
  name: string;
  kind: "other" | "commands" | "look";
  title: string;
  subtitle: string;
  stepCountText: string | null;
  state: ActivityRowState;
  resultSummary: string | null;
  showResultLine: boolean;
  error: string | null;
  duration: string;
  outcome: string | null;
  warnings: string[];
  /** data: URL of the capture_view picture. */
  picture: string | null;
  checkpointText: string | null;
  exportFileName: string | null;
  hasDetails: boolean;
  expanded: boolean;
  /** Call arguments and result (only filled while expanded). */
  detailsText: string | null;
  steps: HostCommandStep[];
  hasHiddenSteps: boolean;
  moreStepsText: string;
  showAllSteps: boolean;
}

export interface HostQuestion {
  header: string | null;
  question: string;
  multiSelect: boolean;
  allowCustom: boolean;
  otherSelected: boolean;
  customText: string;
  answerText: string;
  options: { label: string; description: string | null; recommended: boolean; selected: boolean }[];
}

export type HostItem =
  | {
      kind: "user";
      id: string;
      text: string;
      attachments: string[];
      selectionNote: string | null;
      fromQueue: boolean;
    }
  | { kind: "assistant"; id: string; text: string; streaming: boolean }
  | {
      kind: "activity";
      id: string;
      expanded: boolean;
      countText: string;
      running: boolean;
      failed: boolean;
      rows: HostActivityRow[];
    }
  | { kind: "plan"; id: string; plan: HostPlan }
  | {
      kind: "question";
      id: string;
      title: string;
      answered: boolean;
      skipped: boolean;
      showSubmit: boolean;
      questions: HostQuestion[];
    }
  | {
      kind: "approval";
      id: string;
      toolTitle: string;
      toolName: string;
      summary: string;
      destructive: boolean;
      showAlways: boolean;
      argumentsText: string | null;
      showDetails: boolean;
      resolved: boolean;
      rejected: boolean;
      decisionText: string;
    }
  | { kind: "error"; id: string; title: string; message: string; showSignIn: boolean; signInText: string }
  | { kind: "footer"; id: string; text: string; outcome: "completed" | "stopped" | "failed" }
  | { kind: "switch"; id: string; message: string; detail: string | null }
  | {
      kind: "review";
      id: string;
      title: string;
      summary: string;
      countText: string;
      clean: boolean;
      findings: { major: boolean; text: string }[];
      fixRequested: boolean;
      fixButtonText: string;
    }
  | {
      kind: "resume";
      id: string;
      title: string;
      subtitle: string;
      summary: string;
      progressText: string;
      remainingTasks: string[];
      open: boolean;
      outcome: string | null;
    };

/* ------------------------------------------------------------------ page -> host */

/** Per-item actions (`{ cmd: "item", itemId, action, ... }`). */
export type HostItemAction =
  | "toggle" // activity group / plan card expand
  | "approve"
  | "reject"
  | "always"
  | "toggleDetails" // approval details
  | "choose" // question option: question + option
  | "other" // question "Other...": question
  | "customText" // question custom text: question + text
  | "submit"
  | "skip"
  | "fix" // review card
  | "resume"
  | "dismiss" // resume card
  | "signIn"; // error card

export type HostRowAction = "toggle" | "toggleSteps" | "openExport";

export type HostSettingKey =
  | "approvalMode" // "ask" | "never"
  | "autoSwitchProvider"
  | "askBeforeDrawing"
  | "autoReview"
  | "tutorMode"
  | "webResearch"
  | "voiceAutoSend"
  | "voiceLanguage" // id
  | "focusOnOpen"
  | "followAiDrawing"
  | "quickAskButton";

export type HostCommand =
  | { cmd: "ready"; v: typeof PROTOCOL_VERSION }
  | { cmd: "tab.select"; tabId: string }
  | { cmd: "tab.new" }
  | { cmd: "tab.close"; tabId: string }
  | { cmd: "tab.confirmClose" }
  | { cmd: "tab.cancelClose" }
  /** Message box text as the user types (debounced). */
  | { cmd: "composer.text"; text: string }
  /** Sends {text} (the message box, a Try prompt or a quick prompt). While busy it is queued by the host. */
  | { cmd: "send"; text: string }
  | { cmd: "queue.add"; text: string }
  | { cmd: "stop" }
  | { cmd: "newChat" }
  | { cmd: "provider.select"; providerId: string }
  | { cmd: "model.select"; modelId: string }
  | { cmd: "provider.signIn"; providerId: string }
  | { cmd: "provider.refresh" }
  /** Opens the Windows file picker. */
  | { cmd: "attach.pick" }
  /** Dropped files: sent with postMessageWithAdditionalObjects(command, files) so the host gets their paths. */
  | { cmd: "attach.files" }
  | { cmd: "attach.remove"; id: string }
  | { cmd: "pace"; pace: "watch" | "fast" }
  | { cmd: "setting"; key: HostSettingKey; value: boolean | string }
  | { cmd: "notice.dismiss" }
  | { cmd: "item"; itemId: string; action: HostItemAction; question?: number; option?: number; text?: string }
  | { cmd: "row"; itemId: string; rowId: string; action: HostRowAction }
  | { cmd: "pinnedPlan.toggle" }
  | { cmd: "queue"; action: "remove" | "up" | "down" | "pause" | "resume" | "clear"; id?: string }
  | { cmd: "quickPrompt.use"; id: string }
  | { cmd: "quickPrompt.save"; id: string | null; title: string; text: string }
  | { cmd: "quickPrompt.delete"; id: string }
  | { cmd: "point.pick" }
  | { cmd: "point.cancel" }
  | { cmd: "selection.dismiss" }
  | { cmd: "voice.toggle" }
  | { cmd: "voice.dismissProblem" }
  | { cmd: "voice.openSettings" }
  | {
      cmd: "learning";
      action: "start" | "pause" | "resume" | "stopAndLearn" | "discard" | "confirmDiscard" | "cancelDiscard";
    }
  | { cmd: "learnStyle" }
  | { cmd: "secondOpinion" }
  | { cmd: "openKnowledgeFolder" }
  | { cmd: "focus.toggle" }
  | { cmd: "quickAsk.resetShortcut" }
  | { cmd: "openUrl"; url: string };
