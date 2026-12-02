import path from "node:path";
import type { NextConfig } from "next";

/**
 * Static export: `npm run build` writes a self-contained site to `out/` (index.html + _next assets). The AutoCAD
 * plug-in ships it in the bundle and serves it to WebView2 from the root of https://acadcopilot.panel/, so there is
 * no server and no server-only feature (Cache Components / Partial Prefetching are therefore off).
 */
const nextConfig: NextConfig = {
  output: "export",
  turbopack: {
    // This folder is the project root (a lockfile higher up in the user folder must not be picked up).
    root: path.join(__dirname),
    rules: {
      "*.css": {
        loaders: ["@tailwindcss/turbopack"],
        as: "*.css",
      },
    },
  },
};

export default nextConfig;
