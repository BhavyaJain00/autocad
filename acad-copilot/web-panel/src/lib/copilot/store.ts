import { DEFAULT_MODEL, DEFAULT_SETTINGS, PROVIDERS } from "./data";
import type {
  ActivityRow,
  AgentEvent,
  ApprovalDecision,
  Attachment,
  ChatItem,
  ChatTab,
  Drawing,
  LearningState,
  PanelSettings,
  Provider,
  ProviderId,
  QuickPrompt,
} from "./types";

/** Panel state. The reducer is pure: every id it needs arrives in the action (made in event handlers). */
export interface PanelState {
  tabs: ChatTab[];
  activeTabId: string;
  providers: Provider[];
  providerId: ProviderId;
  models: Record<ProviderId, string | null>;
  settings: PanelSettings;
  savedPrompts: QuickPrompt[];
  learning: { state: LearningState; elapsedSeconds: number; commands: number; objects: number };
  settingsOpen: boolean;
  toast: { id: string; text: string; tone: "info" | "error" } | null;
  hydrated: boolean;
}

export type PanelAction =
  | { type: "hydrate"; settings?: Partial<PanelSettings>; savedPrompts?: QuickPrompt[]; providerId?: ProviderId; models?: Partial<Record<ProviderId, string | null>> }
  | { type: "tab-add"; id: string; drawing: Drawing }
  | { type: "tab-close"; id: string; replacementId: string }
  | { type: "tab-select"; id: string }
  | { type: "tab-reset"; id: string }
  | { type: "draft"; tabId: string; text: string }
  | { type: "attachments-add"; tabId: string; attachments: Attachment[] }
  | { type: "attachment-remove"; tabId: string; attachmentId: string }
  | { type: "send"; tabId: string; itemId: string; text: string; attachments: Attachment[] }
  | { type: "queue-add"; tabId: string; id: string; text: string }
  | { type: "queue-remove"; tabId: string; id: string }
  | { type: "queue-clear"; tabId: string }
  | { type: "agent-event"; tabId: string; event: AgentEvent; newId: string }
  | { type: "turn-stopped"; tabId: string; noticeId: string }
  | { type: "turn-ended"; tabId: string }
  | { type: "approval-decide"; tabId: string; itemId: string; decision: ApprovalDecision }
  | { type: "toggle-collapse"; tabId: string; itemId: string }
  | { type: "provider"; id: ProviderId }
  | { type: "model"; providerId: ProviderId; model: string | null }
  | { type: "settings"; patch: Partial<PanelSettings> }
  | { type: "settings-open"; open: boolean }
  | { type: "prompt-save"; prompt: QuickPrompt }
  | { type: "prompt-delete"; id: string }
  | { type: "learning"; state: LearningState }
  | { type: "learning-tick"; addCommand: boolean }
  | { type: "toast"; toast: PanelState["toast"] };

export const FIRST_TAB_ID = "tab-1";

export function newTab(id: string, drawing: Drawing): ChatTab {
  return { id, title: "New chat", drawing, items: [], busy: false, queue: [], draft: "", attachments: [] };
}

export const initialState: PanelState = {
  tabs: [newTab(FIRST_TAB_ID, { name: "Drawing1.dwg", isClosed: false })],
  activeTabId: FIRST_TAB_ID,
  providers: PROVIDERS,
  providerId: "claude",
  models: { ...DEFAULT_MODEL },
  settings: DEFAULT_SETTINGS,
  savedPrompts: [],
  learning: { state: "off", elapsedSeconds: 0, commands: 0, objects: 0 },
  settingsOpen: false,
  toast: null,
  hydrated: false,
};

/** "Draw the ground floor plan for a 30' x 40'..." -> "Draw the ground floor plan" */
function titleFrom(text: string) {
  const firstLine = text.split("\n")[0].replace(/\s+/g, " ").trim();
  if (firstLine.length <= 28) return firstLine || "New chat";
  const cut = firstLine.slice(0, 28);
  const space = cut.lastIndexOf(" ");
  return (space > 12 ? cut.slice(0, space) : cut) + "…";
}

function mapTab(state: PanelState, tabId: string, update: (tab: ChatTab) => ChatTab): PanelState {
  return { ...state, tabs: state.tabs.map((t) => (t.id === tabId ? update(t) : t)) };
}

