"use client";

import { ArrowUp, Eye, Globe, ListPlus, MapPin, Mic, Paperclip, Square, X, Zap } from "lucide-react";
import { useEffect, useRef, useState, type ClipboardEvent, type DragEvent, type KeyboardEvent, type ReactNode } from "react";
import { COMPOSER_HINT } from "@/lib/copilot/data";
import type { Attachment, ChatTab, QuickPrompt, Speed } from "@/lib/copilot/types";
import { AttachmentChip } from "./chat-items";
import { QuickPromptsMenu } from "./quick-prompts";
import { cn, IconButton, Segmented, Spark } from "./ui";
import { useVoice } from "./use-voice";

const ACCEPT = "image/*,.pdf";

function toAttachment(file: File, id: string): Attachment {
  const kind = file.type.startsWith("image/") ? "image" : file.type === "application/pdf" || /\.pdf$/i.test(file.name) ? "pdf" : "file";
  return { id, name: file.name, size: file.size, kind, previewUrl: kind === "image" ? URL.createObjectURL(file) : undefined };
}

export function Composer({
  tab,
  providerName,
  speed,
  webResearch,
  voiceLanguage,
  voiceAutoSend,
  savedPrompts,
  makeId,
  onDraft,
  onSubmit,
  onStop,
  onAttach,
  onRemoveAttachment,
  onRemoveQueued,
  onClearQueue,
  onPoint,
  onSpeed,
  onWeb,
  onSavePrompt,
  onDeletePrompt,
  onError,
}: {
  tab: ChatTab;
  providerName: string;
  speed: Speed;
  webResearch: boolean;
  voiceLanguage: string;
  voiceAutoSend: boolean;
  savedPrompts: QuickPrompt[];
  makeId: (prefix: string) => string;
  onDraft: (text: string) => void;
  onSubmit: (text?: string) => void;
  onStop: () => void;
  onAttach: (attachments: Attachment[]) => void;
  onRemoveAttachment: (attachment: Attachment) => void;
  onRemoveQueued: (id: string) => void;
  onClearQueue: () => void;
  onPoint: () => void;
  onSpeed: (speed: Speed) => void;
  onWeb: (on: boolean) => void;
  onSavePrompt: (prompt: QuickPrompt) => void;
  onDeletePrompt: (id: string) => void;
  onError: (message: string) => void;
}) {
  const textarea = useRef<HTMLTextAreaElement>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  const [promptsOpen, setPromptsOpen] = useState(false);
  const [dragging, setDragging] = useState(false);
  const draftBeforeVoice = useRef("");

  const voice = useVoice({
    lang: voiceLanguage,
    onText: (text) => onDraft(draftBeforeVoice.current ? `${draftBeforeVoice.current} ${text}` : text),
    onFinal: (text) => {
      if (voiceAutoSend) onSubmit(draftBeforeVoice.current ? `${draftBeforeVoice.current} ${text}` : text);
    },
    onError,
  });

  const toggleVoice = () => {
    if (voice.state === "idle") draftBeforeVoice.current = tab.draft.trim();
    voice.toggle();
  };

  // Grow with the text up to ~8 lines.
  useEffect(() => {
    const el = textarea.current;
    if (!el) return;
    el.style.height = "auto";
    el.style.height = `${Math.min(el.scrollHeight, 168)}px`;
  }, [tab.draft]);

  // Focus the message box when switching chats.
  useEffect(() => {
    textarea.current?.focus();
  }, [tab.id]);

  const addFiles = (files: FileList | File[]) => {
    const list = Array.from(files).filter((f) => f.type.startsWith("image/") || /\.pdf$/i.test(f.name));
    if (list.length === 0) {
      onError("Attach images or PDF files (sketches, site plans).");
      return;
    }
    onAttach(list.map((f) => toAttachment(f, makeId("file"))));
  };

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === "Enter" && !e.shiftKey && !e.nativeEvent.isComposing) {
      e.preventDefault();
      onSubmit();
    } else if (e.key === "Escape" && tab.busy) {
      e.preventDefault();
      onStop();
    } else if (e.key === " " && e.ctrlKey) {
      e.preventDefault();
      toggleVoice();
    }
  };

  const onPaste = (e: ClipboardEvent<HTMLTextAreaElement>) => {
    const files = Array.from(e.clipboardData.files);
    if (files.length) {
      e.preventDefault();
      addFiles(files);
    }
  };

  const onDrop = (e: DragEvent) => {
    e.preventDefault();
    setDragging(false);
    if (e.dataTransfer.files.length) addFiles(e.dataTransfer.files);
  };

  const hasText = tab.draft.trim().length > 0;
  const canSend = hasText || tab.attachments.length > 0;
  const listening = voice.state === "listening";

  return (
    <div className="relative border-t border-line bg-panel px-2.5 pt-2 pb-2.5">
      {tab.queue.length > 0 && (
        <div className="mb-2 rounded-md border border-line bg-surface/70 p-1.5" aria-label="Waiting requests">
          <div className="flex items-center justify-between px-1 pb-1">
            <span className="text-[11px] font-semibold text-fg-secondary">Waiting ({tab.queue.length})</span>
            <button
              type="button"
              onClick={onClearQueue}
              title="Remove every waiting request"
              className="rounded px-1 text-[11px] text-accent-text hover:underline focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
            >
              Clear
            </button>
          </div>
          <ol className="space-y-0.5">
            {tab.queue.map((q, i) => (
              <li key={q.id} className="flex items-center gap-1.5 rounded px-1 py-0.5 text-[11px] text-fg-secondary hover:bg-hover">
                <span className="w-3 text-right text-muted tabular-nums">{i + 1}</span>
                <span className="min-w-0 flex-1 truncate" title={q.text}>
                  {q.text}
                </span>
                <IconButton label="Remove from the queue" onClick={() => onRemoveQueued(q.id)} className="size-5">
                  <X className="size-3" />
                </IconButton>
              </li>
            ))}
          </ol>
        </div>
      )}

      {promptsOpen && (
        <QuickPromptsMenu
          saved={savedPrompts}
          draft={tab.draft}
          onClose={() => {
            setPromptsOpen(false);
            textarea.current?.focus();
          }}
          onPick={(p) => {
            setPromptsOpen(false);
            onSubmit(p.text);
          }}
          onSave={(p) => onSavePrompt({ id: p.id ?? makeId("prompt"), title: p.title, text: p.text, builtIn: false })}
          onDelete={onDeletePrompt}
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
          "rounded-lg border bg-input transition-colors focus-within:border-accent/80",
          dragging ? "border-accent border-dashed" : listening ? "border-recording/70" : "border-line-strong/50",
        )}
      >
        {tab.attachments.length > 0 && (
          <div className="flex flex-wrap gap-1 px-2 pt-2">
            {tab.attachments.map((a) => (
              <AttachmentChip key={a.id} attachment={a} onRemove={() => onRemoveAttachment(a)} />
            ))}
          </div>
        )}

        <label htmlFor={`composer-${tab.id}`} className="sr-only">
          Message to {providerName}
        </label>
        <textarea
          id={`composer-${tab.id}`}
          ref={textarea}
          rows={1}
          value={tab.draft}
          onChange={(e) => onDraft(e.target.value)}
          onKeyDown={onKeyDown}
          onPaste={onPaste}
          placeholder={
            listening ? "Speak now: your words appear here..." : `Ask ${providerName} to draw or check the drawing...`
          }
          className="block max-h-[168px] min-h-[40px] w-full resize-none bg-transparent px-3 pt-2.5 pb-1 text-xs leading-relaxed text-fg outline-none placeholder:text-muted panel-scroll"
        />

        <div className="@container/composer flex items-center gap-0.5 px-1.5 pb-1.5">
          <div className="flex min-w-0 flex-1 items-center gap-0.5 overflow-hidden">
          <input
            ref={fileInput}
            type="file"
            accept={ACCEPT}
            multiple
            hidden
            onChange={(e) => {
              if (e.target.files) addFiles(e.target.files);
              e.target.value = "";
            }}
          />
          <IconButton label="Attach images or PDF files (sketches, site plans)" onClick={() => fileInput.current?.click()}>
            <Paperclip className="size-3.5" />
          </IconButton>
          <IconButton
            label={listening ? "Stop listening (Ctrl+Space)" : "Speak your message (Ctrl+Space)"}
            onClick={toggleVoice}
            active={listening}
            className={cn(listening && "bg-recording-soft text-recording-text hover:bg-recording-soft")}
          >
            <Mic className={cn("size-3.5", listening && "animate-pulse-dot")} />
          </IconButton>
          <ToolbarChip
            label="Point"
            title="Point: click one or more points in the drawing (Enter when done, Esc cancels). Their coordinates go into your message."
            onClick={onPoint}
          >
            <MapPin aria-hidden className="size-3.5" />
          </ToolbarChip>
          <ToolbarChip
            label="Web"
            title={webResearch ? "Web research is on: the AI may search the internet for ideas" : "Web research is off"}
            active={webResearch}
            onClick={() => onWeb(!webResearch)}
          >
            <Globe aria-hidden className="size-3.5" />
          </ToolbarChip>
          <IconButton
            label="Quick prompts (⚡): ready-made requests and your saved ones"
            onClick={() => setPromptsOpen((o) => !o)}
            active={promptsOpen}
            data-quick-prompts-toggle=""
          >
            <Spark className="size-3.5" />
          </IconButton>

          <Segmented
            size="sm"
            label="Drafting speed"
            className="ml-1"
            value={speed}
            onChange={onSpeed}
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

          {tab.busy ? (
            <>
              {hasText && (
                <SendButton label="Add to queue (Enter): it runs by itself when this answer is done" onClick={() => onSubmit()} tone="soft">
                  <ListPlus className="size-4" />
                </SendButton>
              )}
              <SendButton label="Stop (Esc)" onClick={onStop} tone="danger">
                <Square className="size-3 fill-current" />
              </SendButton>
            </>
          ) : (
            <SendButton label="Send (Enter)" onClick={() => onSubmit()} disabled={!canSend}>
              <ArrowUp className="size-4" strokeWidth={2.4} />
            </SendButton>
          )}
        </div>
      </div>
    </div>
  );
}

