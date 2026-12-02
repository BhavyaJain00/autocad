import type { Metadata, Viewport } from "next";
import "./globals.css";

export const metadata: Metadata = {
  title: "AI Copilot for AutoCAD",
  description: "AI chat panel that drafts in AutoCAD with AutoCAD's own commands, using your own Claude, ChatGPT or Gemini account.",
};

export const viewport: Viewport = {
  colorScheme: "dark light",
  themeColor: "#3b4453",
};

export default function RootLayout({ children }: LayoutProps<"/">) {
  return (
    // The theme is applied on the client (settings); dark matches AutoCAD's default.
    <html lang="en" data-theme="dark" suppressHydrationWarning className="h-full">
      <body className="h-full overflow-hidden">{children}</body>
    </html>
  );
}
