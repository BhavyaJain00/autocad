# AI Copilot panel (web)

The AI Copilot chat panel for AutoCAD 2027, rebuilt in **Next.js 16 + TypeScript + Tailwind CSS 4**. It has the same
layout, texts and colours as the WPF panel in `src/AcadCopilot.Plugin` (dark and light AutoCAD themes).

**Two modes, one page:**

- **Inside AutoCAD** (WebView2 in the AI Copilot palette, detected by `window.chrome.webview`): the plug-in owns all
  state and posts snapshots; the page renders them and sends commands back. Contract: `src/lib/host/protocol.ts`
  (mirrored in C# by `src/AcadCopilot.Plugin/Web`). Adapter: `src/lib/host/host-bridge.ts`. UI: `src/components/hosted/`.
  `?theme=light|dark` in the URL sets the first theme before the first snapshot arrives.
- **In a browser:** a preview with a built-in **mock** AI (`src/lib/copilot/mock-backend.ts`), docked on the right of a
  model-space grid.

## Run

```powershell
cd acad-copilot\web-panel
npm install
npm run dev        # browser preview: http://localhost:3000
npm run build      # static export for the plug-in: out\ (index.html + _next\)
```

The plug-in serves `out\` from the root of `https://acadcopilot.panel/`. Checks: `npx tsc --noEmit` and
`npm run lint`. Use **npm** only.

## What it does

- Chat tabs per drawing (add, close, switch with arrow keys); "Teach it by drawing" learning bar (record, pause, Stop & learn, discard)
- Header with Claude / ChatGPT / Gemini switch, sign-in state and model picker
- Welcome screen with **Try** prompts; conversation with task progress, **CAD activity** rows (expand to see the typed
  AutoCAD commands, drawing preview), approval cards (Approve / Reject / Always allow), Markdown answers with tables
- Message box: attach images/PDF (button, drag-and-drop, paste), voice input (Ctrl+Space), Point, Web research,
  quick prompts (built-in + your own), Watch / Fast, queue while the AI works, Stop (Esc)
- Settings: theme, approvals, AI behaviour, drawing area, Quick Ask, voice, learning, AI accounts (saved in the browser)

## Code

| Path | What |
|---|---|
| `src/app/page.tsx` | Preview page: panel docked on the right of a model-space grid |
| `src/app/globals.css` | Theme colours (from `PanelThemes.cs`) as Tailwind tokens: `bg-panel`, `text-fg`, `bg-accent` ... |
| `src/components/copilot/` | Panel components; `copilot-panel.tsx` puts them together, `use-copilot.ts` runs turns |
| `src/lib/copilot/types.ts` | Panel types and the `CopilotBackend` interface |
| `src/lib/copilot/store.ts` | Reducer for tabs, conversation, queue, settings, learning |
| `src/lib/copilot/data.ts` | Providers, models, prompts and texts copied from the WPF panel |
| `src/lib/copilot/mock-backend.ts` | Browser stand-in for the AI (replace for real use) |
