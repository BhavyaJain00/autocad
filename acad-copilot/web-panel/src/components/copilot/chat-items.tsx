"use client";

import {
  Check,
  ChevronRight,
  CircleAlert,
  CircleCheck,
  CircleSlash,
  CircleX,
  FileText,
  Info,
  ListChecks,
  PenTool,
  ShieldAlert,
  TriangleAlert,
} from "lucide-react";
import { useState } from "react";
import { PROVIDERS, TOOL_TITLES } from "@/lib/copilot/data";
import type { ActivityRow, ApprovalDecision, Attachment, ChatItem } from "@/lib/copilot/types";
import { DrawingPreview } from "./drawing-preview";
import { Markdown } from "./markdown";
import { Button, cn, Spinner } from "./ui";

const providerName = (id: string) => PROVIDERS.find((p) => p.id === id)?.displayName ?? "AI";

/* ---------------------------------------------------------------- user */

export function AttachmentChip({ attachment, onRemove }: { attachment: Attachment; onRemove?: () => void }) {
  return (
    <span className="inline-flex max-w-full items-center gap-1.5 rounded-md border border-line bg-surface-alt py-0.5 pr-1 pl-0.5 text-[11px] text-fg-secondary">
      {attachment.previewUrl ? (
        // eslint-disable-next-line @next/next/no-img-element -- local object URL preview
        <img src={attachment.previewUrl} alt="" className="size-5 rounded object-cover" />
      ) : (
        <FileText aria-hidden className="ml-1 size-3.5 shrink-0 text-muted" />
      )}
      <span className="truncate">{attachment.name}</span>
      {onRemove && (
        <button
          type="button"
          onClick={onRemove}
          aria-label={`Remove ${attachment.name}`}
          title="Remove"
          className="rounded px-1 text-muted hover:bg-hover hover:text-fg focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
        >
          ×
        </button>
      )}
    </span>
  );
}

function UserMessage({ item }: { item: Extract<ChatItem, { kind: "user" }> }) {
  return (
    <div className="flex animate-fade-in justify-end pl-8">
      <div className="max-w-full rounded-lg rounded-br-sm bg-user-bubble px-3 py-2 text-xs leading-relaxed whitespace-pre-wrap text-user-bubble-fg shadow-sm">
        {item.text}
        {item.attachments.length > 0 && (
          <div className="mt-1.5 flex flex-wrap gap-1">
            {item.attachments.map((a) => (
              <AttachmentChip key={a.id} attachment={a} />
            ))}
          </div>
        )}
      </div>
    </div>
  );
}

/* ---------------------------------------------------------------- assistant */

function AssistantMessage({ item }: { item: Extract<ChatItem, { kind: "assistant" }> }) {
  return <Markdown text={item.text} streaming={item.streaming} />;
}

export function Thinking({ provider }: { provider: string }) {
  return (
    <p className="text-xs font-medium" role="status">
      <span className="text-shimmer">{providerName(provider)} is thinking...</span>
    </p>
  );
}

/* ---------------------------------------------------------------- CAD activity */

function rowTitle(row: ActivityRow) {
  if (row.tool === "run_commands") return row.title || "AutoCAD commands";
  const titles = TOOL_TITLES[row.tool];
  if (titles) return row.state === "running" ? titles[0] : row.state === "succeeded" ? titles[1] : titles[2];
  return row.title || row.tool.replace(/_/g, " ");
}

function RowIcon({ state }: { state: ActivityRow["state"] }) {
  switch (state) {
    case "running":
      return <Spinner className="size-3.5 text-accent-text" />;
    case "succeeded":
      return <CircleCheck aria-label="Done" className="size-3.5 text-success" />;
    case "failed":
      return <CircleX aria-label="Failed" className="size-3.5 text-danger" />;
    case "stopped":
      return <CircleSlash aria-label="Stopped" className="size-3.5 text-muted" />;
  }
}

