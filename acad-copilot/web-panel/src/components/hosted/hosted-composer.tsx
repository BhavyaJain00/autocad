"use client";

import {
  ArrowDown,
  ChevronRight,
  ArrowUp,
  Eye,
  FileText,
  Globe,
  ListPlus,
  MapPin,
  Mic,
  MousePointer2,
  Paperclip,
  Pause,
  Play,
  Settings2,
  Square,
  X,
  Zap,
} from "lucide-react";
import { useEffect, useRef, useState, type ClipboardEvent, type DragEvent, type KeyboardEvent, type RefObject } from "react";
import { SendButton, ToolbarChip } from "@/components/copilot/composer";
import { QuickPromptsMenu } from "@/components/copilot/quick-prompts";
import { Button, cn, IconButton, Segmented, Spark } from "@/components/copilot/ui";
import { COMPOSER_HINT } from "@/lib/copilot/data";
import type { HostCommand, HostComposer, HostQuickPrompt } from "@/lib/host/protocol";

type Send = (command: HostCommand) => void;

const TEXT_DEBOUNCE_MS = 150;

/**
 * Message box inside AutoCAD. The draft lives here while typing (sent as composer.text, debounced); the host's text
 * wins whenever it changes it itself (textVersion: voice, Point, queue edit). Mount it with key={chat id}.
 */
