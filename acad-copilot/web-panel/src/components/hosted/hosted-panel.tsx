"use client";

import { CircleAlert, Info, Plug, X } from "lucide-react";
import { useCallback, useEffect, useRef, useState, useSyncExternalStore, type RefObject } from "react";
import { ChatTabs } from "@/components/copilot/chat-tabs";
import { LearningBarView } from "@/components/copilot/learning-bar";
import { PanelHeaderView } from "@/components/copilot/panel-header";
import { Button, cn, IconButton, Spinner } from "@/components/copilot/ui";
import { Welcome } from "@/components/copilot/welcome";
import { host } from "@/lib/host/host-bridge";
import type { HostCommand, HostSnapshot } from "@/lib/host/protocol";
import { HostedComposer } from "./hosted-composer";
import { Accounts, HostedSettings } from "./hosted-settings";
import { HostItemView, PinnedPlan } from "./host-items";
import { providerTone } from "./provider-tone";

const send = (command: HostCommand) => host.send(command);
const sendFiles = (files: File[]) => host.sendFiles(files);

/** The AI Copilot panel inside AutoCAD: renders the host's snapshot and sends commands back. */
export function HostedPanel() {
  const snapshot = useSyncExternalStore(host.subscribe, host.getSnapshot, () => null);
  const [toast, setToast] = useState<{ id: number; text: string; isError: boolean } | null>(null);
  const textarea = useRef<HTMLTextAreaElement | null>(null);

  const showToast = useCallback((text: string, isError: boolean) => {
    setToast({ id: Date.now(), text, isError });
  }, []);

  useEffect(() => {
    // Until the first snapshot, use the theme AutoCAD put in the URL (?theme=light) to avoid a flash.
    const theme = new URLSearchParams(window.location.search).get("theme");
    if (theme === "light" || theme === "dark") document.documentElement.dataset.theme = theme;
    host.setEvents({ onToast: showToast, onFocusComposer: () => textarea.current?.focus() });
    host.start();
  }, [showToast]);

  useEffect(() => {
    if (snapshot) document.documentElement.dataset.theme = snapshot.theme;
  }, [snapshot]);

  useEffect(() => {
    if (!toast) return;
    const timer = window.setTimeout(() => setToast(null), toast.isError ? 5000 : 3200);
    return () => window.clearTimeout(timer);
  }, [toast]);

  if (!snapshot) {
    return (
      <div className="flex h-full items-center justify-center gap-2 bg-panel text-xs text-muted" role="status">
        <Spinner className="size-4 text-accent-text" />
        Connecting to AutoCAD...
      </div>
    );
  }

  return <Panel snapshot={snapshot} toast={toast} onToast={showToast} textarea={textarea} />;
}

