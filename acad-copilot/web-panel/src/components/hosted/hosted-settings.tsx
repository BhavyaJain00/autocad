"use client";

import { Eye, FolderOpen, MonitorCog, RefreshCw, RotateCcw, X } from "lucide-react";
import { useEffect, useRef } from "react";
import { Radio, Section } from "@/components/copilot/settings-sheet";
import { Button, cn, IconButton, Select, StatusDot, Toggle } from "@/components/copilot/ui";
import type { HostCommand, HostProvider, HostSettingKey, HostSnapshot } from "@/lib/host/protocol";
import { providerTone } from "./provider-tone";

type Send = (command: HostCommand) => void;

export function HostedSettings({ snapshot, send, onClose }: { snapshot: HostSnapshot; send: Send; onClose: () => void }) {
  const closeButton = useRef<HTMLButtonElement>(null);
  useEffect(() => closeButton.current?.focus(), []);
  const { chat, layout, quickAsk } = snapshot;
  const s = chat.settings;
  const set = (key: HostSettingKey, value: boolean | string) => send({ cmd: "setting", key, value });

  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label="Settings"
      onKeyDown={(e) => {
        if (e.key === "Escape") {
          e.stopPropagation();
          onClose();
        }
      }}
      className="absolute inset-0 z-40 flex animate-fade-in flex-col bg-panel"
    >
      <div className="flex items-center gap-2 border-b border-line bg-header px-4 py-2.5">
        <h2 className="flex-1 text-sm font-semibold text-fg">Settings</h2>
        <IconButton ref={closeButton} label="Close settings (Esc)" onClick={onClose}>
          <X className="size-4" />
        </IconButton>
      </div>

      <div className="min-h-0 flex-1 overflow-y-auto panel-scroll">
        <Section title="Appearance">
          <p className="flex items-center gap-2 py-1 text-[11px] text-muted">
            <MonitorCog aria-hidden className="size-3.5 shrink-0" />
            Follows AutoCAD&apos;s dark or light theme.
          </p>
        </Section>

        <Section title="Approvals">
          <Radio
            name="approvals"
            checked={s.approvalMode === "ask"}
            onChange={() => set("approvalMode", "ask")}
            label="Ask before risky commands (recommended)"
            description="Saving, exporting, plotting, PURGE, deleting layers, AUDIT and ERASE ALL wait for your Approve."
          />
          <Radio
            name="approvals"
            checked={s.approvalMode === "never"}
            onChange={() => set("approvalMode", "never")}
            label="Never ask (auto-approve)"
            description="Those commands run at once. Scripts, plug-ins, LISP and system commands stay blocked either way."
          />
        </Section>

        <Section title="AI behaviour">
          {s.hasFeatures && (
            <>
              <Toggle
                label="Ask before drawing"
                description='Shows the room schedule and asks "Shall I draw this?" once before a new plan is drawn.'
                checked={s.askBeforeDrawing}
                onChange={(v) => set("askBeforeDrawing", v)}
              />
              <Toggle
                label="Switch AI when one stops"
                description={`If the chosen AI runs out of quota or stops, the next signed-in one continues the job${s.providerOrderText ? ` (${s.providerOrderText})` : ""}.`}
                checked={s.autoSwitchProvider}
                onChange={(v) => set("autoSwitchProvider", v)}
              />
              <Toggle
                label="Second opinion after each drawing"
                description='Another AI checks the finished drawing (read-only) and lists what to fix. "Review this plan" does it any time.'
                checked={s.autoReview}
                onChange={(v) => set("autoReview", v)}
              />
              <Toggle
                label="Tutor mode"
                description="The AI explains each AutoCAD command it uses in one short line, so you learn as it draws."
                checked={s.tutorMode}
                onChange={(v) => set("tutorMode", v)}
              />
            </>
          )}
          <Toggle
            label="Web research (let the AI search the internet for ideas)"
            description='Only web search and reading pages, never anything else. Same as the globe "Web" button under the message box; applies to your next message.'
            checked={s.webResearch}
            onChange={(v) => set("webResearch", v)}
          />
          {s.hasFeatures && (
            <div className="pt-1">
              <Button size="sm" onClick={() => send({ cmd: "secondOpinion" })} title="Another AI checks the drawing now (read-only)">
                <Eye aria-hidden className="size-3.5" />
                Second opinion now
              </Button>
            </div>
          )}
        </Section>

        <Section title="Drawing area">
          {layout.canFocus && (
            <Toggle
              label="Use focus mode when the AI Copilot opens"
              description="Minimises the ribbon to its tab names and hides the ViewCube and navigation bar while this panel is open. The command line stays."
              checked={layout.focusOnOpen}
              onChange={(v) => set("focusOnOpen", v)}
            />
          )}
          <Toggle
            label="Follow the AI's drawing"
            description="After each drawing step, zooms to what the AI just drew when it is off screen or too small to see. Never while you are in a command of your own."
            checked={layout.followAiDrawing}
            onChange={(v) => set("followAiDrawing", v)}
          />
        </Section>

        {quickAsk && (
          <Section title="Quick Ask">
            <Toggle
              label="Show the floating AI button"
              description="A round AI button in the drawing area's top-right corner: click it, press the shortcut or type AI, say what you want and press Enter."
              checked={quickAsk.showButton}
              onChange={(v) => set("quickAskButton", v)}
            />
            <div className="flex items-center gap-3 py-2">
              <span className="flex-1 text-xs font-semibold text-fg">Shortcut</span>
              <kbd className="rounded border border-line-strong/60 bg-surface px-2 py-0.5 font-mono text-[11px] text-fg">{quickAsk.shortcut}</kbd>
              <Button size="sm" variant="ghost" onClick={() => send({ cmd: "quickAsk.resetShortcut" })} title="Ctrl+Shift+Space">
                <RotateCcw aria-hidden className="size-3" />
                Default
              </Button>
            </div>
          </Section>
        )}

        {s.hasVoice && (
          <Section title="Voice input">
            <Toggle
              label="Send automatically after speaking"
              description="Off: the words wait in the message box so you can check them and press Enter."
              checked={s.voiceAutoSend}
              onChange={(v) => set("voiceAutoSend", v)}
            />
            <div className="flex items-center gap-3 py-2">
              <span className="flex-1 text-xs font-semibold text-fg">Language</span>
              <Select
                label="Voice language"
                className="w-48"
                value={s.voiceLanguage}
                onChange={(v) => set("voiceLanguage", v)}
                options={s.voiceLanguages.map((l) => ({ value: l.id, label: l.label }))}
              />
            </div>
            <p className="text-[11px] leading-snug text-muted">
              Mic button or Ctrl+Space. Uses the speech recognition built into Windows: no account or key.
            </p>
          </Section>
        )}

        <Section title="Learning">
          <p className="mb-2 text-[11px] leading-snug text-muted">
            The AI keeps your rules, recipes, lessons and drawing style on this PC and uses them in every chat. Say
            &quot;remember ...&quot; or &quot;forget ...&quot; in a message.
          </p>
          <div className="flex flex-wrap gap-1.5">
            <Button
              size="sm"
              onClick={() => {
                onClose();
                send({ cmd: "learnStyle" });
              }}
              title='Sends "Learn my style from this drawing": layers, text and dimension styles, wall thickness ...'
            >
              Learn my style
            </Button>
            {chat.hasKnowledgeFolder && (
              <Button size="sm" variant="ghost" onClick={() => send({ cmd: "openKnowledgeFolder" })}>
                <FolderOpen aria-hidden className="size-3.5" />
                Open knowledge folder
              </Button>
            )}
          </div>
        </Section>

        <Section title="AI accounts">
          <Accounts providers={chat.providers} send={send} />
          <p className="mt-1 text-[11px] leading-snug text-muted">
            No API keys: each provider runs its official command-line app, signed in with your own account. Your
            provider, model and drafting speed are remembered.
          </p>
        </Section>
      </div>
    </div>
  );
}