export function HostedComposer({
  composer,
  busy,
  quickPrompts,
  send,
  sendFiles,
  onToast,
  textareaRef,
}: {
  composer: HostComposer;
  busy: boolean;
  quickPrompts: { builtIns: HostQuickPrompt[]; saved: HostQuickPrompt[] } | null;
  send: Send;
  sendFiles: (files: File[]) => boolean;
  onToast: (text: string, isError: boolean) => void;
  textareaRef: RefObject<HTMLTextAreaElement | null>;
}) {
  // Derived-state pattern: take the host's text when its version moves on.
  const [draftState, setDraftState] = useState({ version: composer.textVersion, text: composer.text });
  if (draftState.version !== composer.textVersion) {
    setDraftState({ version: composer.textVersion, text: composer.text });
  }
  const draft = draftState.text;

  const timer = useRef<number | undefined>(undefined);
  const [promptsOpen, setPromptsOpen] = useState(false);
  const [dragging, setDragging] = useState(false);
  const [queueOpen, setQueueOpen] = useState(false);

  useEffect(() => () => window.clearTimeout(timer.current), []);

  // Grow with the text up to ~8 lines.
  useEffect(() => {
    const el = textareaRef.current;
    if (!el) return;
    el.style.height = "auto";
    el.style.height = `${Math.min(el.scrollHeight, 168)}px`;
  }, [draft, textareaRef]);

  const setDraft = (text: string) => {
    setDraftState((s) => ({ ...s, text }));
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(() => send({ cmd: "composer.text", text }), TEXT_DEBOUNCE_MS);
  };

  const clearDraft = () => {
    window.clearTimeout(timer.current);
    setDraftState((s) => ({ ...s, text: "" }));
  };

  const submit = () => {
    const text = draft.trim();
    if (!text && composer.attachments.length === 0) return;
    clearDraft();
    send({ cmd: "send", text });
  };

  const addToQueue = () => {
    const text = draft.trim();
    if (!text) return;
    clearDraft();
    send({ cmd: "queue.add", text });
  };

  const dropFiles = (files: File[]) => {
    if (files.length === 0) return;
    if (!sendFiles(files)) onToast("Use the clip button to attach files.", true);
  };

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault();
      submit();
    } else if (e.key === "Escape" && busy) {
      e.preventDefault();
      send({ cmd: "stop" });
    } else if (e.key === " " && e.ctrlKey && composer.voice) {
      e.preventDefault();
      send({ cmd: "voice.toggle" });
    }
  };

  const onPaste = (e: ClipboardEvent<HTMLTextAreaElement>) => {
    const files = Array.from(e.clipboardData.files);
    if (files.length) {
      e.preventDefault();
      dropFiles(files);
    }
  };

  const onDrop = (e: DragEvent) => {
    e.preventDefault();
    setDragging(false);
    dropFiles(Array.from(e.dataTransfer.files));
  };

  const voice = composer.voice;
  const listening = voice !== null && voice.state !== "idle";
  const hasText = draft.trim().length > 0;
  const canSend = hasText || composer.attachments.length > 0;
  const queue = composer.queue;

  return (
    <div className="relative border-t border-line bg-panel px-2.5 pt-2 pb-2.5">
      {queue && queue.items.length > 0 && (
        <div className="mb-2 rounded-md border border-line bg-surface/70 px-1.5 py-1" aria-label="Queue">
          <div className="flex items-center gap-1">
            <button
              type="button"
              onClick={() => setQueueOpen((o) => !o)}
              aria-expanded={queueOpen}
              title={queueOpen ? "Hide the queue" : "Show the queue"}
              className="flex min-w-0 flex-1 items-center gap-1.5 rounded px-1 py-0.5 text-left outline-none hover:bg-hover focus-visible:ring-2 focus-visible:ring-focus"
            >
              <ChevronRight aria-hidden className={cn("size-3 shrink-0 text-muted transition-transform", queueOpen && "rotate-90")} />
              <span className="shrink-0 text-[11px] font-semibold text-fg-secondary">{queue.header}</span>
              <span className="min-w-0 flex-1 truncate text-[11px] text-muted">
                {queueOpen ? queue.statusText : `Next: ${queue.items[0].title}`}
              </span>
            </button>
            {queue.paused ? (
              <Button size="sm" variant="ghost" className="h-5 px-1.5" onClick={() => send({ cmd: "queue", action: "resume" })} title="Continue: the next request starts when this chat is free">
                <Play aria-hidden className="size-3" />
                Resume
              </Button>
            ) : (
              <Button size="sm" variant="ghost" className="h-5 px-1.5" onClick={() => send({ cmd: "queue", action: "pause" })} title="Hold the queue">
                <Pause aria-hidden className="size-3" />
                Pause
              </Button>
            )}
            <Button size="sm" variant="ghost" className="h-5 px-1.5 text-accent-text" onClick={() => send({ cmd: "queue", action: "clear" })} title="Remove every waiting request">
              Clear
            </Button>
          </div>
          {queueOpen && (
          <ol className="mt-1 max-h-32 space-y-0.5 overflow-y-auto panel-scroll">
            {queue.items.map((q, i) => (
              <li key={q.id} className="group flex items-center gap-1 rounded px-1 py-0.5 text-[11px] text-fg-secondary hover:bg-hover">
                <span className="w-3 shrink-0 text-right text-muted tabular-nums">{i + 1}</span>
                <span className="min-w-0 flex-1 truncate" title={q.toolTip}>
                  {q.title}
                </span>
                <IconButton label="Move up" className="size-5" disabled={i === 0} onClick={() => send({ cmd: "queue", action: "up", id: q.id })}>
                  <ArrowUp className="size-3" />
                </IconButton>
                <IconButton
                  label="Move down"
                  className="size-5"
                  disabled={i === queue.items.length - 1}
                  onClick={() => send({ cmd: "queue", action: "down", id: q.id })}
                >
                  <ArrowDown className="size-3" />
                </IconButton>
                <IconButton label="Remove from the queue" className="size-5" onClick={() => send({ cmd: "queue", action: "remove", id: q.id })}>
                  <X className="size-3" />
                </IconButton>
              </li>
            ))}
          </ol>
          )}
        </div>
      )}

      {composer.pick && (
        <div className="mb-2 flex items-center gap-2 rounded-md border border-accent-soft-line bg-accent-soft px-2.5 py-1.5" role="status">
          <MapPin aria-hidden className="size-3.5 shrink-0 animate-pulse-dot text-accent-text" />
          <span className="min-w-0 flex-1">
            <span className="block truncate text-[11px] font-semibold text-fg">{composer.pick.text}</span>
            <span className="block truncate text-[11px] text-muted">{composer.pick.hint}</span>
          </span>
          <Button size="sm" onClick={() => send({ cmd: "point.cancel" })} title="Stop waiting for a click (Esc)">
            Cancel
          </Button>
        </div>
      )}

      {voice?.problem && (
        <div
          role={voice.problem.isError ? "alert" : "status"}
          className={cn(
            "mb-2 flex items-start gap-2 rounded-md border px-2.5 py-1.5 text-[11px] leading-snug",
            voice.problem.isError ? "border-danger-line bg-danger-soft text-fg" : "border-line bg-surface text-fg-secondary",
          )}
        >
          <Mic aria-hidden className={cn("mt-px size-3.5 shrink-0", voice.problem.isError ? "text-danger" : "text-muted")} />
          <span className="min-w-0 flex-1">{voice.problem.text}</span>
          {voice.problem.hasSettings && (
            <button
              type="button"
              onClick={() => send({ cmd: "voice.openSettings" })}
              className="inline-flex shrink-0 items-center gap-1 text-accent-text hover:underline"
              title="Opens the Windows Settings page"
            >
              <Settings2 aria-hidden className="size-3" />
              Open Windows Settings
            </button>
          )}
          <IconButton label="Dismiss" className="size-5" onClick={() => send({ cmd: "voice.dismissProblem" })}>
            <X className="size-3" />
          </IconButton>
        </div>
      )}

      {promptsOpen && quickPrompts && (
        <QuickPromptsMenu
          builtIns={quickPrompts.builtIns}
          saved={quickPrompts.saved}
          draft={draft}
          onClose={() => {
            setPromptsOpen(false);
            textareaRef.current?.focus();
          }}
          onPick={(p) => {
            setPromptsOpen(false);
            send({ cmd: "quickPrompt.use", id: p.id });
          }}
          onSave={(p) => send({ cmd: "quickPrompt.save", id: p.id, title: p.title, text: p.text })}
          onDelete={(id) => send({ cmd: "quickPrompt.delete", id })}
        />
      )}

      <div
        onDragOver={(e) => {
          e.preventDefault();
          setDragging(true);
        }}
        onDragLeave={() => setDragging(false)}
        onDrop={onDrop}
        className={cn(
          "rounded-lg border bg-input shadow-sm transition-colors focus-within:border-accent/80",
          dragging ? "border-dashed border-accent" : listening ? "border-recording/70" : "border-line-strong/50",
        )}
      >
        {listening && voice && (
          <div className="flex items-center gap-2 border-b border-recording/30 bg-recording-soft/60 px-3 py-1 text-[11px] text-recording-text" role="status">
            <span aria-hidden className="size-2 animate-pulse-dot rounded-full bg-recording" />
            <span className="min-w-0 flex-1 truncate">{voice.statusText}</span>
            {voice.engineNotice && <span className="truncate text-muted">{voice.engineNotice}</span>}
          </div>
        )}

        {(composer.attachments.length > 0 || composer.selection) && (
          <div className="flex flex-wrap gap-1 px-2 pt-2">
            {composer.selection && (
              <span
                title={composer.selection.toolTip}
                className="inline-flex max-w-full items-center gap-1.5 rounded-md border border-accent-soft-line/60 bg-accent-soft py-0.5 pr-1 pl-1.5 text-[11px] text-accent-text"
              >
                <MousePointer2 aria-hidden className="size-3 shrink-0" />
                <span className="truncate">{composer.selection.text}</span>
                <span className="shrink-0 text-muted">· goes with your message</span>
                <button
                  type="button"
                  onClick={() => send({ cmd: "selection.dismiss" })}
                  aria-label="Leave the selection out of this message"
                  title="Leave the selection out of this message"
                  className="rounded px-1 text-muted hover:bg-hover hover:text-fg"
                >
                  ×
                </button>
              </span>
            )}
            {composer.attachments.map((a) => (
              <span
                key={a.id}
                title={a.id}
                className="inline-flex max-w-full items-center gap-1.5 rounded-md border border-line bg-surface-alt py-0.5 pr-1 pl-0.5 text-[11px] text-fg-secondary"
              >
                {a.previewUrl ? (
                  // eslint-disable-next-line @next/next/no-img-element -- preview served by the host
                  <img src={a.previewUrl} alt="" className="size-5 rounded object-cover" />
                ) : (
                  <FileText aria-hidden className={cn("ml-1 size-3.5 shrink-0", a.kind === "pdf" ? "text-danger" : "text-muted")} />
                )}
                <span className="truncate">{a.name}</span>
                <button
                  type="button"
                  onClick={() => send({ cmd: "attach.remove", id: a.id })}
                  aria-label={`Remove ${a.name}`}
                  title="Remove"
                  className="rounded px-1 text-muted hover:bg-hover hover:text-fg"
                >
                  ×
                </button>
              </span>
            ))}
          </div>
        )}

        <label htmlFor="hosted-composer" className="sr-only">
          Message
        </label>
        <textarea
          id="hosted-composer"
          ref={textareaRef}
          rows={1}
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
          onKeyDown={onKeyDown}
          onPaste={onPaste}
          placeholder={composer.placeholder}
          className="block max-h-[168px] min-h-[40px] w-full resize-none bg-transparent px-3 pt-2.5 pb-1 text-xs leading-relaxed text-fg outline-none placeholder:text-muted panel-scroll"
        />

        <div className="@container/composer flex items-center gap-0.5 px-1.5 pb-1.5">
          <div className="flex min-w-0 flex-1 items-center gap-0.5 overflow-hidden">
          {composer.canAttach && (
            <IconButton label="Attach images or PDF files (sketches, site plans)" onClick={() => send({ cmd: "attach.pick" })}>
              <Paperclip className="size-3.5" />
            </IconButton>
          )}
          {voice && (
            <IconButton
              label={voice.micToolTip}
              onClick={() => send({ cmd: "voice.toggle" })}
              active={listening}
              className={cn(listening && "bg-recording-soft text-recording-text hover:bg-recording-soft")}
            >
              <Mic className={cn("size-3.5", listening && "animate-pulse-dot")} />
            </IconButton>
          )}
          {composer.canPickPoint && (
            <ToolbarChip
              label="Point"
              title="Point: click one or more points in the drawing (Enter when done, Esc cancels). Their coordinates go into your message."
              active={composer.isPickingPoint}
              onClick={() => send({ cmd: composer.isPickingPoint ? "point.cancel" : "point.pick" })}
            >
              <MapPin aria-hidden className="size-3.5" />
            </ToolbarChip>
          )}
          <ToolbarChip
            label="Web"
            title={composer.webResearchToolTip}
            active={composer.webResearch}
            onClick={() => send({ cmd: "setting", key: "webResearch", value: !composer.webResearch })}
          >
            <Globe aria-hidden className="size-3.5" />
          </ToolbarChip>
          {quickPrompts && (
            <IconButton
              label="Quick prompts (⚡): ready-made requests and your saved ones"
              onClick={() => setPromptsOpen((o) => !o)}
              active={promptsOpen}
              data-quick-prompts-toggle=""
            >
              <Spark className="size-3.5" />
            </IconButton>
          )}

          <Segmented
            size="sm"
            label="Drafting speed"
            className="ml-1"
            value={composer.pace}
            onChange={(pace) => send({ cmd: "pace", pace })}
            options={[
              {
                value: "watch",
                title: "Watch: a short pause after every typed value, so you can follow each command in AutoCAD",
                label: (
                  <>
                    <Eye aria-hidden className="size-3.5" /> <span className="hidden @[360px]/composer:inline">Watch</span>
                  </>
                ),
              },
              {
                value: "fast",
                title: "Fast: commands are typed without pauses",
                label: (
                  <>
                    <Zap aria-hidden className="size-3.5" /> <span className="hidden @[360px]/composer:inline">Fast</span>
                  </>
                ),
              },
            ]}
          />

          <span
            className="ml-1.5 hidden min-w-0 flex-1 truncate text-[11px] text-muted @[400px]/composer:block"
            title="Enter sends (while the AI works: adds to the queue) · Shift+Enter adds a new line · Ctrl+Space speaks · Esc stops"
          >
            {COMPOSER_HINT}
          </span>
          </div>

          {busy ? (
            <>
              {hasText && (
                <SendButton label="Add to queue (Enter): it runs by itself when this answer is done" onClick={addToQueue} tone="soft">
                  <ListPlus className="size-4" />
                </SendButton>
              )}
              <SendButton label="Stop (Esc)" onClick={() => send({ cmd: "stop" })} tone="danger">
                <Square className="size-3 fill-current" />
              </SendButton>
            </>
          ) : (
            <SendButton label="Send (Enter)" onClick={submit} disabled={!canSend}>
              <ArrowUp className="size-4" strokeWidth={2.4} />
            </SendButton>
          )}
        </div>
      </div>
    </div>
  );
}
