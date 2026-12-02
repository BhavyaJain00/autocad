"use client";

import { Pencil, Trash2, X, Zap } from "lucide-react";
import { useEffect, useRef, useState } from "react";
import { BUILT_IN_QUICK_PROMPTS } from "@/lib/copilot/data";
import type { QuickPrompt } from "@/lib/copilot/types";
import { Button, cn, IconButton, SectionTitle } from "./ui";

/** Quick prompts (⚡): ready-made requests plus the user's saved ones. */
export function QuickPromptsMenu({
  builtIns = BUILT_IN_QUICK_PROMPTS,
  saved,
  draft,
  onPick,
  onSave,
  onDelete,
  onClose,
}: {
  builtIns?: QuickPrompt[];
  saved: QuickPrompt[];
  draft: string;
  onPick: (prompt: QuickPrompt) => void;
  /** id is null for a new prompt. */
  onSave: (prompt: { id: string | null; title: string; text: string }) => void;
  onDelete: (id: string) => void;
  onClose: () => void;
}) {
  const [editing, setEditing] = useState<QuickPrompt | null>(null);
  const [title, setTitle] = useState("");
  const [text, setText] = useState("");
  const [error, setError] = useState<string | null>(null);
  const root = useRef<HTMLDivElement>(null);

  useEffect(() => {
    root.current?.querySelector<HTMLElement>("button[data-first]")?.focus();
    const onDown = (e: MouseEvent) => {
      const target = e.target as HTMLElement;
      if (!root.current?.contains(target) && !target.closest("[data-quick-prompts-toggle]")) onClose();
    };
    document.addEventListener("mousedown", onDown);
    return () => document.removeEventListener("mousedown", onDown);
  }, [onClose]);

  const startEdit = (prompt: QuickPrompt | null) => {
    setEditing(prompt ?? { id: "", title: "", text: draft, builtIn: false });
    setTitle(prompt?.title ?? draft.split(/\s+/).slice(0, 5).join(" "));
    setText(prompt?.text ?? draft);
    setError(null);
  };

  const save = () => {
    if (!title.trim()) return setError("Give it a name for the menu.");
    if (!text.trim()) return setError("Write the message it sends.");
    onSave({ id: editing?.id || null, title: title.trim(), text: text.trim() });
    setEditing(null);
  };

  return (
    <div
      ref={root}
      role="dialog"
      aria-label="Quick prompts"
      onKeyDown={(e) => {
        if (e.key === "Escape") {
          e.stopPropagation();
          if (editing) setEditing(null);
          else onClose();
        }
      }}
      className="absolute right-2 bottom-full left-2 z-30 mb-2 flex max-h-[min(440px,70vh)] animate-fade-in flex-col overflow-hidden rounded-lg border border-line bg-surface shadow-pop"
    >
      <div className="flex items-center gap-2 border-b border-line px-3 py-2">
        <Zap aria-hidden className="size-3.5 text-accent-text" />
        <SectionTitle className="flex-1">Quick prompts</SectionTitle>
        <IconButton label="Close (Esc)" onClick={onClose} className="size-6">
          <X className="size-3.5" />
        </IconButton>
      </div>

      {editing ? (
        <div className="space-y-2 p-3">
          <label className="block text-[11px] font-semibold text-fg-secondary">
            Name in the menu
            <input
              autoFocus
              value={title}
              onChange={(e) => setTitle(e.target.value)}
              className="mt-1 block h-7 w-full rounded-md border border-line-strong/60 bg-input px-2 text-xs font-normal text-fg outline-none focus:border-accent"
            />
          </label>
          <label className="block text-[11px] font-semibold text-fg-secondary">
            Message
            <textarea
              value={text}
              onChange={(e) => setText(e.target.value)}
              rows={4}
              className="mt-1 block w-full resize-none rounded-md border border-line-strong/60 bg-input px-2 py-1.5 text-xs font-normal text-fg outline-none panel-scroll focus:border-accent"
            />
          </label>
          {error && <p className="text-[11px] text-danger">{error}</p>}
          <div className="flex justify-end gap-1.5">
            <Button size="sm" variant="ghost" onClick={() => setEditing(null)}>
              Cancel
            </Button>
            <Button size="sm" variant="primary" onClick={save}>
              Save
            </Button>
          </div>
        </div>
      ) : (
        <div className="min-h-0 flex-1 overflow-y-auto p-1.5 panel-scroll">
          <ul>
            {builtIns.map((prompt, i) => (
              <li key={prompt.id}>
                <PromptButton prompt={prompt} first={i === 0} onPick={onPick} />
              </li>
            ))}
          </ul>
          {saved.length > 0 && (
            <>
              <SectionTitle className="mt-2 mb-1 px-2">Yours</SectionTitle>
              <ul>
                {saved.map((prompt) => (
                  <li key={prompt.id} className="group flex items-center">
                    <PromptButton prompt={prompt} onPick={onPick} />
                    <IconButton label="Edit" onClick={() => startEdit(prompt)} className="size-6 opacity-0 group-hover:opacity-100 focus-visible:opacity-100">
                      <Pencil className="size-3" />
                    </IconButton>
                    <IconButton label="Delete" onClick={() => onDelete(prompt.id)} className="size-6 opacity-0 group-hover:opacity-100 focus-visible:opacity-100">
                      <Trash2 className="size-3" />
                    </IconButton>
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}

      {!editing && (
        <div className="border-t border-line p-1.5">
          <button
            type="button"
            disabled={!draft.trim()}
            onClick={() => startEdit(null)}
            title={draft.trim() ? undefined : "Type a message first, then save it here to reuse it with one click"}
            className="w-full rounded-md px-2 py-1.5 text-left text-[11px] font-semibold text-accent-text hover:bg-hover disabled:cursor-not-allowed disabled:text-muted disabled:hover:bg-transparent focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
          >
            + Save current message as a quick prompt
          </button>
        </div>
      )}
    </div>
  );
}

function PromptButton({ prompt, first, onPick }: { prompt: QuickPrompt; first?: boolean; onPick: (p: QuickPrompt) => void }) {
  return (
    <button
      type="button"
      data-first={first ? "" : undefined}
      onClick={() => onPick(prompt)}
      title={prompt.text}
      className={cn(
        "flex w-full min-w-0 flex-1 flex-col rounded-md px-2 py-1.5 text-left hover:bg-hover",
        "focus-visible:bg-hover focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none",
      )}
    >
      <span className="truncate text-xs font-semibold text-fg">{prompt.title}</span>
      <span className="truncate text-[11px] text-muted">{prompt.text}</span>
    </button>
  );
}