/** Provider list with sign-in buttons (settings and the "Connect an AI account" screen). */
export function Accounts({ providers, send, className }: { providers: HostProvider[]; send: Send; className?: string }) {
  return (
    <div className={cn("space-y-1.5 py-1", className)}>
      <ul className="space-y-1.5">
        {providers.map((p) => (
          <li key={p.id} className="flex items-center gap-2.5 rounded-md border border-line bg-surface px-2.5 py-2" title={p.toolTip}>
            <StatusDot tone={providerTone(p.state)} pulse={p.state === "checking"} />
            <div className="min-w-0 flex-1">
              <p className="text-xs font-semibold text-fg">{p.name}</p>
              <p className={cn("truncate text-[11px]", p.state === "ready" ? "text-muted" : p.state === "checking" ? "text-muted" : "text-warning")}>
                {p.statusText}
              </p>
              <p className="truncate text-[10.5px] text-muted">{p.detailText}</p>
            </div>
            {p.canSignIn && (
              <Button size="sm" variant="primary" onClick={() => send({ cmd: "provider.signIn", providerId: p.id })} title="Opens the official sign-in in a terminal window">
                Sign in
              </Button>
            )}
          </li>
        ))}
      </ul>
      <div className="flex justify-end">
        <Button size="sm" variant="ghost" onClick={() => send({ cmd: "provider.refresh" })} title="Check the sign-in state again">
          <RefreshCw aria-hidden className="size-3" />
          Check again
        </Button>
      </div>
    </div>
  );
}
