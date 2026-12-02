"use client";

import { memo } from "react";
import ReactMarkdown, { type Components } from "react-markdown";
import remarkGfm from "remark-gfm";
import { host, isHosted } from "@/lib/host/host-bridge";

const components: Components = {
  p: ({ children }) => <p className="my-1.5 first:mt-0 last:mb-0">{children}</p>,
  strong: ({ children }) => <strong className="font-semibold text-fg">{children}</strong>,
  em: ({ children }) => <em className="text-fg-secondary">{children}</em>,
  h1: ({ children }) => <h3 className="mt-3 mb-1 text-[13px] font-semibold text-fg first:mt-0">{children}</h3>,
  h2: ({ children }) => <h3 className="mt-3 mb-1 text-[13px] font-semibold text-fg first:mt-0">{children}</h3>,
  h3: ({ children }) => <h4 className="mt-2.5 mb-1 text-xs font-semibold text-fg first:mt-0">{children}</h4>,
  ul: ({ children }) => <ul className="my-1.5 list-disc space-y-0.5 pl-4 marker:text-muted">{children}</ul>,
  ol: ({ children }) => <ol className="my-1.5 list-decimal space-y-0.5 pl-4 marker:text-muted">{children}</ol>,
  code: ({ children }) => <code className="rounded bg-code px-1 py-px font-mono text-[11px] text-accent-text">{children}</code>,
  pre: ({ children }) => (
    <pre className="my-2 overflow-x-auto rounded-md bg-code p-2 font-mono text-[11px] panel-scroll [&_code]:bg-transparent [&_code]:p-0 [&_code]:text-fg-secondary">
      {children}
    </pre>
  ),
  blockquote: ({ children }) => (
    <blockquote className="my-2 border-l-2 border-accent-soft-line bg-accent-soft/40 py-1 pr-2 pl-2.5 text-fg-secondary">
      {children}
    </blockquote>
  ),
  hr: () => <hr className="my-3 border-line" />,
  table: ({ children }) => (
    <div className="my-2 overflow-x-auto rounded-md border border-line panel-scroll">
      <table className="w-full border-collapse text-[11px]">{children}</table>
    </div>
  ),
  th: ({ children }) => (
    <th className="border-b border-line bg-surface-alt px-2 py-1 text-left font-semibold text-fg-secondary">{children}</th>
  ),
  td: ({ children }) => <td className="border-b border-line/60 px-2 py-1 tabular-nums">{children}</td>,
  a: ({ children, href }) => (
    <a
      href={href}
      target="_blank"
      rel="noreferrer"
      className="text-accent-text underline underline-offset-2"
      onClick={(e) => {
        // Inside AutoCAD the host opens links in the default browser (no stray WebView2 windows).
        if (href && isHosted()) {
          e.preventDefault();
          host.send({ cmd: "openUrl", url: href });
        }
      }}
    >
      {children}
    </a>
  ),
};

/** Markdown answer of the AI, with a typing caret while it streams. Re-renders only when the text changes. */
export const Markdown = memo(function Markdown({ text, streaming }: { text: string; streaming?: boolean }) {
  return (
    <div
      className={cn(
        "animate-fade-in text-xs leading-relaxed break-words text-fg",
        // Typing caret at the end of the last paragraph / list item while the answer streams.
        streaming &&
          "[&>:last-child]:after:ml-0.5 [&>:last-child]:after:inline-block [&>:last-child]:after:h-3 [&>:last-child]:after:w-1.5 [&>:last-child]:after:animate-pulse-dot [&>:last-child]:after:bg-accent-text [&>:last-child]:after:align-[-2px] [&>:last-child]:after:content-['']",
      )}
      aria-busy={streaming}
    >
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={components}>
        {text}
      </ReactMarkdown>
    </div>
  );
});

function cn(...parts: Array<string | false | undefined>) {
  return parts.filter(Boolean).join(" ");
}