export function ToolbarChip({
  label,
  title,
  active,
  onClick,
  children,
}: {
  label: string;
  title: string;
  active?: boolean;
  onClick: () => void;
  children: ReactNode;
}) {
  return (
    <button
      type="button"
      title={title}
      aria-label={label}
      aria-pressed={active}
      onClick={onClick}
      className={cn(
        "inline-flex h-7 shrink-0 items-center gap-1 rounded-md px-1.5 text-[11px] font-medium transition-colors",
        "outline-none focus-visible:ring-2 focus-visible:ring-focus",
        active ? "bg-accent-soft text-accent-text" : "text-muted hover:bg-hover hover:text-fg",
      )}
    >
      {children}
      <span className="hidden @[380px]/composer:inline">{label}</span>
    </button>
  );
}

export function SendButton({
  label,
  onClick,
  disabled,
  tone = "accent",
  children,
}: {
  label: string;
  onClick: () => void;
  disabled?: boolean;
  tone?: "accent" | "danger" | "soft";
  children: ReactNode;
}) {
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      disabled={disabled}
      onClick={onClick}
      className={cn(
        "ml-1 inline-flex size-7 shrink-0 items-center justify-center rounded-full transition-colors",
        "outline-none focus-visible:ring-2 focus-visible:ring-focus",
        tone === "accent" && "bg-accent text-accent-fg hover:bg-accent-hover disabled:bg-hover disabled:text-muted",
        tone === "danger" && "bg-recording text-recording-fg hover:brightness-110",
        tone === "soft" && "bg-accent-soft text-accent-text hover:brightness-110",
      )}
    >
      {children}
    </button>
  );
}