function withoutThinking(items: ChatItem[]) {
  return items.filter((i) => i.kind !== "thinking");
}

function applyEvent(tab: ChatTab, event: AgentEvent, newId: string, providerId: ProviderId): ChatTab {
  const items = event.type === "thinking" ? tab.items : withoutThinking(tab.items);
  const last = items.at(-1);

  switch (event.type) {
    case "thinking":
      return { ...tab, items: [...items, { kind: "thinking", id: newId, provider: providerId }] };

    case "plan":
      return {
        ...tab,
        items: [
          ...items,
          {
            kind: "plan",
            id: newId,
            title: event.title,
            collapsed: false,
            steps: event.steps.map((text, i) => ({ id: `${newId}-${i}`, text, state: "pending" as const })),
          },
        ],
      };

    case "plan-step": {
      const planIndex = items.findLastIndex((i) => i.kind === "plan");
      if (planIndex < 0) return { ...tab, items };
      const plan = items[planIndex];
      if (plan.kind !== "plan") return { ...tab, items };
      const steps = plan.steps.map((s, i) => (i === event.index ? { ...s, state: event.state } : s));
      return { ...tab, items: items.map((it, i) => (i === planIndex ? { ...plan, steps } : it)) };
    }

    case "activity-start": {
      const row: ActivityRow = { ...event.row, state: "running" };
      if (last?.kind === "activity") {
        return { ...tab, items: [...items.slice(0, -1), { ...last, rows: [...last.rows, row] }] };
      }
      return { ...tab, items: [...items, { kind: "activity", id: newId, rows: [row], collapsed: false }] };
    }

    case "activity-end":
      return {
        ...tab,
        items: items.map((it) =>
          it.kind === "activity" && it.rows.some((r) => r.id === event.rowId)
            ? {
                ...it,
                rows: it.rows.map((r) =>
                  r.id === event.rowId ? { ...r, state: event.state, outcome: event.outcome ?? r.outcome } : r,
                ),
              }
            : it,
        ),
      };

    case "approval":
      return {
        ...tab,
        items: [
          ...items,
          { kind: "approval", id: newId, command: event.command, reason: event.reason, details: event.details },
        ],
      };

    case "text":
      if (last?.kind === "assistant" && last.streaming) {
        return { ...tab, items: [...items.slice(0, -1), { ...last, text: last.text + event.delta }] };
      }
      return {
        ...tab,
        items: [...items, { kind: "assistant", id: newId, text: event.delta, streaming: true, provider: providerId }],
      };

    case "done":
      return { ...tab, items: items.map((it) => (it.kind === "assistant" && it.streaming ? { ...it, streaming: false } : it)) };

    case "failed":
      return {
        ...tab,
        items: [
          ...items.map((it) => (it.kind === "assistant" && it.streaming ? { ...it, streaming: false } : it)),
          { kind: "notice", id: newId, text: event.message, tone: "error" },
        ],
      };
  }
}

