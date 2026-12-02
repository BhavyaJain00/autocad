"use client";

import { ChevronDown, Check, LoaderCircle } from "lucide-react";
import {
  useEffect,
  useId,
  useRef,
  useState,
  type ComponentProps,
  type KeyboardEvent,
  type ReactNode,
} from "react";

/** Joins class names, skipping falsy ones. */
export function cn(...parts: Array<string | false | null | undefined>) {
  return parts.filter(Boolean).join(" ");
}

const focusRing = "outline-none focus-visible:ring-2 focus-visible:ring-focus focus-visible:ring-offset-0";

export function IconButton({
  label,
  className,
  children,
  active,
  ...rest
}: ComponentProps<"button"> & { label: string; active?: boolean }) {
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      aria-pressed={active}
      className={cn(
        "inline-flex size-7 shrink-0 items-center justify-center rounded-md text-muted transition-colors",
        "hover:bg-hover hover:text-fg active:bg-pressed disabled:pointer-events-none disabled:opacity-40",
        active && "bg-accent-soft text-accent-text hover:bg-accent-soft",
        focusRing,
        className,
      )}
      {...rest}
    >
      {children}
    </button>
  );
}

type ButtonVariant = "primary" | "secondary" | "ghost" | "danger" | "destructive";

export function Button({
  variant = "secondary",
  size = "md",
  className,
  children,
  ...rest
}: ComponentProps<"button"> & { variant?: ButtonVariant; size?: "sm" | "md" }) {
  return (
    <button
      type="button"
      className={cn(
        "inline-flex shrink-0 items-center justify-center gap-1.5 rounded-md font-semibold transition-colors",
        "disabled:pointer-events-none disabled:opacity-45",
        size === "sm" ? "h-6 px-2.5 text-[11px]" : "h-7 px-3 text-xs",
        variant === "primary" && "bg-accent text-accent-fg hover:bg-accent-hover",
        variant === "secondary" && "border border-line-strong/60 bg-surface text-fg hover:bg-hover active:bg-pressed",
        variant === "ghost" && "text-fg-secondary hover:bg-hover hover:text-fg",
        variant === "danger" && "border border-danger-line bg-danger-soft text-danger hover:brightness-110",
        variant === "destructive" && "bg-recording text-recording-fg hover:brightness-110",
        focusRing,
        className,
      )}
      {...rest}
    >
      {children}
    </button>
  );
}

export function Spinner({ className }: { className?: string }) {
  return <LoaderCircle aria-hidden className={cn("animate-spin", className)} />;
}

export function StatusDot({ tone, pulse }: { tone: "success" | "danger" | "warning" | "muted"; pulse?: boolean }) {
  return (
    <span
      aria-hidden
      className={cn(
        "inline-block size-2 shrink-0 rounded-full",
        tone === "success" && "bg-success",
        tone === "danger" && "bg-danger",
        tone === "warning" && "bg-warning",
        tone === "muted" && "bg-muted",
        pulse && "animate-pulse-dot",
      )}
    />
  );
}

/** iOS-style switch used in settings (role="switch"). */
export function Toggle({
  checked,
  onChange,
  label,
  description,
}: {
  checked: boolean;
  onChange: (value: boolean) => void;
  label: string;
  description?: string;
}) {
  const id = useId();
  return (
    <div className="flex items-start gap-3 py-2">
      <div className="min-w-0 flex-1">
        <label htmlFor={id} className="block cursor-pointer text-xs font-semibold text-fg">
          {label}
        </label>
        {description && <p className="mt-0.5 text-[11px] leading-snug text-muted">{description}</p>}
      </div>
      <button
        id={id}
        type="button"
        role="switch"
        aria-checked={checked}
        onClick={() => onChange(!checked)}
        className={cn(
          "relative mt-0.5 h-[18px] w-8 shrink-0 rounded-full transition-colors",
          checked ? "bg-accent" : "bg-segment-track ring-1 ring-line-strong/50",
          focusRing,
        )}
      >
        <span
          className={cn(
            "absolute top-[3px] left-0 size-3 rounded-full bg-white shadow transition-transform",
            checked ? "translate-x-[17px]" : "translate-x-[3px]",
          )}
        />
      </button>
    </div>
  );
}

export interface SegmentOption<T extends string> {
  value: T;
  label: ReactNode;
  title?: string;
}

