"use client";

import { LogIn, Maximize2, Minimize2, SlidersHorizontal, SquarePen } from "lucide-react";
import { PRODUCT } from "@/lib/copilot/data";
import type { Drawing, Provider, ProviderId } from "@/lib/copilot/types";
import { Button, cn, IconButton, Segmented, Select, Spark, StatusDot } from "./ui";

export type StatusTone = "success" | "danger" | "warning" | "muted";

export interface ProviderTabView {
  id: string;
  name: string;
  tone: StatusTone;
  pulse?: boolean;
  title: string;
}

/** Header as plain props (shared by the mock and the hosted panel). */
export function PanelHeaderView({
  product,
  drawingName,
  drawingClosed,
  providers,
  providerId,
  onProvider,
  status,
  models,
  model,
  onModel,
  signIn,
  focus,
  onNewChat,
  onSettings,
}: {
  product: string;
  drawingName: string;
  drawingClosed: boolean;
  providers: ProviderTabView[];
  providerId: string;
  onProvider: (id: string) => void;
  status: { tone: StatusTone; pulse?: boolean; text: string; title?: string };
  /** Null hides the model picker. */
  models: { value: string; label: string }[] | null;
  model: string;
  onModel: (value: string) => void;
  /** Shows "Sign in" instead of the model picker. */
  signIn?: { onClick: () => void } | null;
  focus?: { active: boolean; title: string; onToggle: () => void } | null;
  onNewChat: () => void;
  onSettings: () => void;
}) {
  return (
    <header className="space-y-2.5 border-b border-line bg-header px-3 pt-3 pb-2.5">
      <div className="flex items-center gap-2.5">
        <div className="flex size-8 shrink-0 items-center justify-center rounded-lg bg-accent text-white shadow-sm">
          <Spark className="size-4.5" />
        </div>
        <div className="min-w-0 flex-1">
          <h1 className="text-sm leading-tight font-semibold text-fg">AI Copilot</h1>
          <p className={cn("truncate text-[11px] leading-tight", drawingClosed ? "text-danger" : "text-muted")}>
            {product} · {drawingName}
            {drawingClosed && " (closed)"}
          </p>
        </div>
        {focus && (
          <IconButton label={focus.title} onClick={focus.onToggle} active={focus.active}>
            {focus.active ? <Minimize2 className="size-4" /> : <Maximize2 className="size-4" />}
          </IconButton>
        )}
        <IconButton label="Start this tab over (new conversation)" onClick={onNewChat}>
          <SquarePen className="size-4" />
        </IconButton>
        <IconButton label="Settings" onClick={onSettings}>
          <SlidersHorizontal className="size-4" />
        </IconButton>
      </div>

      <Segmented
        label="AI provider"
        value={providerId}
        onChange={onProvider}
        options={providers.map((p) => ({
          value: p.id,
          title: p.title,
          label: (
            <>
              <StatusDot tone={p.tone} pulse={p.pulse} />
              <span className="truncate">{p.name}</span>
            </>
          ),
        }))}
      />

      <div className="flex items-center gap-2">
        <p className="flex min-w-0 flex-1 items-center gap-1.5 text-[11px] text-muted">
          <StatusDot tone={status.tone} pulse={status.pulse} />
          <span className="truncate" title={status.title}>
            {status.text}
          </span>
        </p>
        {signIn ? (
          <Button size="sm" variant="primary" onClick={signIn.onClick} title="Opens the official sign-in in a terminal window">
            <LogIn aria-hidden className="size-3" />
            Sign in
          </Button>
        ) : (
          models &&
          models.length > 1 && (
            <Select label="Model" className="w-[104px] shrink-0" value={model} onChange={onModel} options={models} />
          )
        )}
      </div>
    </header>
  );
}

const DEFAULT_KEY = "__default__";

function providerTone(provider: Provider): StatusTone {
  switch (provider.state) {
    case "signed-in":
      return "success";
    case "checking":
      return "muted";
    case "signed-out":
      return "warning";
    default:
      return "danger";
  }
}

/** Mock adapter. */
export function PanelHeader({
  drawing,
  providers,
  providerId,
  model,
  onProvider,
  onModel,
  onNewChat,
  onSettings,
  onSignIn,
  busy,
}: {
  drawing: Drawing;
  providers: Provider[];
  providerId: ProviderId;
  model: string | null;
  onProvider: (id: ProviderId) => void;
  onModel: (model: string | null) => void;
  onNewChat: () => void;
  onSettings: () => void;
  onSignIn: (id: ProviderId) => void;
  busy: boolean;
}) {
  const provider = providers.find((p) => p.id === providerId) ?? providers[0];
  const signedIn = provider.state === "signed-in";
  return (
    <PanelHeaderView
      product={PRODUCT}
      drawingName={drawing.name}
      drawingClosed={drawing.isClosed}
      providers={providers.map((p) => ({
        id: p.id,
        name: p.displayName,
        tone: providerTone(p),
        title: `${p.displayName} via ${p.cli}: ${p.state === "signed-in" ? "signed in" : p.state.replace("-", " ")}`,
      }))}
      providerId={providerId}
      onProvider={(id) => onProvider(id as ProviderId)}
      status={{
        tone: providerTone(provider),
        pulse: busy,
        text: signedIn ? `Signed in · ${provider.account} · ${provider.plan}` : `Not signed in to ${provider.displayName}`,
        title: `${provider.displayName} via the official ${provider.cli} command-line app`,
      }}
      models={signedIn ? provider.models.map((m) => ({ value: m.id ?? DEFAULT_KEY, label: m.label })) : null}
      model={model ?? DEFAULT_KEY}
      onModel={(v) => onModel(v === DEFAULT_KEY ? null : v)}
      signIn={signedIn ? null : { onClick: () => onSignIn(provider.id) }}
      onNewChat={onNewChat}
      onSettings={onSettings}
    />
  );
}