function Panel({
  snapshot,
  toast,
  onToast,
  textarea,
}: {
  snapshot: HostSnapshot;
  toast: { id: number; text: string; isError: boolean } | null;
  onToast: (text: string, isError: boolean) => void;
  textarea: RefObject<HTMLTextAreaElement | null>;
}) {
  const { chat } = snapshot;
  const [settingsOpen, setSettingsOpen] = useState(false);
  const provider = chat.providers.find((p) => p.id === chat.selectedProviderId) ?? chat.providers[0];
  const scroller = useRef<HTMLDivElement>(null);
  const stickToBottom = useRef(true);

  // Keep the newest step in view while the AI works, unless the user scrolled up to read.
  const last = chat.items.at(-1);
  const scrollKey = `${chat.id}:${chat.items.length}:${last ? JSON.stringify(last).length : 0}:${chat.busy}`;
  const userMessages = chat.items.filter((i) => i.kind === "user").length;
  useEffect(() => {
    stickToBottom.current = true;
  }, [chat.id, userMessages]);
  useEffect(() => {
    const el = scroller.current;
    if (el && stickToBottom.current) el.scrollTo({ top: el.scrollHeight });
  }, [scrollKey]);

  const learning = snapshot.learning;
  const pending = snapshot.pendingClose;

  return (
    <div
      className="relative flex h-full min-h-0 flex-col overflow-hidden bg-panel text-fg"
      onKeyDown={(e) => {
        if (e.key === "Escape" && chat.busy && !e.defaultPrevented) send({ cmd: "stop" });
      }}
    >
      <ChatTabs
        tabs={snapshot.tabs.map((t) => ({
          id: t.id,
          title: t.title,
          drawingName: t.drawingTitle,
          drawingClosed: t.isDrawingClosed,
          busy: t.state === "working",
          waiting: t.state === "waiting",
          statusText: t.statusText,
          toolTip: t.toolTip,
        }))}
        activeId={snapshot.selectedTabId}
        onSelect={(tabId) => send({ cmd: "tab.select", tabId })}
        onClose={(tabId) => send({ cmd: "tab.close", tabId })}
        onAdd={() => send({ cmd: "tab.new" })}
        canAdd={snapshot.canAddTab}
        addTitle={snapshot.newTabToolTip || "New chat tab"}
        aside={
          snapshot.runningText ? (
            <span className="mb-1.5 hidden shrink-0 text-[10.5px] text-muted sm:inline" title={snapshot.runningText}>
              {snapshot.runningText}
            </span>
          ) : null
        }
      />

      {pending && (
        <div className="flex items-center gap-2 border-b border-warning-line bg-warning-soft px-3 py-1.5" role="alertdialog" aria-label="Close a working chat">
          <p className="min-w-0 flex-1 text-[11px] leading-snug text-fg">{pending.text}</p>
          <Button size="sm" variant="danger" onClick={() => send({ cmd: "tab.confirmClose" })}>
            Stop and close
          </Button>
          <Button size="sm" onClick={() => send({ cmd: "tab.cancelClose" })}>
            Keep
          </Button>
        </div>
      )}

      {learning && (
        <LearningBarView
          state={learning.saving ? "saving" : learning.confirmingDiscard ? "confirm-discard" : learning.state}
          headline={learning.headline}
          counters={learning.counters}
          discardQuestion={learning.discardQuestion}
          startToolTip={learning.startToolTip}
          onStart={() => send({ cmd: "learning", action: "start" })}
          onPause={() => send({ cmd: "learning", action: "pause" })}
          onResume={() => send({ cmd: "learning", action: "resume" })}
          onStopAndLearn={() => send({ cmd: "learning", action: "stopAndLearn" })}
          onDiscard={() => send({ cmd: "learning", action: "discard" })}
          onConfirmDiscard={() => send({ cmd: "learning", action: "confirmDiscard" })}
          onCancelDiscard={() => send({ cmd: "learning", action: "cancelDiscard" })}
        />
      )}

      <PanelHeaderView
        product={snapshot.product}
        drawingName={chat.drawingTitle}
        drawingClosed={chat.isDrawingClosed}
        providers={chat.providers.map((p) => ({
          id: p.id,
          name: p.name,
          tone: providerTone(p.state),
          pulse: p.state === "checking",
          title: p.toolTip,
        }))}
        providerId={chat.selectedProviderId}
        onProvider={(providerId) => send({ cmd: "provider.select", providerId })}
        status={{
          tone: provider ? providerTone(provider.state) : "muted",
          pulse: chat.busy || provider?.state === "checking",
          text: provider?.statusText ?? "",
          title: provider?.detailText,
        }}
        models={chat.models.map((m) => ({ value: m.id, label: m.label }))}
        model={chat.selectedModelId}
        onModel={(modelId) => send({ cmd: "model.select", modelId })}
        signIn={provider?.canSignIn ? { onClick: () => send({ cmd: "provider.signIn", providerId: provider.id }) } : null}
        focus={
          snapshot.layout.canFocus
            ? { active: snapshot.layout.isFocusMode, title: snapshot.layout.focusToolTip, onToggle: () => send({ cmd: "focus.toggle" }) }
            : null
        }
        onNewChat={() => send({ cmd: "newChat" })}
        onSettings={() => setSettingsOpen(true)}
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
        {chat.showSetup ? (
          <Setup snapshot={snapshot} />
        ) : chat.showWelcome || chat.items.length === 0 ? (
          <Welcome
            providerName={provider?.name ?? "The AI"}
            prompts={chat.examplePrompts}
            onPrompt={(text) => send({ cmd: "send", text })}
          />
        ) : (
          <div className="space-y-3">
            {chat.items.map((item) => (
              <HostItemView key={item.id} item={item} send={send} />
            ))}
          </div>
        )}
      </div>

      <div className="relative">
        {toast && (
          <div
            key={toast.id}
            role={toast.isError ? "alert" : "status"}
            className={cn(
              "absolute right-3 bottom-full left-3 z-20 mb-2 flex animate-fade-in items-start gap-2 rounded-md border px-3 py-2 text-[11px] leading-snug shadow-pop",
              toast.isError ? "border-danger-line bg-danger-soft text-fg" : "border-line bg-surface text-fg",
            )}
          >
            {toast.isError ? (
              <CircleAlert aria-hidden className="mt-px size-3.5 shrink-0 text-danger" />
            ) : (
              <Info aria-hidden className="mt-px size-3.5 shrink-0 text-accent-text" />
            )}
            {toast.text}
          </div>
        )}

        {(chat.notice || chat.activity || chat.pinnedPlan) && (
          <div className="space-y-1.5 border-t border-line bg-panel px-2.5 pt-2">
            {chat.notice && (
              <div
                role={chat.notice.isError ? "alert" : "status"}
                className={cn(
                  "flex items-start gap-2 rounded-md border px-2.5 py-1.5 text-[11px] leading-snug",
                  chat.notice.isError ? "border-danger-line bg-danger-soft text-fg" : "border-line bg-surface text-fg-secondary",
                )}
              >
                {chat.notice.isError ? (
                  <CircleAlert aria-hidden className="mt-px size-3.5 shrink-0 text-danger" />
                ) : (
                  <Info aria-hidden className="mt-px size-3.5 shrink-0 text-accent-text" />
                )}
                <span className="min-w-0 flex-1 break-words">{chat.notice.text}</span>
                <IconButton label="Dismiss" className="-my-0.5 size-5" onClick={() => send({ cmd: "notice.dismiss" })}>
                  <X className="size-3" />
                </IconButton>
              </div>
            )}
            {chat.pinnedPlan && (
              <PinnedPlan plan={chat.pinnedPlan} activity={chat.activity} onToggle={() => send({ cmd: "pinnedPlan.toggle" })} />
            )}
            {chat.activity && !chat.pinnedPlan && (
              <p className="flex items-center gap-2 px-1 text-[11px] text-fg-secondary" role="status" aria-live="polite">
                <Spinner className="size-3 shrink-0 text-accent-text" />
                <span className="min-w-0 flex-1 truncate">{chat.activity.text}</span>
                <span className="shrink-0 text-muted tabular-nums">{chat.activity.elapsed}</span>
              </p>
            )}
          </div>
        )}
      </div>

      <HostedComposer
        key={chat.id}
        composer={chat.composer}
        busy={chat.busy}
        quickPrompts={snapshot.quickPrompts}
        send={send}
        sendFiles={sendFiles}
        onToast={onToast}
        textareaRef={textarea}
      />

      {settingsOpen && <HostedSettings snapshot={snapshot} send={send} onClose={() => setSettingsOpen(false)} />}
    </div>
  );
}

function Setup({ snapshot }: { snapshot: HostSnapshot }) {
  return (
    <div className="animate-fade-in px-1 pt-1 pb-3">
      <div className="flex size-10 items-center justify-center rounded-[10px] bg-accent-soft">
        <Plug aria-hidden className="size-5 text-accent-text" />
      </div>
      <h2 className="mt-3 mb-1 text-[15px] font-semibold text-fg">Connect an AI account</h2>
      <p className="text-xs leading-relaxed text-fg-secondary">
        AI Copilot works through the official apps of Claude, ChatGPT and Gemini on this PC, signed in with your own
        subscription. No API keys needed.
      </p>
      <Accounts providers={snapshot.chat.providers} send={send} className="mt-3" />
      <p className="mt-1 text-[11px] leading-snug text-muted">
        Sign in once: a terminal window opens where you log in with your account. Come back here when it says you are
        signed in.
      </p>
    </div>
  );
}