export function reducer(state: PanelState, action: PanelAction): PanelState {
  switch (action.type) {
    case "hydrate":
      return {
        ...state,
        hydrated: true,
        settings: { ...state.settings, ...action.settings },
        savedPrompts: action.savedPrompts ?? state.savedPrompts,
        providerId: action.providerId ?? state.providerId,
        models: { ...state.models, ...action.models },
      };

    case "tab-add":
      return { ...state, tabs: [...state.tabs, newTab(action.id, action.drawing)], activeTabId: action.id };

    case "tab-close": {
      const index = state.tabs.findIndex((t) => t.id === action.id);
      if (index < 0) return state;
      if (state.tabs.length === 1) {
        const drawing = state.tabs[0].drawing;
        return { ...state, tabs: [newTab(action.replacementId, drawing)], activeTabId: action.replacementId };
      }
      const tabs = state.tabs.filter((t) => t.id !== action.id);
      const activeTabId =
        state.activeTabId === action.id ? tabs[Math.min(index, tabs.length - 1)].id : state.activeTabId;
      return { ...state, tabs, activeTabId };
    }

    case "tab-select":
      return { ...state, activeTabId: action.id };

    case "tab-reset":
      return mapTab(state, action.id, (t) => ({ ...newTab(t.id, t.drawing), draft: t.draft }));

    case "draft":
      return mapTab(state, action.tabId, (t) => ({ ...t, draft: action.text }));

    case "attachments-add":
      return mapTab(state, action.tabId, (t) => ({ ...t, attachments: [...t.attachments, ...action.attachments] }));

    case "attachment-remove":
      return mapTab(state, action.tabId, (t) => ({
        ...t,
        attachments: t.attachments.filter((a) => a.id !== action.attachmentId),
      }));

    case "send":
      return mapTab(state, action.tabId, (t) => ({
        ...t,
        title: t.items.length === 0 && t.title === "New chat" ? titleFrom(action.text) : t.title,
        busy: true,
        items: [...t.items, { kind: "user", id: action.itemId, text: action.text, attachments: action.attachments }],
      }));

    case "queue-add":
      return mapTab(state, action.tabId, (t) => ({ ...t, queue: [...t.queue, { id: action.id, text: action.text }] }));

    case "queue-remove":
      return mapTab(state, action.tabId, (t) => ({ ...t, queue: t.queue.filter((q) => q.id !== action.id) }));

    case "queue-clear":
      return mapTab(state, action.tabId, (t) => ({ ...t, queue: [] }));

    case "agent-event":
      return mapTab(state, action.tabId, (t) => applyEvent(t, action.event, action.newId, state.providerId));

    case "turn-stopped":
      return mapTab(state, action.tabId, (t) => ({
        ...t,
        busy: false,
        items: [
          ...withoutThinking(t.items).map((it): ChatItem => {
            if (it.kind === "assistant" && it.streaming) return { ...it, streaming: false };
            if (it.kind === "activity")
              return { ...it, rows: it.rows.map((r) => (r.state === "running" ? { ...r, state: "stopped" as const } : r)) };
            if (it.kind === "approval" && !it.decision) return { ...it, decision: "rejected" };
            if (it.kind === "plan")
              return { ...it, steps: it.steps.map((s) => (s.state === "active" ? { ...s, state: "pending" as const } : s)) };
            return it;
          }),
          { kind: "notice", id: action.noticeId, text: "Stopped. Ctrl+Z in AutoCAD undoes the last step.", tone: "warning" },
        ],
      }));

    case "turn-ended":
      return mapTab(state, action.tabId, (t) => ({ ...t, busy: false, items: withoutThinking(t.items) }));

    case "approval-decide":
      return mapTab(state, action.tabId, (t) => ({
        ...t,
        items: t.items.map((it) => (it.id === action.itemId && it.kind === "approval" ? { ...it, decision: action.decision } : it)),
      }));

    case "toggle-collapse":
      return mapTab(state, action.tabId, (t) => ({
        ...t,
        items: t.items.map((it) =>
          it.id === action.itemId && (it.kind === "activity" || it.kind === "plan") ? { ...it, collapsed: !it.collapsed } : it,
        ),
      }));

    case "provider":
      return { ...state, providerId: action.id };

    case "model":
      return { ...state, models: { ...state.models, [action.providerId]: action.model } };

    case "settings":
      return { ...state, settings: { ...state.settings, ...action.patch } };

    case "settings-open":
      return { ...state, settingsOpen: action.open };

    case "prompt-save": {
      const exists = state.savedPrompts.some((p) => p.id === action.prompt.id);
      return {
        ...state,
        savedPrompts: exists
          ? state.savedPrompts.map((p) => (p.id === action.prompt.id ? action.prompt : p))
          : [...state.savedPrompts, action.prompt],
      };
    }

    case "prompt-delete":
      return { ...state, savedPrompts: state.savedPrompts.filter((p) => p.id !== action.id) };

    case "learning":
      return {
        ...state,
        learning:
          action.state === "recording" && state.learning.state === "off"
            ? { state: "recording", elapsedSeconds: 0, commands: 0, objects: 0 }
            : { ...state.learning, state: action.state },
      };

    case "learning-tick":
      if (state.learning.state !== "recording") return state;
      return {
        ...state,
        learning: {
          ...state.learning,
          elapsedSeconds: state.learning.elapsedSeconds + 1,
          commands: state.learning.commands + (action.addCommand ? 1 : 0),
          objects: state.learning.objects + (action.addCommand ? 2 : 0),
        },
      };

    case "toast":
      return { ...state, toast: action.toast };
  }
}
