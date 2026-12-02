"use client";

import { CircleAlert, Info } from "lucide-react";
import { useEffect, useRef } from "react";
import { LEARN_STYLE_PROMPT } from "@/lib/copilot/data";
import { ChatItemView } from "./chat-items";
import { ChatTabs } from "./chat-tabs";
import { Composer } from "./composer";
import { LearningBar } from "./learning-bar";
import { PanelHeader } from "./panel-header";
import { SettingsSheet } from "./settings-sheet";
import { cn } from "./ui";
import { uid, useCopilot } from "./use-copilot";
import { Welcome } from "./welcome";

/** The AI Copilot panel: chat tabs, learning bar, provider header, conversation and message box. */
export function CopilotPanel({ className }: { className?: string }) {
  const { state, actions } = useCopilot();
  const { dispatch } = actions;
  const tab = state.tabs.find((t) => t.id === state.activeTabId) ?? state.tabs[0];
  const provider = state.providers.find((p) => p.id === state.providerId) ?? state.providers[0];
  const scroller = useRef<HTMLDivElement>(null);
  const stickToBottom = useRef(true);

  // Keep the newest step in view while the AI works, unless the user scrolled up to read.
  const lastItem = tab.items.at(-1);
  const scrollKey = `${tab.id}:${tab.items.length}:${lastItem?.kind === "assistant" ? lastItem.text.length : ""}:${
    lastItem?.kind === "activity" ? lastItem.rows.map((r) => r.state).join() : ""
  }`;
  // A new message of the user's (or another chat) always brings the view back to the newest entry.
  const userMessages = tab.items.filter((i) => i.kind === "user").length;
  useEffect(() => {
    stickToBottom.current = true;
  }, [tab.id, userMessages]);

  useEffect(() => {
    const el = scroller.current;
    if (el && stickToBottom.current) el.scrollTo({ top: el.scrollHeight });
  }, [scrollKey]);

  return (
    <div
      className={cn("relative flex h-full min-h-0 flex-col overflow-hidden bg-panel text-fg", className)}
      onKeyDown={(e) => {
        if (e.key === "Escape" && tab.busy && !e.defaultPrevented) actions.stop(tab.id);
      }}
    >
      <ChatTabs
        tabs={state.tabs.map((t) => ({
          id: t.id,
          title: t.title,
          drawingName: t.drawing.name,
          drawingClosed: t.drawing.isClosed,
          busy: t.busy,
        }))}
        activeId={tab.id}
        onSelect={(id) => dispatch({ type: "tab-select", id })}
        onClose={actions.closeTab}
        onAdd={actions.newTab}
      />

      <LearningBar
        learning={state.learning}
        onSetState={(s) => dispatch({ type: "learning", state: s })}
        onStopAndLearn={() => void actions.stopAndLearn(tab.id)}
      />

      <PanelHeader
        drawing={tab.drawing}
        providers={state.providers}
        providerId={state.providerId}
        model={state.models[state.providerId]}
        busy={tab.busy}
        onProvider={(id) => dispatch({ type: "provider", id })}
        onModel={(model) => dispatch({ type: "model", providerId: state.providerId, model })}
        onNewChat={() => actions.resetTab(tab.id)}
        onSettings={() => dispatch({ type: "settings-open", open: true })}
        onSignIn={(id) => void actions.signIn(id)}
      />

      <div
        ref={scroller}
        role="log"
        aria-label="Conversation"
        aria-live="polite"
        onScroll={(e) => {
          const el = e.currentTarget;
          stickToBottom.current = el.scrollHeight - el.scrollTop - el.clientHeight < 48;
        }}
        className="min-h-0 flex-1 overflow-y-auto px-3 py-3 panel-scroll"
      >
        {tab.items.length === 0 ? (
          <Welcome
            providerName={provider.displayName}
            onPrompt={(text) => actions.submit(tab.id, text)}
          />
        ) : (
          <div className="space-y-3">
            {tab.items.map((item) => (
              <ChatItemView
                key={item.id}
                item={item}
                onToggle={(itemId) => dispatch({ type: "toggle-collapse", tabId: tab.id, itemId })}
                onDecide={(itemId, decision) => actions.decideApproval(tab.id, itemId, decision)}
              />
            ))}
          </div>
        )}
      </div>

      {state.toast && (
        <div
          key={state.toast.id}
          role={state.toast.tone === "error" ? "alert" : "status"}
          className={cn(
            "pointer-events-none absolute right-3 bottom-[118px] left-3 z-20 flex animate-fade-in items-start gap-2 rounded-md border px-3 py-2 text-[11px] leading-snug shadow-pop",
            state.toast.tone === "error" ? "border-danger-line bg-danger-soft text-fg" : "border-line bg-surface text-fg",
          )}
        >
          {state.toast.tone === "error" ? (
            <CircleAlert aria-hidden className="mt-px size-3.5 shrink-0 text-danger" />
          ) : (
            <Info aria-hidden className="mt-px size-3.5 shrink-0 text-accent-text" />
          )}
          {state.toast.text}
        </div>
      )}

      <Composer
        tab={tab}
        providerName={provider.displayName}
        speed={state.settings.speed}
        webResearch={state.settings.webResearch}
        voiceLanguage={state.settings.voiceLanguage}
        voiceAutoSend={state.settings.voiceAutoSend}
        savedPrompts={state.savedPrompts}
        makeId={uid}
        onDraft={(text) => dispatch({ type: "draft", tabId: tab.id, text })}
        onSubmit={(text) => actions.submit(tab.id, text)}
        onStop={() => actions.stop(tab.id)}
        onAttach={(attachments) => dispatch({ type: "attachments-add", tabId: tab.id, attachments })}
        onRemoveAttachment={(a) => {
          if (a.previewUrl) URL.revokeObjectURL(a.previewUrl);
          dispatch({ type: "attachment-remove", tabId: tab.id, attachmentId: a.id });
        }}
        onRemoveQueued={(id) => dispatch({ type: "queue-remove", tabId: tab.id, id })}
        onClearQueue={() => dispatch({ type: "queue-clear", tabId: tab.id })}
        onPoint={() => void actions.pickPoints(tab.id)}
        onSpeed={(speed) => dispatch({ type: "settings", patch: { speed } })}
        onWeb={(webResearch) => dispatch({ type: "settings", patch: { webResearch } })}
        onSavePrompt={(prompt) => {
          dispatch({ type: "prompt-save", prompt });
          actions.showToast(`Saved "${prompt.title}" in your quick prompts.`);
        }}
        onDeletePrompt={(id) => dispatch({ type: "prompt-delete", id })}
        onError={(message) => actions.showToast(message, "error")}
      />

      {state.settingsOpen && (
        <SettingsSheet
          settings={state.settings}
          providers={state.providers}
          onChange={(patch) => dispatch({ type: "settings", patch })}
          onClose={() => dispatch({ type: "settings-open", open: false })}
          onSignIn={(id) => void actions.signIn(id)}
          onLearnStyle={() => {
            dispatch({ type: "settings-open", open: false });
            actions.submit(tab.id, LEARN_STYLE_PROMPT);
          }}
          onInfo={(text) => actions.showToast(text)}
        />
      )}
    </div>
  );
}
