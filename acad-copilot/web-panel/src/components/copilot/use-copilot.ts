"use client";

import { useCallback, useEffect, useMemo, useReducer, useRef } from "react";
import { MockCopilotBackend } from "@/lib/copilot/mock-backend";
import { initialState, reducer, type PanelState } from "@/lib/copilot/store";
import type {
  ApprovalDecision,
  Attachment,
  CopilotBackend,
  PanelSettings,
  ProviderId,
  QuickPrompt,
} from "@/lib/copilot/types";

const STORAGE = {
  settings: "acadCopilot.settings",
  prompts: "acadCopilot.quickPrompts",
  provider: "acadCopilot.provider",
  models: "acadCopilot.models",
} as const;

let idCounter = 0;
/** Ids for items made in event handlers (never during render). */
export function uid(prefix = "id") {
  idCounter += 1;
  return `${prefix}-${idCounter}`;
}

function readJson<T>(key: string): T | undefined {
  try {
    const raw = window.localStorage.getItem(key);
    return raw ? (JSON.parse(raw) as T) : undefined;
  } catch {
    return undefined;
  }
}

function writeJson(key: string, value: unknown) {
  try {
    window.localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // Storage full or blocked: settings simply are not remembered.
  }
}

export function useCopilot(backend: CopilotBackend = defaultBackend) {
  const [state, dispatch] = useReducer(reducer, initialState);
  const stateRef = useRef<PanelState>(state);
  useEffect(() => {
    stateRef.current = state;
  });

  const controllers = useRef(new Map<string, AbortController>());
  const approvals = useRef(new Map<string, (d: ApprovalDecision) => void>());

  // Restore what the user chose last time.
  useEffect(() => {
    dispatch({
      type: "hydrate",
      settings: readJson<Partial<PanelSettings>>(STORAGE.settings),
      savedPrompts: readJson<QuickPrompt[]>(STORAGE.prompts),
      providerId: readJson<ProviderId>(STORAGE.provider),
      models: readJson<Record<ProviderId, string | null>>(STORAGE.models),
    });
  }, []);

  useEffect(() => {
    if (!state.hydrated) return;
    writeJson(STORAGE.settings, state.settings);
    writeJson(STORAGE.prompts, state.savedPrompts);
    writeJson(STORAGE.provider, state.providerId);
    writeJson(STORAGE.models, state.models);
  }, [state.hydrated, state.settings, state.savedPrompts, state.providerId, state.models]);

  // Theme: dark / light like AutoCAD's, or follow the system.
  useEffect(() => {
    const root = document.documentElement;
    const apply = () => {
      const theme =
        state.settings.theme === "system"
          ? window.matchMedia("(prefers-color-scheme: light)").matches
            ? "light"
            : "dark"
          : state.settings.theme;
      root.dataset.theme = theme;
    };
    apply();
    if (state.settings.theme !== "system") return;
    const media = window.matchMedia("(prefers-color-scheme: light)");
    media.addEventListener("change", apply);
    return () => media.removeEventListener("change", apply);
  }, [state.settings.theme]);

  // Toasts disappear by themselves.
  useEffect(() => {
    if (!state.toast) return;
    const timer = window.setTimeout(() => dispatch({ type: "toast", toast: null }), 3200);
    return () => window.clearTimeout(timer);
  }, [state.toast]);

  // Learning timer (the mock adds a "command" every few seconds; inside AutoCAD the recorder reports real ones).
  useEffect(() => {
    if (state.learning.state !== "recording") return;
    let tick = 0;
    const timer = window.setInterval(() => {
      tick += 1;
      dispatch({ type: "learning-tick", addCommand: tick % 4 === 0 });
    }, 1000);
    return () => window.clearInterval(timer);
  }, [state.learning.state]);

  const showToast = useCallback((text: string, tone: "info" | "error" = "info") => {
    dispatch({ type: "toast", toast: { id: uid("toast"), text, tone } });
  }, []);

  const runTurn = useCallback(
    async (tabId: string, text: string, attachments: Attachment[]) => {
      const current = stateRef.current;
      const tab = current.tabs.find((t) => t.id === tabId);
      if (!tab) return;

      const controller = new AbortController();
      controllers.current.set(tabId, controller);
      dispatch({ type: "send", tabId, itemId: uid("msg"), text, attachments });

      const waitForApproval = () =>
        new Promise<ApprovalDecision>((resolve) => {
          approvals.current.set(tabId, resolve);
          controller.signal.addEventListener("abort", () => resolve("rejected"), { once: true });
        });

      try {
        for await (const event of backend.runTurn(
          {
            provider: current.providerId,
            model: current.models[current.providerId],
            text,
            attachments,
            drawing: tab.drawing,
            speed: current.settings.speed,
            webResearch: current.settings.webResearch,
            tutorMode: current.settings.tutorMode,
            approvals: current.settings.approvals,
          },
          controller.signal,
          waitForApproval,
        )) {
          if (controller.signal.aborted) break;
          dispatch({ type: "agent-event", tabId, event, newId: uid("item") });
        }
      } finally {
        approvals.current.delete(tabId);
        controllers.current.delete(tabId);
        if (controller.signal.aborted) {
          dispatch({ type: "turn-stopped", tabId, noticeId: uid("notice") });
        } else {
          dispatch({ type: "turn-ended", tabId });
          // Next request waiting in this chat's queue starts by itself.
          const next = stateRef.current.tabs.find((t) => t.id === tabId)?.queue[0];
          if (next) {
            dispatch({ type: "queue-remove", tabId, id: next.id });
            window.setTimeout(() => void runTurnRef.current(tabId, next.text, []), 250);
          }
        }
      }
    },
    [backend],
  );
  const runTurnRef = useRef(runTurn);
  useEffect(() => {
    runTurnRef.current = runTurn;
  }, [runTurn]);

  const actions = useMemo(() => {
    /** Sends the message box, or the given text (or queues it while this chat works). */
    const submit = (tabId: string, overrideText?: string) => {
      const tab = stateRef.current.tabs.find((t) => t.id === tabId);
      if (!tab) return;
      const text = (overrideText ?? tab.draft).trim();
      if (!text && tab.attachments.length === 0) return;
      if (tab.busy) {
        if (!text) return;
        dispatch({ type: "queue-add", tabId, id: uid("queue"), text });
        if (overrideText === undefined) dispatch({ type: "draft", tabId, text: "" });
        return;
      }
      const attachments = overrideText === undefined ? tab.attachments : [];
      if (overrideText === undefined) {
        dispatch({ type: "draft", tabId, text: "" });
        for (const a of tab.attachments) dispatch({ type: "attachment-remove", tabId, attachmentId: a.id });
      }
      void runTurn(tabId, text || "Look at the attached files", attachments);
    };

    return {
      dispatch,
      showToast,
      submit,

      stop(tabId: string) {
        controllers.current.get(tabId)?.abort();
      },

      decideApproval(tabId: string, itemId: string, decision: ApprovalDecision) {
        dispatch({ type: "approval-decide", tabId, itemId, decision });
        approvals.current.get(tabId)?.(decision);
        approvals.current.delete(tabId);
      },

      newTab() {
        const active = stateRef.current.tabs.find((t) => t.id === stateRef.current.activeTabId);
        dispatch({ type: "tab-add", id: uid("tab"), drawing: active?.drawing ?? { name: "Drawing1.dwg", isClosed: false } });
      },

      closeTab(tabId: string) {
        controllers.current.get(tabId)?.abort();
        dispatch({ type: "tab-close", id: tabId, replacementId: uid("tab") });
      },

      resetTab(tabId: string) {
        controllers.current.get(tabId)?.abort();
        dispatch({ type: "tab-reset", id: tabId });
      },

      async pickPoints(tabId: string) {
        const controller = new AbortController();
        showToast("Click points in the drawing: Enter when done, Esc cancels.");
        const point = await backend.pickPoints(controller.signal);
        if (!point) return;
        const tab = stateRef.current.tabs.find((t) => t.id === tabId);
        const draft = tab?.draft ?? "";
        dispatch({ type: "draft", tabId, text: draft ? `${draft.trimEnd()} ${point}` : point });
      },

      async signIn(provider: ProviderId) {
        await backend.signIn(provider);
        showToast("Sign in in the terminal window, then come back here.");
      },

      /** Stop & learn: saves the recording, then asks the AI to learn from it. */
      async stopAndLearn(tabId: string) {
        const { commands } = stateRef.current.learning;
        dispatch({ type: "learning", state: "saving" });
        await new Promise((r) => window.setTimeout(r, 1200));
        dispatch({ type: "learning", state: "off" });
        submit(
          tabId,
          `Learn my way of drawing from the recording I just made (${commands} command${commands === 1 ? "" : "s"}).`,
        );
      },
    };
  }, [backend, runTurn, showToast]);

  return { state, actions };
}

const defaultBackend = new MockCopilotBackend();
