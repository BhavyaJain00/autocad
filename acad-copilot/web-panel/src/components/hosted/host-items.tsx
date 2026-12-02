"use client";

import {
  ArrowLeftRight,
  Check,
  ChevronRight,
  CircleAlert,
  CircleCheck,
  CircleDashed,
  CircleQuestionMark,
  CircleSlash,
  CircleX,
  Eye,
  FileDown,
  FileText,
  Flag,
  ListChecks,
  MousePointer2,
  PenTool,
  RotateCcw,
  ShieldAlert,
  TriangleAlert,
  Wrench,
} from "lucide-react";
import { memo, useEffect, useRef, useState } from "react";
import { Markdown } from "@/components/copilot/markdown";
import { Button, cn, Spinner } from "@/components/copilot/ui";
import type {
  ActivityRowState,
  CommandStepState,
  HostActivityRow,
  HostCommand,
  HostItem,
  HostPlan,
  HostPlanTaskStatus,
  HostQuestion,
} from "@/lib/host/protocol";

type Send = (command: HostCommand) => void;
type Item<K extends HostItem["kind"]> = Extract<HostItem, { kind: K }>;

const focusRing = "outline-none focus-visible:ring-2 focus-visible:ring-focus";

/* ---------------------------------------------------------------- user / assistant */

function UserMessage({ item }: { item: Item<"user"> }) {
  return (
    <div className="flex animate-fade-in justify-end pl-8">
      <div className="max-w-full rounded-lg rounded-br-sm bg-user-bubble px-3 py-2 text-xs leading-relaxed text-user-bubble-fg shadow-sm">
        {item.fromQueue && (
          <span className="mb-1 inline-block rounded bg-black/15 px-1.5 py-px text-[10px] font-semibold tracking-wide uppercase opacity-80">
            from queue
          </span>
        )}
        {item.text && <p className="break-words whitespace-pre-wrap">{item.text}</p>}
        {item.attachments.length > 0 && (
          <div className="mt-1.5 flex flex-wrap gap-1">
            {item.attachments.map((name, i) => (
              <span key={`${name}-${i}`} className="inline-flex max-w-full items-center gap-1 rounded bg-black/15 px-1.5 py-0.5 text-[11px]">
                <FileText aria-hidden className="size-3 shrink-0" />
                <span className="truncate">{name}</span>
              </span>
            ))}
          </div>
        )}
        {item.selectionNote && (
          <p className="mt-1.5 flex items-center gap-1 text-[11px] opacity-80">
            <MousePointer2 aria-hidden className="size-3 shrink-0" />
            <span className="truncate">{item.selectionNote}</span>
          </p>
        )}
      </div>
    </div>
  );
}

const AssistantMessage = memo(function AssistantMessage({ text, streaming }: { text: string; streaming: boolean }) {
  return <Markdown text={text} streaming={streaming} />;
});

/* ---------------------------------------------------------------- CAD activity */

function RowStateIcon({ state }: { state: ActivityRowState }) {
  switch (state) {
    case "running":
      return <Spinner className="size-3.5 shrink-0 text-accent-text" />;
    case "succeeded":
      return <CircleCheck aria-label="Done" className="size-3.5 shrink-0 text-success" />;
    case "failed":
      return <CircleX aria-label="Failed" className="size-3.5 shrink-0 text-danger" />;
    case "cancelled":
      return <CircleSlash aria-label="Stopped" className="size-3.5 shrink-0 text-muted" />;
  }
}

function StepStateIcon({ state }: { state: CommandStepState }) {
  switch (state) {
    case "done":
      return <Check aria-label="Done" className="size-3 shrink-0 text-success" strokeWidth={3} />;
    case "warning":
      return <TriangleAlert aria-label="Warning" className="size-3 shrink-0 text-warning" />;
    case "failed":
      return <CircleX aria-label="Failed" className="size-3 shrink-0 text-danger" />;
    case "not-run":
      return <CircleSlash aria-label="Not run" className="size-3 shrink-0 text-muted" />;
    default:
      return <CircleDashed aria-label="Typed" className="size-3 shrink-0 text-muted" />;
  }
}

