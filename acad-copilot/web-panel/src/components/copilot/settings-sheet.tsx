"use client";

import { FolderOpen, Monitor, Moon, RefreshCw, Sun, X } from "lucide-react";
import { useEffect, useId, useRef, type ReactNode } from "react";
import { VOICE_LANGUAGES } from "@/lib/copilot/data";
import type { PanelSettings, Provider, ProviderId } from "@/lib/copilot/types";
import { Button, cn, IconButton, SectionTitle, Segmented, Select, StatusDot, Toggle } from "./ui";

export function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="border-b border-line px-4 py-3 last:border-b-0">
      <SectionTitle className="mb-1">{title}</SectionTitle>
      {children}
    </section>
  );
}

export function Radio({
  name,
  checked,
  onChange,
  label,
  description,
}: {
  name: string;
  checked: boolean;
  onChange: () => void;
  label: string;
  description: string;
}) {
  const id = useId();
  return (
    <div className="flex items-start gap-2.5 py-1.5">
      <input
        id={id}
        type="radio"
        name={name}
        checked={checked}
        onChange={onChange}
        className="mt-0.5 size-3.5 shrink-0 accent-[var(--accent)]"
      />
      <label htmlFor={id} className="cursor-pointer">
        <span className="block text-xs font-semibold text-fg">{label}</span>
        <span className="mt-0.5 block text-[11px] leading-snug text-muted">{description}</span>
      </label>
    </div>
  );
}