function ActivityRowView({ row }: { row: ActivityRow }) {
  const [open, setOpen] = useState(false);
  const expandable = Boolean(row.commands?.length);
  const summary = row.state === "succeeded" && row.outcome ? row.outcome : row.summary;

  return (
    <li className="animate-fade-in">
      <button
        type="button"
        disabled={!expandable}
        onClick={() => setOpen((o) => !o)}
        aria-expanded={expandable ? open : undefined}
        className={cn(
          "flex w-full items-center gap-2 rounded px-1.5 py-1 text-left",
          expandable && "hover:bg-hover focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none",
        )}
      >
        <RowIcon state={row.state} />
        <span className={cn("min-w-0 truncate text-xs", row.state === "running" ? "text-fg" : "text-fg-secondary")}>
          {rowTitle(row)}
        </span>
        {summary && <span className="min-w-0 flex-1 truncate text-[11px] text-muted">{summary}</span>}
        {!summary && <span className="flex-1" />}
        {expandable && (
          <ChevronRight aria-hidden className={cn("size-3 shrink-0 text-muted transition-transform", open && "rotate-90")} />
        )}
      </button>
      {open && row.commands && (
        <ol className="my-1 ml-7 space-y-0.5 rounded bg-code px-2 py-1.5 font-mono text-[10.5px] text-fg-secondary">
          {row.commands.map((command, i) => (
            <li key={i} className="truncate" title={command}>
              <span className="mr-1.5 text-muted select-none">Command:</span>
              {command}
            </li>
          ))}
        </ol>
      )}
      {row.preview && row.state === "succeeded" && (
        <div className="mt-1 mb-1 ml-7 max-w-[220px]">
          <DrawingPreview />
        </div>
      )}
    </li>
  );
}

