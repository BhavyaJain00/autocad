"use client";

import { Clock, FileText, Plus, X } from "lucide-react";
import type { KeyboardEvent, ReactNode } from "react";
import { cn, IconButton, Spark, Spinner } from "./ui";

/** What a chat tab shows (the mock maps its ChatTab, the hosted panel maps HostTab). */
export interface TabView {
  id: string;
  title: string;
  drawingName: string;
  drawingClosed: boolean;
  /** The AI works in this chat. */
  busy: boolean;
  /** A question, approval or AutoCAD itself waits. */
  waiting?: boolean;
  statusText?: string | null;
  toolTip?: string;
}

export function ChatTabs({
  tabs,
  activeId,
  onSelect,
  onClose,
  onAdd,
  canAdd = true,
  addTitle = "New chat tab",
  aside,
}: {
  tabs: TabView[];
  activeId: string;
  onSelect: (id: string) => void;
  onClose: (id: string) => void;
  onAdd: () => void;
  canAdd?: boolean;
  addTitle?: string;
  /** Shown between the tabs and the + button ("2 of 3 chats working"). */
  aside?: ReactNode;
}) {
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
    const index = tabs.findIndex((t) => t.id === activeId);
    const next = (index + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length;
    onSelect(tabs[next].id);
    document.getElementById(`chat-tab-${tabs[next].id}`)?.focus();
  };

  return (
    <div className="flex items-center gap-1 border-b border-line bg-header px-2 pt-2">
      <div
        role="tablist"
        aria-label="Chats"
        onKeyDown={onKeyDown}
        className="flex min-w-0 flex-1 gap-1 overflow-x-auto panel-scroll [scrollbar-width:none]"
      >
        {tabs.map((tab) => {
          const selected = tab.id === activeId;
          const title =
            tab.toolTip ??
            `${tab.title} · ${tab.drawingName}${tab.drawingClosed ? " (closed)" : ""}${tab.statusText ? ` · ${tab.statusText}` : ""}`;
          return (
            <div
              key={tab.id}
              className={cn(
                "group relative flex w-[150px] shrink-0 flex-col rounded-t-md border border-b-0 px-2.5 pt-1.5 pb-2 transition-colors",
                selected ? "border-line-strong/40 bg-surface" : "border-transparent bg-transparent hover:bg-surface/60",
              )}
            >
              <button
                id={`chat-tab-${tab.id}`}
                type="button"
                role="tab"
                aria-selected={selected}
                tabIndex={selected ? 0 : -1}
                onClick={() => onSelect(tab.id)}
                title={title}
                className="flex min-w-0 flex-col items-start pr-4 text-left outline-none after:absolute after:inset-0 after:rounded-t-md focus-visible:after:ring-2 focus-visible:after:ring-focus"
              >
                <span className="flex w-full min-w-0 items-center gap-1.5">
                  {tab.waiting ? (
                    <Clock aria-label="Waiting for you" className="size-3 shrink-0 text-warning" />
                  ) : tab.busy ? (
                    <Spinner className="size-3 shrink-0 text-accent-text" />
                  ) : (
                    <Spark className="size-3 shrink-0 text-fg-secondary" />
                  )}
                  <span className={cn("truncate text-xs font-semibold", selected ? "text-fg" : "text-fg-secondary")}>
                    {tab.title}
                  </span>
                </span>
                <span
                  className={cn(
                    "mt-0.5 flex w-full min-w-0 items-center gap-1 pl-[18px] text-[11px]",
                    tab.drawingClosed ? "text-danger" : tab.waiting ? "text-warning" : "text-muted",
                  )}
                >
                  <FileText aria-hidden className="size-3 shrink-0" />
                  <span className="truncate">
                    {tab.waiting && tab.statusText ? tab.statusText : tab.drawingName}
                    {!tab.waiting && tab.drawingClosed && " (closed)"}
                  </span>
                </span>
              </button>
              <button
                type="button"
                aria-label={`Close ${tab.title}`}
                title="Close this chat"
                onClick={() => onClose(tab.id)}
                className={cn(
                  "absolute top-1.5 right-1.5 z-10 inline-flex size-4 items-center justify-center rounded text-muted hover:bg-hover hover:text-fg",
                  "outline-none focus-visible:ring-2 focus-visible:ring-focus",
                  !selected && "opacity-0 group-hover:opacity-100 focus-visible:opacity-100",
                )}
              >
                <X aria-hidden className="size-3" />
              </button>
              {selected && <span aria-hidden className="absolute inset-x-0 bottom-0 h-0.5 rounded-full bg-accent" />}
            </div>
          );
        })}
      </div>
      {aside}
      <IconButton label={addTitle} onClick={onAdd} disabled={!canAdd} className="mb-1.5">
        <Plus className="size-4" />
      </IconButton>
    </div>
  );
}
