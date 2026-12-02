"use client";

import { GraduationCap, Pause, Play, Trash2 } from "lucide-react";
import { LEARNING_BANNER, LEARNING_TOOLTIP } from "@/lib/copilot/data";
import type { PanelState } from "@/lib/copilot/store";
import type { LearningState } from "@/lib/copilot/types";
import { Button, cn, Spinner } from "./ui";

export type LearningBarState = "off" | "recording" | "paused" | "saving" | "confirm-discard";

/** "Learn from me" bar as plain props (shared by the mock and the hosted panel). */
export function LearningBarView({
  state,
  headline,
  counters,
  discardQuestion,
  startToolTip = LEARNING_TOOLTIP,
  onStart,
  onPause,
  onResume,
  onStopAndLearn,
  onDiscard,
  onConfirmDiscard,
  onCancelDiscard,
}: {
  state: LearningBarState;
  /** "Learning from you" / "Paused". */
  headline: string;
  /** "0:42 · 12 actions". */
  counters: string;
  discardQuestion: string;
  startToolTip?: string;
  onStart: () => void;
  onPause: () => void;
  onResume: () => void;
  onStopAndLearn: () => void;
  onDiscard: () => void;
  onConfirmDiscard: () => void;
  onCancelDiscard: () => void;
}) {
  if (state === "off") {
    return (
      <div className="flex items-center gap-2 border-b border-line bg-header px-3 py-1.5">
        <GraduationCap aria-hidden className="size-3.5 shrink-0 text-muted" />
        <p className="min-w-0 flex-1 truncate text-[11px] text-fg-secondary" title={startToolTip}>
          {LEARNING_BANNER}
        </p>
        <Button size="sm" onClick={onStart} title={startToolTip}>
          <span aria-hidden className="size-2 rounded-full bg-recording" />
          Start learning
        </Button>
      </div>
    );
  }

  if (state === "saving") {
    return (
      <div className="flex items-center gap-2 border-b border-line bg-accent-soft px-3 py-2 text-[11px] text-fg" role="status">
        <Spinner className="size-3.5 text-accent-text" />
        Saving your recording and learning your style...
      </div>
    );
  }

  if (state === "confirm-discard") {
    return (
      <div className="flex items-center gap-2 border-b border-danger-line bg-danger-soft px-3 py-1.5" role="alertdialog" aria-label="Discard recording">
        <p className="min-w-0 flex-1 text-[11px] leading-snug text-fg">{discardQuestion}</p>
        <Button size="sm" variant="danger" onClick={onConfirmDiscard}>
          Discard
        </Button>
        <Button size="sm" onClick={onCancelDiscard}>
          Keep
        </Button>
      </div>
    );
  }

  const recording = state === "recording";
  return (
    <div
      className={cn(
        "flex flex-wrap items-center gap-x-2 gap-y-1.5 border-b px-3 py-1.5",
        recording ? "border-recording/40 bg-recording-soft" : "border-line bg-surface-alt",
      )}
      role="status"
      aria-live="polite"
    >
      <span className="flex min-w-[170px] flex-1 items-center gap-2 text-[11px]" title={`${headline} · ${counters}`}>
        <span aria-hidden className={cn("size-2 shrink-0 rounded-full bg-recording", recording && "animate-pulse-dot")} />
        <span className={cn("shrink-0 font-semibold whitespace-nowrap", recording ? "text-recording-text" : "text-fg-secondary")}>
          {headline}
        </span>
        <span className="truncate text-muted tabular-nums">{counters}</span>
      </span>
      <span className="flex items-center gap-1">
        {recording ? (
          <Button size="sm" variant="ghost" onClick={onPause} title="Stop capturing for a while; nothing recorded is lost">
            <Pause aria-hidden className="size-3" />
            Pause
          </Button>
        ) : (
          <Button size="sm" variant="ghost" onClick={onResume} title="Capture your work again">
            <Play aria-hidden className="size-3" />
            Resume
          </Button>
        )}
        <Button
          size="sm"
          variant="primary"
          onClick={onStopAndLearn}
          title="Stop, save the recording on this PC and let the AI learn your way of drawing from it"
        >
          Stop &amp; learn
        </Button>
        <Button
          size="sm"
          variant="ghost"
          onClick={onDiscard}
          title="Throw this recording away (nothing is saved or learned)"
          aria-label="Discard recording"
        >
          <Trash2 aria-hidden className="size-3" />
        </Button>
      </span>
    </div>
  );
}

function clock(seconds: number) {
  const m = Math.floor(seconds / 60);
  const s = seconds % 60;
  return `${m}:${s.toString().padStart(2, "0")}`;
}

/** Mock adapter: the browser preview's simulated recorder. */
export function LearningBar({
  learning,
  onSetState,
  onStopAndLearn,
}: {
  learning: PanelState["learning"];
  onSetState: (state: LearningState) => void;
  onStopAndLearn: () => void;
}) {
  const { state, elapsedSeconds, commands, objects } = learning;
  const actions = `${commands} command${commands === 1 ? "" : "s"}`;
  return (
    <LearningBarView
      state={state}
      headline={state === "paused" ? "Paused" : "Learning from you"}
      counters={`${clock(elapsedSeconds)} · ${actions}`}
      discardQuestion={`Discard this recording (${actions} · ${objects} object${objects === 1 ? "" : "s"})? It is deleted and nothing is learned.`}
      onStart={() => onSetState("recording")}
      onPause={() => onSetState("paused")}
      onResume={() => onSetState("recording")}
      onStopAndLearn={onStopAndLearn}
      onDiscard={() => onSetState("confirm-discard")}
      onConfirmDiscard={() => onSetState("off")}
      onCancelDiscard={() => onSetState("recording")}
    />
  );
}