/** Segmented control (radiogroup) with arrow-key support, like the WPF panel's provider and speed pickers. */
export function Segmented<T extends string>({
  value,
  options,
  onChange,
  label,
  className,
  size = "md",
}: {
  value: T;
  options: SegmentOption<T>[];
  onChange: (value: T) => void;
  label: string;
  className?: string;
  size?: "sm" | "md";
}) {
  const refs = useRef<Array<HTMLButtonElement | null>>([]);
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = options.findIndex((o) => o.value === value);
    const delta = event.key === "ArrowRight" || event.key === "ArrowDown" ? 1 : event.key === "ArrowLeft" || event.key === "ArrowUp" ? -1 : 0;
    if (!delta) return;
    event.preventDefault();
    const next = (index + delta + options.length) % options.length;
    onChange(options[next].value);
    refs.current[next]?.focus();
  };
  return (
    <div
      role="radiogroup"
      aria-label={label}
      onKeyDown={onKeyDown}
      className={cn("flex rounded-md bg-segment-track p-0.5", className)}
    >
      {options.map((option, i) => {
        const selected = option.value === value;
        return (
          <button
            key={option.value}
            ref={(el) => {
              refs.current[i] = el;
            }}
            type="button"
            role="radio"
            aria-checked={selected}
            tabIndex={selected ? 0 : -1}
            title={option.title}
            onClick={() => onChange(option.value)}
            className={cn(
              "flex min-w-0 flex-1 items-center justify-center gap-1.5 rounded-[5px] font-semibold transition-colors",
              size === "sm" ? "h-[22px] px-2 text-[11px]" : "h-7 px-2 text-xs",
              selected ? "bg-segment-selected text-fg shadow-sm" : "text-fg-secondary hover:text-fg",
              focusRing,
            )}
          >
            {option.label}
          </button>
        );
      })}
    </div>
  );
}

/** Small dropdown (listbox) for the model picker and similar choices. */
export function Select<T extends string>({
  value,
  options,
  onChange,
  label,
  className,
}: {
  value: T;
  options: { value: T; label: string }[];
  onChange: (value: T) => void;
  label: string;
  className?: string;
}) {
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  const root = useRef<HTMLDivElement>(null);
  const listId = useId();
  const current = options.find((o) => o.value === value) ?? options[0];

  useEffect(() => {
    if (!open) return;
    const onDown = (e: MouseEvent) => {
      if (!root.current?.contains(e.target as Node)) setOpen(false);
    };
    document.addEventListener("mousedown", onDown);
    return () => document.removeEventListener("mousedown", onDown);
  }, [open]);

  const openList = () => {
    setActive(Math.max(0, options.findIndex((o) => o.value === value)));
    setOpen(true);
  };

  const choose = (index: number) => {
    onChange(options[index].value);
    setOpen(false);
  };

  const onKeyDown = (e: KeyboardEvent) => {
    if (!open) {
      if (e.key === "ArrowDown" || e.key === "Enter" || e.key === " ") {
        e.preventDefault();
        openList();
      }
      return;
    }
    if (e.key === "Escape") {
      e.preventDefault();
      e.stopPropagation();
      setOpen(false);
    } else if (e.key === "ArrowDown") {
      e.preventDefault();
      setActive((a) => Math.min(options.length - 1, a + 1));
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setActive((a) => Math.max(0, a - 1));
    } else if (e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      choose(active);
    }
  };

  return (
    <div ref={root} className={cn("relative", className)} onKeyDown={onKeyDown}>
      <button
        type="button"
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-controls={listId}
        aria-label={`${label}: ${current?.label}`}
        title={label}
        onClick={() => (open ? setOpen(false) : openList())}
        className={cn(
          "flex h-7 w-full items-center justify-between gap-2 rounded-md border border-line-strong/60 bg-input px-2.5 text-xs text-fg",
          "hover:border-line-strong",
          focusRing,
        )}
      >
        <span className="truncate">{current?.label}</span>
        <ChevronDown aria-hidden className={cn("size-3.5 text-muted transition-transform", open && "rotate-180")} />
      </button>
      {open && (
        <ul
          id={listId}
          role="listbox"
          aria-label={label}
          className="absolute right-0 z-30 mt-1 max-h-60 min-w-full animate-fade-in overflow-auto rounded-md border border-line bg-surface p-1 shadow-pop panel-scroll"
        >
          {options.map((option, i) => {
            const selected = option.value === value;
            return (
              <li
                key={option.value}
                role="option"
                aria-selected={selected}
                onMouseEnter={() => setActive(i)}
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => choose(i)}
                className={cn(
                  "flex cursor-pointer items-center justify-between gap-4 whitespace-nowrap rounded px-2 py-1.5 text-xs",
                  i === active ? "bg-hover text-fg" : "text-fg-secondary",
                )}
              >
                {option.label}
                {selected && <Check aria-hidden className="size-3.5 text-accent-text" />}
              </li>
            );
          })}
        </ul>
      )}
    </div>
  );
}

/** The four-point star (✦) the WPF panel uses for the app icon, tabs and suggestions. */
export function Spark({ className, strokeWidth }: { className?: string; strokeWidth?: number }) {
  return (
    <svg viewBox="0 0 24 24" aria-hidden className={className} fill="currentColor" stroke="currentColor" strokeWidth={strokeWidth ?? 0} strokeLinejoin="round">
      <path d="M12 2.5c.5 4.9 4.6 9 9.5 9.5-4.9.5-9 4.6-9.5 9.5-.5-4.9-4.6-9-9.5-9.5 4.9-.5 9-4.6 9.5-9.5Z" />
    </svg>
  );
}

export function SectionTitle({ children, className }: { children: ReactNode; className?: string }) {
  return <h3 className={cn("text-[10px] font-bold tracking-[0.08em] text-muted uppercase", className)}>{children}</h3>;
}
