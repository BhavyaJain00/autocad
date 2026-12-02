"use client";

import { useSyncExternalStore } from "react";
import { CopilotPanel } from "@/components/copilot/copilot-panel";
import { HostedPanel } from "@/components/hosted/hosted-panel";
import { isHosted } from "@/lib/host/host-bridge";

type Mode = "pending" | "hosted" | "browser";

const subscribe = () => () => {};
const clientMode = (): Mode => (isHosted() ? "hosted" : "browser");
const serverMode = (): Mode => "pending";

/**
 * Inside AutoCAD (WebView2) the panel fills the palette and is driven by the host; in a normal browser it shows the
 * mock preview docked on the right of a model-space grid. Chosen after hydration, so the static HTML is neutral.
 */
export function PanelRoot() {
  const mode = useSyncExternalStore(subscribe, clientMode, serverMode);

  if (mode === "pending") return <div className="h-dvh bg-panel" />;

  if (mode === "hosted") {
    return (
      <main className="h-dvh min-h-[360px]">
        <HostedPanel />
      </main>
    );
  }

  return (
    <main className="flex h-dvh min-h-[560px] justify-end cad-grid">
      <div className="flex h-full w-full flex-col border-l border-line shadow-pop sm:w-[460px]">
        <div className="flex h-6 shrink-0 items-center gap-1.5 bg-caption px-2 select-none" aria-hidden>
          <span className="grid grid-cols-2 gap-[2px]">
            {Array.from({ length: 6 }, (_, i) => (
              <span key={i} className="size-[2px] rounded-full bg-muted" />
            ))}
          </span>
          <span className="text-[11px] font-semibold tracking-wide text-fg-secondary">AI COPILOT</span>
        </div>
        <CopilotPanel className="min-h-0 flex-1" />
      </div>
    </main>
  );
}