function ActivityRow({ itemId, row, send }: { itemId: string; row: HostActivityRow; send: Send }) {
  const rowCmd = (action: "toggle" | "toggleSteps" | "openExport") => send({ cmd: "row", itemId, rowId: row.id, action });
  const KindIcon = row.kind === "look" ? Eye : null;
  const resultLine = row.outcome ?? (row.showResultLine ? row.resultSummary : null);

  return (
    <li className="animate-fade-in py-0.5">
      <button
        type="button"
        disabled={!row.hasDetails}
        onClick={() => rowCmd("toggle")}
        aria-expanded={row.hasDetails ? row.expanded : undefined}
        title={row.hasDetails ? (row.expanded ? "Hide the details" : "Show the call and its result") : undefined}
        className={cn(
          "flex w-full items-center gap-2 rounded px-1.5 py-1 text-left",
          row.hasDetails && cn("hover:bg-hover", focusRing),
        )}
      >
        <RowStateIcon state={row.state} />
        <span className={cn("min-w-0 shrink truncate text-xs", row.state === "running" ? "font-medium text-fg" : "text-fg-secondary")}>
          {row.title}
        </span>
        {KindIcon && <KindIcon aria-hidden className="size-3 shrink-0 text-muted" />}
        <span className="min-w-0 flex-1 truncate text-[11px] text-muted">{row.stepCountText ?? row.subtitle}</span>
        {row.duration && <span className="shrink-0 text-[10.5px] text-muted tabular-nums">{row.duration}</span>}
        {row.hasDetails && (
          <ChevronRight aria-hidden className={cn("size-3 shrink-0 text-muted transition-transform", row.expanded && "rotate-90")} />
        )}
      </button>

      <div className="ml-[26px] space-y-1 pr-1.5">
        {row.steps.length > 0 && (
          <ol className="space-y-px rounded-md bg-code px-2 py-1.5 font-mono text-[10.5px] leading-[1.55] text-fg-secondary">
            {row.steps.map((step) => (
              <li key={step.number} title={step.toolTip}>
                <div className="flex min-w-0 items-center gap-1.5">
                  <StepStateIcon state={step.state} />
                  <span className={cn("min-w-0 truncate", step.state === "failed" && "text-danger", step.state === "not-run" && "text-muted line-through")}>
                    {step.text}
                  </span>
                  {step.note && <span className="min-w-0 shrink-[2] truncate font-sans text-muted">· {step.note}</span>}
                </div>
                {step.problem && (
                  <p className={cn("ml-[18px] font-sans text-[11px] leading-snug", step.state === "failed" ? "text-danger" : "text-warning")}>
                    {step.problem}
                  </p>
                )}
                {step.autoFixed && <p className="ml-[18px] font-sans text-[11px] leading-snug text-success">{step.autoFixed}</p>}
              </li>
            ))}
            {row.hasHiddenSteps && (
              <li>
                <button
                  type="button"
                  onClick={() => rowCmd("toggleSteps")}
                  className={cn("mt-0.5 rounded font-sans text-[11px] text-accent-text hover:underline", focusRing)}
                >
                  {row.moreStepsText}
                </button>
              </li>
            )}
          </ol>
        )}

        {resultLine && <p className="text-[11px] leading-snug text-fg-secondary">{resultLine}</p>}

        {row.warnings.length > 0 && (
          <ul className="space-y-0.5">
            {row.warnings.map((w, i) => (
              <li key={i} className="flex items-start gap-1.5 text-[11px] leading-snug text-warning">
                <TriangleAlert aria-hidden className="mt-px size-3 shrink-0" />
                <span>{w}</span>
              </li>
            ))}
          </ul>
        )}

        {row.error && (
          <p className="flex items-start gap-1.5 rounded-md border border-danger-line bg-danger-soft px-2 py-1 text-[11px] leading-snug text-fg">
            <CircleAlert aria-hidden className="mt-px size-3 shrink-0 text-danger" />
            <span className="min-w-0 break-words">{row.error}</span>
          </p>
        )}

        {row.checkpointText && (
          <p className="flex items-center gap-1.5 text-[11px] text-muted">
            <Flag aria-hidden className="size-3 shrink-0" />
            {row.checkpointText}
          </p>
        )}

        {row.picture && (
          // eslint-disable-next-line @next/next/no-img-element -- picture served by the host (data: or https URL)
          <img
            src={row.picture}
            alt="Picture of the drawing"
            className="mt-1 block max-h-[320px] w-full max-w-[300px] rounded-md border border-line bg-canvas object-contain"
          />
        )}

        {row.exportFileName && (
          <button
            type="button"
            onClick={() => rowCmd("openExport")}
            title="Show the file in Explorer"
            className={cn("inline-flex max-w-full items-center gap-1.5 rounded-md border border-line bg-surface px-2 py-1 text-[11px] text-accent-text hover:bg-hover", focusRing)}
          >
            <FileDown aria-hidden className="size-3.5 shrink-0" />
            <span className="truncate">{row.exportFileName}</span>
          </button>
        )}

        {row.expanded && row.detailsText && (
          <pre className="max-h-64 overflow-auto rounded-md border border-line bg-code p-2 font-mono text-[10.5px] leading-snug whitespace-pre-wrap text-fg-secondary panel-scroll">
            {row.detailsText}
          </pre>
        )}
      </div>
    </li>
  );
}

