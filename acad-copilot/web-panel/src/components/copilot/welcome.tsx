"use client";

import { Pencil } from "lucide-react";
import { EXAMPLE_PROMPTS } from "@/lib/copilot/data";
import { SectionTitle, Spark } from "./ui";

export function Welcome({
  providerName,
  onPrompt,
  prompts = EXAMPLE_PROMPTS,
}: {
  providerName: string;
  onPrompt: (text: string) => void;
  prompts?: string[];
}) {
  return (
    <div className="animate-fade-in px-1 pt-1 pb-3">
      <div className="flex size-10 items-center justify-center rounded-[10px] bg-accent-soft">
        <Pencil aria-hidden className="size-5 text-accent-text" />
      </div>
      <h2 className="mt-3 mb-1 text-[15px] font-semibold text-fg">What should I draw?</h2>
      <p className="text-xs leading-relaxed text-fg-secondary">
        Describe it in plain words. {providerName} drafts it in your open drawing with AutoCAD&apos;s own commands, step by
        step, while you watch. Ctrl+Z undoes any step.
      </p>
      <SectionTitle className="mt-4 mb-1.5">Try</SectionTitle>
      <ul className="space-y-1.5">
        {prompts.map((prompt) => (
          <li key={prompt}>
            <button
              type="button"
              onClick={() => onPrompt(prompt)}
              className="flex w-full items-start gap-2 rounded-md border border-line bg-surface px-2.5 py-2 text-left text-xs leading-snug text-fg transition-colors hover:border-accent-soft-line hover:bg-hover focus-visible:ring-2 focus-visible:ring-focus focus-visible:outline-none"
            >
              <Spark className="mt-0.5 size-3 shrink-0 text-accent-text" />
              <span>{prompt}</span>
            </button>
          </li>
        ))}
      </ul>
    </div>
  );
}
