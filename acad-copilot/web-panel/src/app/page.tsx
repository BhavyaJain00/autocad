import { PanelRoot } from "@/components/panel-root";

/**
 * One page. Inside AutoCAD's palette (WebView2) it is the real panel driven by the plug-in; in a browser it is the
 * preview with a mock AI.
 */
export default function Home() {
  return <PanelRoot />;
}
