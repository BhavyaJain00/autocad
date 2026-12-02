import { PROTOCOL_VERSION, type HostCommand, type HostMessage, type HostSnapshot } from "./protocol";

/**
 * Link to the AutoCAD host when the page runs inside WebView2 (`window.chrome.webview`).
 * Holds the latest {@link HostSnapshot} for useSyncExternalStore and forwards toasts / focus requests.
 */

interface WebViewMessageEvent {
  data: unknown;
}

/** The part of WebView2's `window.chrome.webview` the panel uses. */
interface WebView {
  postMessage(message: unknown): void;
  postMessageWithAdditionalObjects?(message: unknown, additionalObjects: ArrayLike<unknown>): void;
  addEventListener(type: "message", listener: (event: WebViewMessageEvent) => void): void;
  removeEventListener(type: "message", listener: (event: WebViewMessageEvent) => void): void;
}

function webView(): WebView | null {
  if (typeof window === "undefined") return null;
  const chrome = (window as unknown as { chrome?: { webview?: WebView } }).chrome;
  return chrome?.webview ?? null;
}

/** True inside AutoCAD's palette (WebView2). */
export function isHosted(): boolean {
  return webView() !== null;
}

type Listener = () => void;

export interface HostEvents {
  onToast?: (text: string, isError: boolean) => void;
  onFocusComposer?: () => void;
}

class HostBridge {
  private snapshot: HostSnapshot | null = null;
  private readonly listeners = new Set<Listener>();
  private events: HostEvents = {};
  private started = false;

  private readonly onMessage = (event: WebViewMessageEvent) => {
    let message: unknown = event.data;
    if (typeof message === "string") {
      try {
        message = JSON.parse(message);
      } catch {
        return;
      }
    }
    if (!message || typeof message !== "object") return;
    const m = message as HostMessage;
    switch (m.type) {
      case "snapshot":
        if (m.snapshot?.v !== PROTOCOL_VERSION) {
          console.warn(`AI Copilot: snapshot version ${m.snapshot?.v} (page expects ${PROTOCOL_VERSION})`);
        }
        this.snapshot = m.snapshot;
        this.listeners.forEach((l) => l());
        break;
      case "toast":
        this.events.onToast?.(m.text, m.isError);
        break;
      case "focusComposer":
        this.events.onFocusComposer?.();
        break;
    }
  };

  /** Starts listening and tells the host the page is ready (once). */
  start() {
    const view = webView();
    if (!view || this.started) return;
    this.started = true;
    view.addEventListener("message", this.onMessage);
    this.send({ cmd: "ready", v: PROTOCOL_VERSION });
  }

  setEvents(events: HostEvents) {
    this.events = events;
  }

  subscribe = (listener: Listener) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  getSnapshot = () => this.snapshot;

  send(command: HostCommand) {
    webView()?.postMessage(command);
  }

  /** Dropped files: WebView2 hands the host their paths (CoreWebView2File). */
  sendFiles(files: File[]): boolean {
    const view = webView();
    if (!view?.postMessageWithAdditionalObjects || files.length === 0) return false;
    view.postMessageWithAdditionalObjects({ cmd: "attach.files" } satisfies HostCommand, files);
    return true;
  }
}

export const host = new HostBridge();