function ActivityGroup({
  item,
  onToggle,
}: {
  item: Extract<ChatItem, { kind: "activity" }>;
  onToggle: () => void;
}) {
  const running = item.rows.some((r) => r.state === "running");
  const failed = item.rows.filter((r) => r.state === "failed").length;
  const count = `${item.rows.length} action${item.rows.length === 1 ? "" : "s"}${failed ? ` · ${failed} failed` : ""}`;

  return (
    <section className="animate-fade-in rounded-lg border border-line bg-surface/70" aria-label="CAD activity">
      <button
        type="button"
        onClick={onToggle}
        aria-expanded={!item.collapsed}
        title="Show or hide what the AI did in AutoCAD"
        className="flex w-full items-center gap-2 rounded-t-lg px-2.5 py-2 text-left hover:bg-hover/60 focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
      >
        <PenTool aria-hidden className="size-3.5 text-accent-text" />
        <span className="flex-1 text-xs font-semibold text-fg">CAD activity</span>
        {running && <Spinner className="size-3 text-accent-text" />}
        <span className={cn("text-[11px] tabular-nums", failed ? "text-danger" : "text-muted")}>{count}</span>
        <ChevronRight aria-hidden className={cn("size-3.5 text-muted transition-transform", !item.collapsed && "rotate-90")} />
      </button>
      {!item.collapsed && (
        <ul className="border-t border-line px-1 py-1">
          {item.rows.map((row) => (
            <ActivityRowView key={row.id} row={row} />
          ))}
        </ul>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- plan */

function PlanCard({ item, onToggle }: { item: Extract<ChatItem, { kind: "plan" }>; onToggle: () => void }) {
  const done = item.steps.filter((s) => s.state === "done").length;
  const finished = done === item.steps.length;
  return (
    <section className="animate-fade-in rounded-lg border border-accent-soft-line/50 bg-accent-soft/35" aria-label="Task progress">
      <button
        type="button"
        onClick={onToggle}
        aria-expanded={!item.collapsed}
        title="Show or hide the tasks"
        className="flex w-full items-center gap-2 px-2.5 py-2 text-left focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
      >
        <ListChecks aria-hidden className="size-3.5 text-accent-text" />
        <span className="min-w-0 flex-1 truncate text-xs font-semibold text-fg">{item.title}</span>
        <span className="text-[11px] text-muted tabular-nums">
          {done} of {item.steps.length}
        </span>
        <ChevronRight aria-hidden className={cn("size-3.5 text-muted transition-transform", !item.collapsed && "rotate-90")} />
      </button>
      {!item.collapsed && (
        <div className="px-2.5 pb-2.5">
          <div className="mb-2 h-1 overflow-hidden rounded-full bg-segment-track" aria-hidden>
            <div
              className={cn("h-full rounded-full transition-[width] duration-500", finished ? "bg-success" : "bg-accent")}
              style={{ width: `${(done / item.steps.length) * 100}%` }}
            />
          </div>
          <ol className="space-y-1">
            {item.steps.map((step) => (
              <li key={step.id} className="flex items-center gap-2 text-xs">
                {step.state === "done" ? (
                  <span className="flex size-3.5 items-center justify-center rounded-full bg-success text-white">
                    <Check aria-label="Done" className="size-2.5" strokeWidth={3} />
                  </span>
                ) : step.state === "active" ? (
                  <Spinner className="size-3.5 text-accent-text" />
                ) : (
                  <span aria-hidden className="size-3.5 rounded-full border border-line-strong" />
                )}
                <span className={cn(step.state === "done" ? "text-muted line-through decoration-muted/50" : step.state === "active" ? "font-medium text-fg" : "text-fg-secondary")}>
                  {step.text}
                </span>
              </li>
            ))}
          </ol>
        </div>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- approval */

function ApprovalCard({
  item,
  onDecide,
}: {
  item: Extract<ChatItem, { kind: "approval" }>;
  onDecide: (decision: ApprovalDecision) => void;
}) {
  const [details, setDetails] = useState(false);
  const decided = item.decision;
  return (
    <section
      className={cn(
        "animate-fade-in rounded-lg border p-2.5",
        decided ? "border-line bg-surface/60" : "border-warning-line bg-warning-soft",
      )}
      role={decided ? undefined : "alertdialog"}
      aria-label="Approval needed"
    >
      <div className="flex items-start gap-2">
        <ShieldAlert aria-hidden className={cn("mt-px size-4 shrink-0", decided ? "text-muted" : "text-warning")} />
        <div className="min-w-0 flex-1">
          <p className="text-xs font-semibold text-fg">
            {decided ? (decided === "rejected" ? "Rejected" : "Approved") : "Approval needed"}
            <span className="font-normal text-muted"> · </span>
            <code className="rounded bg-code px-1 font-mono text-[11px] text-accent-text">{item.command}</code>
          </p>
          <p className="mt-0.5 text-[11px] leading-snug text-fg-secondary">{item.reason}</p>
          {!decided && <p className="mt-0.5 text-[11px] text-muted">Nothing runs until you choose.</p>}
          <button
            type="button"
            onClick={() => setDetails((d) => !d)}
            aria-expanded={details}
            className="mt-1 inline-flex items-center gap-0.5 text-[11px] text-accent-text hover:underline focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
          >
            <ChevronRight aria-hidden className={cn("size-3 transition-transform", details && "rotate-90")} />
            Details
          </button>
          {details && (
            <pre className="mt-1 overflow-x-auto rounded bg-code p-1.5 font-mono text-[10.5px] whitespace-pre-wrap text-fg-secondary">
              {item.details}
            </pre>
          )}
        </div>
      </div>
      {!decided && (
        <div className="mt-2 flex flex-wrap gap-1.5 pl-6">
          <Button size="sm" variant="primary" onClick={() => onDecide("approved")}>
            Approve
          </Button>
          <Button size="sm" onClick={() => onDecide("rejected")}>
            Reject
          </Button>
          <Button size="sm" variant="ghost" onClick={() => onDecide("always")} title="Run this without asking until New chat">
            Always allow
          </Button>
        </div>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- notice */

function Notice({ item }: { item: Extract<ChatItem, { kind: "notice" }> }) {
  const Icon = item.tone === "error" ? CircleAlert : item.tone === "warning" ? TriangleAlert : item.tone === "success" ? CircleCheck : Info;
  return (
    <p
      role={item.tone === "error" ? "alert" : "status"}
      className={cn(
        "flex animate-fade-in items-start gap-2 rounded-md border px-2.5 py-1.5 text-[11px] leading-snug",
        item.tone === "error" && "border-danger-line bg-danger-soft text-fg",
        item.tone === "warning" && "border-warning-line bg-warning-soft text-fg",
        item.tone === "success" && "border-success/40 bg-success-soft text-fg",
        item.tone === "info" && "border-line bg-surface text-fg-secondary",
      )}
    >
      <Icon
        aria-hidden
        className={cn(
          "mt-px size-3.5 shrink-0",
          item.tone === "error" && "text-danger",
          item.tone === "warning" && "text-warning",
          item.tone === "success" && "text-success",
          item.tone === "info" && "text-muted",
        )}
      />
      {item.text}
    </p>
  );
}

/* ---------------------------------------------------------------- list */

export function ChatItemView({
  item,
  onToggle,
  onDecide,
}: {
  item: ChatItem;
  onToggle: (id: string) => void;
  onDecide: (id: string, decision: ApprovalDecision) => void;
}) {
  switch (item.kind) {
    case "user":
      return <UserMessage item={item} />;
    case "assistant":
      return <AssistantMessage item={item} />;
    case "thinking":
      return <Thinking provider={item.provider} />;
    case "activity":
      return <ActivityGroup item={item} onToggle={() => onToggle(item.id)} />;
    case "plan":
      return <PlanCard item={item} onToggle={() => onToggle(item.id)} />;
    case "approval":
      return <ApprovalCard item={item} onDecide={(d) => onDecide(item.id, d)} />;
    case "notice":
      return <Notice item={item} />;
  }
}