function ActivityGroup({ item, send }: { item: Item<"activity">; send: Send }) {
  return (
    <section className="animate-fade-in rounded-lg border border-line bg-surface/70 shadow-sm" aria-label="CAD activity">
      <button
        type="button"
        onClick={() => send({ cmd: "item", itemId: item.id, action: "toggle" })}
        aria-expanded={item.expanded}
        title="Show or hide what the AI did in AutoCAD"
        className={cn("flex w-full items-center gap-2 rounded-t-lg px-2.5 py-2 text-left hover:bg-hover/60", focusRing)}
      >
        <PenTool aria-hidden className="size-3.5 text-accent-text" />
        <span className="flex-1 text-xs font-semibold text-fg">CAD activity</span>
        {item.running && <Spinner className="size-3 text-accent-text" />}
        <span className={cn("text-[11px] tabular-nums", item.failed ? "text-danger" : "text-muted")}>{item.countText}</span>
        <ChevronRight aria-hidden className={cn("size-3.5 text-muted transition-transform", item.expanded && "rotate-90")} />
      </button>
      {item.expanded && (
        <ul className="border-t border-line px-1 py-1">
          {item.rows.map((row) => (
            <ActivityRow key={row.id} itemId={item.id} row={row} send={send} />
          ))}
        </ul>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- plan */

function TaskIcon({ status }: { status: HostPlanTaskStatus }) {
  switch (status) {
    case "completed":
      return (
        <span className="flex size-3.5 shrink-0 items-center justify-center rounded-full bg-success text-white">
          <Check aria-label="Done" className="size-2.5" strokeWidth={3} />
        </span>
      );
    case "in-progress":
      return <Spinner className="size-3.5 shrink-0 text-accent-text" />;
    case "failed":
      return <CircleX aria-label="Failed" className="size-3.5 shrink-0 text-danger" />;
    case "skipped":
      return <CircleSlash aria-label="Skipped" className="size-3.5 shrink-0 text-muted" />;
    default:
      return <span aria-hidden className="size-3.5 shrink-0 rounded-full border border-line-strong" />;
  }
}

/**
 * One-line task progress pinned above the message box while the AI works: header, what happens now, elapsed time and
 * a thin progress bar; expands to the task list.
 */
export function PinnedPlan({
  plan,
  activity,
  onToggle,
}: {
  plan: HostPlan;
  activity: { text: string; elapsed: string } | null;
  onToggle: () => void;
}) {
  const now = activity?.text ?? (plan.current ? `Now: ${plan.current}` : plan.title);
  const finished = plan.total > 0 && plan.done === plan.total;
  return (
    <section className="animate-fade-in overflow-hidden rounded-md border border-accent-soft-line/50 bg-surface" aria-label="Task progress">
      <button
        type="button"
        onClick={onToggle}
        aria-expanded={plan.expanded}
        title="Show or hide the tasks"
        className={cn("flex w-full items-center gap-2 px-2.5 py-1.5 text-left hover:bg-hover/60", focusRing)}
      >
        <Spinner className="size-3 shrink-0 text-accent-text" />
        <span className="shrink-0 text-[11px] font-semibold text-fg tabular-nums">{plan.header}</span>
        <span className="min-w-0 flex-1 truncate text-[11px] text-fg-secondary" role="status" aria-live="polite">
          {now}
        </span>
        {activity && <span className="shrink-0 text-[11px] text-muted tabular-nums">{activity.elapsed}</span>}
        <ChevronRight aria-hidden className={cn("size-3.5 shrink-0 text-muted transition-transform", plan.expanded && "-rotate-90")} />
      </button>
      {plan.expanded && (
        <ol className="max-h-40 space-y-1 overflow-y-auto border-t border-line px-2.5 py-2 panel-scroll">
          {plan.tasks.map((task) => (
            <li key={task.number} className="flex items-start gap-2 text-xs">
              <span className="mt-px flex">
                <TaskIcon status={task.status} />
              </span>
              <span
                className={cn(
                  "min-w-0",
                  task.status === "completed" && "text-muted",
                  task.status === "skipped" && "text-muted line-through",
                  task.status === "in-progress" && "font-medium text-fg",
                  task.status === "failed" && "text-danger",
                  task.status === "pending" && "text-fg-secondary",
                )}
              >
                {task.title}
              </span>
            </li>
          ))}
        </ol>
      )}
      <div className="h-0.5 bg-segment-track" aria-hidden>
        <div
          className={cn("h-full transition-[width] duration-500", finished ? "bg-success" : "bg-accent")}
          style={{ width: `${plan.total ? (plan.done / plan.total) * 100 : 0}%` }}
        />
      </div>
    </section>
  );
}

/** Task progress card in the conversation. */
export function PlanCard({ plan, onToggle, pinned }: { plan: HostPlan; onToggle: () => void; pinned?: boolean }) {
  const finished = plan.total > 0 && plan.done === plan.total;
  const subtitle = plan.current ? `Now: ${plan.current}` : plan.title;
  return (
    <section
      className={cn(
        "animate-fade-in rounded-lg border",
        pinned ? "border-accent-soft-line/60 bg-surface shadow-pop" : "border-accent-soft-line/50 bg-accent-soft/35",
      )}
      aria-label="Task progress"
    >
      <button
        type="button"
        onClick={onToggle}
        aria-expanded={plan.expanded}
        title="Show or hide the tasks"
        className={cn("flex w-full items-center gap-2 px-2.5 py-2 text-left", focusRing)}
      >
        <ListChecks aria-hidden className="size-3.5 shrink-0 text-accent-text" />
        <span className="min-w-0 flex-1">
          <span className="block truncate text-xs font-semibold text-fg">{plan.header}</span>
          {subtitle && <span className="block truncate text-[11px] text-muted">{subtitle}</span>}
        </span>
        <ChevronRight aria-hidden className={cn("size-3.5 shrink-0 text-muted transition-transform", plan.expanded && "rotate-90")} />
      </button>
      <div className="px-2.5 pb-2">
        <div className="h-1 overflow-hidden rounded-full bg-segment-track" aria-hidden>
          <div
            className={cn("h-full rounded-full transition-[width] duration-500", finished ? "bg-success" : "bg-accent")}
            style={{ width: `${plan.total ? (plan.done / plan.total) * 100 : 0}%` }}
          />
        </div>
        {plan.expanded && (
          <ol className={cn("mt-2 space-y-1", pinned && "max-h-40 overflow-y-auto panel-scroll")}>
            {plan.tasks.map((task) => (
              <li key={task.number} className="flex items-start gap-2 text-xs">
                <span className="mt-px flex">
                  <TaskIcon status={task.status} />
                </span>
                <span
                  className={cn(
                    "min-w-0",
                    task.status === "completed" && "text-muted",
                    task.status === "skipped" && "text-muted line-through",
                    task.status === "in-progress" && "font-medium text-fg",
                    task.status === "failed" && "text-danger",
                    task.status === "pending" && "text-fg-secondary",
                  )}
                >
                  {task.title}
                </span>
              </li>
            ))}
          </ol>
        )}
      </div>
    </section>
  );
}

/* ---------------------------------------------------------------- question */

function CustomAnswer({ initial, onChange }: { initial: string; onChange: (text: string) => void }) {
  const [text, setText] = useState(initial);
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  return (
    <textarea
      autoFocus
      rows={2}
      value={text}
      placeholder="Type your answer..."
      onChange={(e) => {
        const value = e.target.value;
        setText(value);
        window.clearTimeout(timer.current);
        timer.current = window.setTimeout(() => onChange(value), 250);
      }}
      onBlur={() => {
        window.clearTimeout(timer.current);
        onChange(text);
      }}
      className="mt-1.5 block w-full resize-none rounded-md border border-line-strong/60 bg-input px-2 py-1.5 text-xs text-fg outline-none placeholder:text-muted focus:border-accent"
    />
  );
}

function QuestionBlock({ itemId, index, q, answered, send }: { itemId: string; index: number; q: HostQuestion; answered: boolean; send: Send }) {
  return (
    <div className="space-y-1.5">
      {q.header && (
        <span className="inline-block rounded bg-accent-soft px-1.5 py-px text-[10px] font-bold tracking-wide text-accent-text uppercase">
          {q.header}
        </span>
      )}
      <p className="text-xs font-semibold leading-snug text-fg">{q.question}</p>
      {answered ? (
        <p className="flex items-start gap-1.5 text-xs text-fg-secondary">
          <Check aria-hidden className="mt-0.5 size-3 shrink-0 text-success" strokeWidth={3} />
          <span>{q.answerText || "No answer"}</span>
        </p>
      ) : (
        <>
          {q.multiSelect && q.options.length > 0 && <p className="text-[11px] text-muted">Select all that apply</p>}
          <div className="space-y-1" role={q.multiSelect ? "group" : "radiogroup"} aria-label={q.question}>
            {q.options.map((option, o) => (
              <button
                key={o}
                type="button"
                role={q.multiSelect ? "checkbox" : "radio"}
                aria-checked={option.selected}
                onClick={() => send({ cmd: "item", itemId, action: "choose", question: index, option: o })}
                className={cn(
                  "flex w-full items-start gap-2 rounded-md border px-2.5 py-2 text-left transition-colors",
                  option.selected ? "border-accent bg-accent-soft" : "border-line bg-surface hover:border-accent-soft-line hover:bg-hover",
                  focusRing,
                )}
              >
                <span
                  aria-hidden
                  className={cn(
                    "mt-px flex size-3.5 shrink-0 items-center justify-center border",
                    q.multiSelect ? "rounded-[3px]" : "rounded-full",
                    option.selected ? "border-accent bg-accent text-white" : "border-line-strong",
                  )}
                >
                  {option.selected && (q.multiSelect ? <Check className="size-2.5" strokeWidth={3} /> : <span className="size-1.5 rounded-full bg-white" />)}
                </span>
                <span className="min-w-0 flex-1">
                  <span className="flex flex-wrap items-center gap-1.5 text-xs font-medium text-fg">
                    {option.label}
                    {option.recommended && (
                      <span className="rounded bg-success-soft px-1.5 py-px text-[10px] font-semibold text-success">Recommended</span>
                    )}
                  </span>
                  {option.description && <span className="mt-0.5 block text-[11px] leading-snug text-muted">{option.description}</span>}
                </span>
              </button>
            ))}
            {q.allowCustom && (
              <div
                className={cn(
                  "rounded-md border px-2.5 py-2",
                  q.otherSelected ? "border-accent bg-accent-soft" : "border-dashed border-line-strong/60",
                )}
              >
                <button
                  type="button"
                  onClick={() => send({ cmd: "item", itemId, action: "other", question: index })}
                  aria-pressed={q.otherSelected}
                  className={cn("w-full text-left text-xs font-medium text-fg-secondary", focusRing)}
                >
                  Other...
                </button>
                {q.otherSelected && (
                  <CustomAnswer
                    initial={q.customText}
                    onChange={(text) => send({ cmd: "item", itemId, action: "customText", question: index, text })}
                  />
                )}
              </div>
            )}
          </div>
        </>
      )}
    </div>
  );
}

function QuestionCard({ item, send }: { item: Item<"question">; send: Send }) {
  const answered = item.answered || item.skipped;
  return (
    <section
      className={cn(
        "animate-fade-in rounded-lg border p-3",
        answered ? "border-line bg-surface/60" : "border-accent-soft-line bg-accent-soft/30 shadow-sm",
      )}
      role={answered ? undefined : "group"}
      aria-label={item.title}
    >
      <div className="mb-2 flex items-center gap-2">
        <CircleQuestionMark aria-hidden className={cn("size-4", answered ? "text-muted" : "text-accent-text")} />
        <span className="flex-1 text-xs font-semibold text-fg">{item.title}</span>
        {item.skipped ? (
          <span className="text-[11px] text-muted">Questions skipped</span>
        ) : item.answered ? (
          <span className="text-[11px] text-success">Answered</span>
        ) : null}
      </div>
      <div className="space-y-3">
        {item.questions.map((q, i) => (
          <QuestionBlock key={i} itemId={item.id} index={i} q={q} answered={answered} send={send} />
        ))}
      </div>
      {!answered && (
        <div className="mt-3 flex justify-end gap-1.5">
          <Button size="sm" variant="ghost" onClick={() => send({ cmd: "item", itemId: item.id, action: "skip" })} title="Skip these questions (the AI is told you skipped them)">
            Skip
          </Button>
          {item.showSubmit && (
            <Button size="sm" variant="primary" onClick={() => send({ cmd: "item", itemId: item.id, action: "submit" })}>
              Submit answers
            </Button>
          )}
        </div>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- approval */

function ApprovalCard({ item, send }: { item: Item<"approval">; send: Send }) {
  const act = (action: "approve" | "reject" | "always" | "toggleDetails") => send({ cmd: "item", itemId: item.id, action });
  const pending = !item.resolved;
  return (
    <section
      className={cn(
        "animate-fade-in rounded-lg border p-2.5",
        !pending ? "border-line bg-surface/60" : item.destructive ? "border-danger-line bg-danger-soft shadow-sm" : "border-warning-line bg-warning-soft shadow-sm",
      )}
      role={pending ? "alertdialog" : undefined}
      aria-label="Approval needed"
    >
      <div className="flex items-start gap-2">
        <ShieldAlert
          aria-hidden
          className={cn("mt-px size-4 shrink-0", !pending ? "text-muted" : item.destructive ? "text-danger" : "text-warning")}
        />
        <div className="min-w-0 flex-1">
          <p className="text-xs font-semibold text-fg">
            {pending ? "Approval needed" : item.toolTitle}
            {pending && (
              <>
                <span className="font-normal text-muted"> · </span>
                {item.toolTitle}
              </>
            )}
          </p>
          <p className="mt-0.5 text-[11px] leading-snug text-fg-secondary">{item.summary}</p>
          {pending && <p className="mt-0.5 text-[11px] text-muted">Nothing runs until you choose.</p>}
          {!pending && (
            <p className={cn("mt-1 flex items-center gap-1 text-[11px] font-medium", item.rejected ? "text-danger" : "text-success")}>
              {item.rejected ? <CircleX aria-hidden className="size-3" /> : <CircleCheck aria-hidden className="size-3" />}
              {item.decisionText}
            </p>
          )}
          {item.argumentsText && (
            <>
              <button
                type="button"
                onClick={() => act("toggleDetails")}
                aria-expanded={item.showDetails}
                className={cn("mt-1 inline-flex items-center gap-0.5 text-[11px] text-accent-text hover:underline", focusRing)}
              >
                <ChevronRight aria-hidden className={cn("size-3 transition-transform", item.showDetails && "rotate-90")} />
                Details
              </button>
              {item.showDetails && (
                <pre className="mt-1 max-h-48 overflow-auto rounded bg-code p-1.5 font-mono text-[10.5px] whitespace-pre-wrap text-fg-secondary panel-scroll">
                  {item.argumentsText}
                </pre>
              )}
            </>
          )}
        </div>
      </div>
      {pending && (
        <div className="mt-2 flex flex-wrap gap-1.5 pl-6">
          <Button size="sm" variant={item.destructive ? "destructive" : "primary"} onClick={() => act("approve")}>
            Approve
          </Button>
          <Button size="sm" onClick={() => act("reject")}>
            Reject
          </Button>
          {item.showAlways && (
            <Button size="sm" variant="ghost" onClick={() => act("always")} title="Run this without asking until New chat">
              Always allow
            </Button>
          )}
        </div>
      )}
    </section>
  );
}

/* ---------------------------------------------------------------- error / footer / switch */

function ErrorCard({ item, send }: { item: Item<"error">; send: Send }) {
  return (
    <section role="alert" className="animate-fade-in rounded-lg border border-danger-line bg-danger-soft p-2.5">
      <div className="flex items-start gap-2">
        <CircleAlert aria-hidden className="mt-px size-4 shrink-0 text-danger" />
        <div className="min-w-0 flex-1">
          <p className="text-xs font-semibold text-fg">{item.title}</p>
          <p className="mt-0.5 text-[11px] leading-snug break-words whitespace-pre-wrap text-fg-secondary">{item.message}</p>
          {item.showSignIn && (
            <Button size="sm" variant="primary" className="mt-2" onClick={() => send({ cmd: "item", itemId: item.id, action: "signIn" })}>
              {item.signInText}
            </Button>
          )}
        </div>
      </div>
    </section>
  );
}

function Footer({ item }: { item: Item<"footer"> }) {
  const Icon = item.outcome === "completed" ? CircleCheck : item.outcome === "stopped" ? CircleSlash : CircleX;
  return (
    <p
      className={cn(
        "flex items-center gap-1.5 border-t border-line/60 pt-1.5 text-[10.5px]",
        item.outcome === "failed" ? "text-danger" : "text-muted",
      )}
    >
      <Icon aria-hidden className={cn("size-3 shrink-0", item.outcome === "completed" && "text-success/80")} />
      <span className="truncate" title={item.text}>
        {item.text}
      </span>
    </p>
  );
}

function SwitchNotice({ item }: { item: Item<"switch"> }) {
  return (
    <p role="status" className="flex animate-fade-in items-start gap-2 rounded-md border border-accent-soft-line/50 bg-accent-soft/40 px-2.5 py-1.5 text-[11px] leading-snug text-fg">
      <ArrowLeftRight aria-hidden className="mt-px size-3.5 shrink-0 text-accent-text" />
      <span>
        {item.message}
        {item.detail && <span className="block text-muted">{item.detail}</span>}
      </span>
    </p>
  );
}

/* ---------------------------------------------------------------- review / resume */

function ReviewCard({ item, send }: { item: Item<"review">; send: Send }) {
  return (
    <section
      className={cn(
        "animate-fade-in rounded-lg border p-2.5",
        item.clean ? "border-success/40 bg-success-soft" : "border-line bg-surface shadow-sm",
      )}
      aria-label={item.title}
    >
      <div className="flex items-center gap-2">
        <Eye aria-hidden className={cn("size-3.5 shrink-0", item.clean ? "text-success" : "text-accent-text")} />
        <span className="min-w-0 flex-1 truncate text-xs font-semibold text-fg">{item.title}</span>
        <span className="shrink-0 text-[11px] text-muted">{item.countText}</span>
      </div>
      <p className="mt-1 text-[11px] leading-snug text-fg-secondary">{item.summary}</p>
      {item.findings.length > 0 && (
        <ul className="mt-2 space-y-1">
          {item.findings.map((f, i) => (
            <li key={i} className="flex items-start gap-2 text-[11px] leading-snug text-fg">
              <span
                className={cn(
                  "mt-px shrink-0 rounded px-1.5 py-px text-[10px] font-bold",
                  f.major ? "bg-danger-soft text-danger" : "bg-warning-soft text-warning",
                )}
              >
                {f.major ? "Major" : "Minor"}
              </span>
              <span>{f.text}</span>
            </li>
          ))}
        </ul>
      )}
      {!item.clean && (
        <Button
          size="sm"
          variant="primary"
          className="mt-2"
          disabled={item.fixRequested}
          onClick={() => send({ cmd: "item", itemId: item.id, action: "fix" })}
          title="Ask the drafting AI to correct these findings (queued while this chat is still working)"
        >
          <Wrench aria-hidden className="size-3" />
          {item.fixButtonText}
        </Button>
      )}
    </section>
  );
}

function ResumeCard({ item, send }: { item: Item<"resume">; send: Send }) {
  return (
    <section className={cn("animate-fade-in rounded-lg border p-2.5", item.open ? "border-warning-line bg-warning-soft shadow-sm" : "border-line bg-surface/60")}>
      <div className="flex items-start gap-2">
        <RotateCcw aria-hidden className={cn("mt-px size-4 shrink-0", item.open ? "text-warning" : "text-muted")} />
        <div className="min-w-0 flex-1">
          <p className="text-xs font-semibold text-fg">{item.title}</p>
          {item.subtitle && <p className="truncate text-[11px] text-muted">{item.subtitle}</p>}
          <p className="mt-1 text-[11px] leading-snug text-fg-secondary">{item.summary}</p>
          {item.progressText && <p className="mt-1 text-[11px] font-medium text-fg">{item.progressText}</p>}
          {item.remainingTasks.length > 0 && (
            <ul className="mt-1 space-y-0.5">
              {item.remainingTasks.map((t, i) => (
                <li key={i} className="flex items-start gap-1.5 text-[11px] text-fg-secondary">
                  <span aria-hidden className="mt-[5px] size-1 shrink-0 rounded-full bg-muted" />
                  {t}
                </li>
              ))}
            </ul>
          )}
          {item.outcome && <p className="mt-1.5 text-[11px] text-muted">{item.outcome}</p>}
          {item.open && (
            <div className="mt-2 flex gap-1.5">
              <Button size="sm" variant="primary" onClick={() => send({ cmd: "item", itemId: item.id, action: "resume" })} title="The AI checks the drawing, then continues with what is left">
                Resume
              </Button>
              <Button size="sm" onClick={() => send({ cmd: "item", itemId: item.id, action: "dismiss" })} title="Forget this unfinished job">
                Dismiss
              </Button>
            </div>
          )}
        </div>
      </div>
    </section>
  );
}

/* ---------------------------------------------------------------- list */

export function HostItemView({ item, send }: { item: HostItem; send: Send }) {
  switch (item.kind) {
    case "user":
      return <UserMessage item={item} />;
    case "assistant":
      return <AssistantMessage text={item.text} streaming={item.streaming} />;
    case "activity":
      return <ActivityGroup item={item} send={send} />;
    case "plan":
      return <PlanCard plan={item.plan} onToggle={() => send({ cmd: "item", itemId: item.id, action: "toggle" })} />;
    case "question":
      return <QuestionCard item={item} send={send} />;
    case "approval":
      return <ApprovalCard item={item} send={send} />;
    case "error":
      return <ErrorCard item={item} send={send} />;
    case "footer":
      return <Footer item={item} />;
    case "switch":
      return <SwitchNotice item={item} />;
    case "review":
      return <ReviewCard item={item} send={send} />;
    case "resume":
      return <ResumeCard item={item} send={send} />;
  }
}