export function SettingsSheet({
  settings,
  providers,
  onChange,
  onClose,
  onSignIn,
  onLearnStyle,
  onInfo,
}: {
  settings: PanelSettings;
  providers: Provider[];
  onChange: (patch: Partial<PanelSettings>) => void;
  onClose: () => void;
  onSignIn: (id: ProviderId) => void;
  onLearnStyle: () => void;
  onInfo: (text: string) => void;
}) {
  const closeButton = useRef<HTMLButtonElement>(null);
  useEffect(() => closeButton.current?.focus(), []);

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
          <p className="mb-2 text-[11px] text-muted">Inside AutoCAD the panel follows AutoCAD&apos;s own dark or light theme.</p>
          <Segmented
            label="Theme"
            value={settings.theme}
            onChange={(theme) => onChange({ theme })}
            options={[
              { value: "dark", label: (<><Moon aria-hidden className="size-3.5" /> Dark</>) },
              { value: "light", label: (<><Sun aria-hidden className="size-3.5" /> Light</>) },
              { value: "system", label: (<><Monitor aria-hidden className="size-3.5" /> System</>) },
            ]}
          />
        </Section>

        <Section title="Approvals">
          <Radio
            name="approvals"
            checked={settings.approvals === "ask"}
            onChange={() => onChange({ approvals: "ask" })}
            label="Ask before risky commands (recommended)"
            description="Saving, exporting, plotting, PURGE, deleting layers, AUDIT and ERASE ALL wait for your Approve."
          />
          <Radio
            name="approvals"
            checked={settings.approvals === "never"}
            onChange={() => onChange({ approvals: "never" })}
            label="Never ask (auto-approve)"
            description="Those commands run at once. Scripts, plug-ins, LISP and system commands stay blocked either way."
          />
        </Section>

        <Section title="AI behaviour">
          <Toggle
            label="Ask before drawing"
            description='Shows the room schedule and asks "Shall I draw this?" once before a new plan is drawn.'
            checked={settings.askBeforeDrawing}
            onChange={(askBeforeDrawing) => onChange({ askBeforeDrawing })}
          />
          <Toggle
            label="Switch AI when one stops"
            description="If the chosen AI runs out of quota or stops, another signed-in AI continues the job."
            checked={settings.switchAiWhenOneStops}
            onChange={(switchAiWhenOneStops) => onChange({ switchAiWhenOneStops })}
          />
          <Toggle
            label="Second opinion after each drawing"
            description='Another AI checks the finished drawing (read-only) and lists what to fix. "Review this plan" does it any time.'
            checked={settings.secondOpinion}
            onChange={(secondOpinion) => onChange({ secondOpinion })}
          />
          <Toggle
            label="Tutor mode"
            description="The AI explains each AutoCAD command it uses in one short line, so you learn as it draws."
            checked={settings.tutorMode}
            onChange={(tutorMode) => onChange({ tutorMode })}
          />
          <Toggle
            label="Web research (let the AI search the internet for ideas)"
            description='Only web search and reading pages, never anything else. Same as the globe "Web" button under the message box.'
            checked={settings.webResearch}
            onChange={(webResearch) => onChange({ webResearch })}
          />
        </Section>

        <Section title="Drawing area">
          <Toggle
            label="Use focus mode when the AI Copilot opens"
            description="Minimises the ribbon to its tab names and hides the ViewCube and navigation bar while this panel is open. The command line stays."
            checked={settings.focusMode}
            onChange={(focusMode) => onChange({ focusMode })}
          />
          <Toggle
            label="Follow the AI's drawing"
            description="After each drawing step, zooms to what the AI just drew when it is off screen or too small to see."
            checked={settings.followDrawing}
            onChange={(followDrawing) => onChange({ followDrawing })}
          />
        </Section>

        <Section title="Quick Ask">
          <Toggle
            label="Show the floating AI button"
            description="A round AI button in the drawing area's top-right corner: click it, press Ctrl+Shift+Space or type AI, say what you want and press Enter."
            checked={settings.quickAskButton}
            onChange={(quickAskButton) => onChange({ quickAskButton })}
          />
        </Section>

        <Section title="Voice input">
          <Toggle
            label="Send automatically after speaking"
            description="Off: the words wait in the message box so you can check them and press Enter."
            checked={settings.voiceAutoSend}
            onChange={(voiceAutoSend) => onChange({ voiceAutoSend })}
          />
          <div className="flex items-center gap-3 py-2">
            <span className="flex-1 text-xs font-semibold text-fg">Language</span>
            <Select
              label="Voice language"
              className="w-44"
              value={settings.voiceLanguage}
              onChange={(voiceLanguage) => onChange({ voiceLanguage })}
              options={VOICE_LANGUAGES.map((l) => ({ value: l.id, label: l.label }))}
            />
          </div>
          <p className="text-[11px] leading-snug text-muted">Mic button or Ctrl+Space. No account or key needed.</p>
        </Section>

        <Section title="Learning">
          <p className="mb-2 text-[11px] leading-snug text-muted">
            The AI keeps your rules, recipes, lessons and drawing style on this PC and uses them in every chat. Say
            &quot;remember ...&quot; or &quot;forget ...&quot; in a message.
          </p>
          <div className="flex flex-wrap gap-1.5">
            <Button size="sm" onClick={onLearnStyle} title='Sends "Learn my style from this drawing": layers, text and dimension styles, wall thickness ...'>
              Learn my style
            </Button>
            <Button size="sm" variant="ghost" onClick={() => onInfo("The knowledge folder opens in Explorer inside AutoCAD.")}>
              <FolderOpen aria-hidden className="size-3.5" />
              Open knowledge folder
            </Button>
          </div>
        </Section>

        <Section title="AI accounts">
          <ul className="space-y-1.5 py-1">
            {providers.map((p) => (
              <li key={p.id} className="flex items-center gap-2 rounded-md border border-line bg-surface px-2.5 py-2">
                <StatusDot tone={p.state === "signed-in" ? "success" : p.state === "checking" ? "muted" : "warning"} />
                <div className="min-w-0 flex-1">
                  <p className="text-xs font-semibold text-fg">{p.displayName}</p>
                  <p className={cn("truncate text-[11px]", p.state === "signed-in" ? "text-muted" : "text-warning")}>
                    {p.state === "signed-in" ? `Signed in · ${p.plan} · via ${p.cli}` : `Not signed in · ${p.cli}`}
                  </p>
                </div>
                <Button size="sm" variant={p.state === "signed-in" ? "ghost" : "primary"} onClick={() => onSignIn(p.id)} title="Opens the official sign-in in a terminal window">
                  {p.state === "signed-in" ? "Switch account" : "Sign in"}
                </Button>
              </li>
            ))}
          </ul>
          <div className="mt-1 flex items-center justify-between gap-2">
            <p className="text-[11px] leading-snug text-muted">
              No API keys: each provider runs its official command-line app, signed in with your own account.
            </p>
            <Button size="sm" variant="ghost" onClick={() => onInfo("Checked: all three accounts are signed in.")} title="Check the sign-in state again">
              <RefreshCw aria-hidden className="size-3" />
              Check again
            </Button>
          </div>
        </Section>
      </div>
    </div>
  );
}
