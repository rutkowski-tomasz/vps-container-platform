import { readdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { extname, join } from "node:path";
import { brotliCompressSync, constants } from "node:zlib";
import { defineConfig, type Plugin } from "vite";
import solid from "vite-plugin-solid";

/** The binary embeds only the compressed form of text files, so serving the interface costs it no CPU. */
const brotli = (): Plugin => ({
  name: "brotli", apply: "build",
  closeBundle() {
    const walk = (d: string): string[] => readdirSync(d).flatMap((f) => { const p = join(d, f); return statSync(p).isDirectory() ? walk(p) : [p]; });
    for (const f of walk("dist")) {
      if (![".html", ".js", ".css", ".svg", ".webmanifest"].includes(extname(f))) continue;
      const raw = readFileSync(f);
      writeFileSync(f + ".br", brotliCompressSync(raw, { params: { [constants.BROTLI_PARAM_QUALITY]: 11, [constants.BROTLI_PARAM_SIZE_HINT]: raw.length } }));
      rmSync(f);
    }
  },
});

/** The demo is one file: everything inlined, talking to a simulated fleet instead of a server. */
const single = (): Plugin => ({
  name: "single-file", apply: "build", enforce: "post",
  transformIndexHtml: (html) => html.replace(/\n *<link rel="(icon|manifest)"[^>]*>/g, "").replace("<title>Adjutant</title>", `<title>Adjutant, simulated fleet</title>
    <meta name="claude:search" content="Interactive demo of Adjutant, a control room for a fleet of small servers. A radial dial shows each server as a ring and each service as an arc; you can click services, drag them between servers, release, read logs, check costs, answer an agent's request and type commands in plain words. All data is simulated. Similar to a self-hosted Heroku, Dokploy or Coolify dashboard." />`),
  generateBundle: { order: "post", handler(_, bundle) {
    const html = Object.values(bundle).find((f) => f.fileName.endsWith(".html"));
    if (!html || html.type !== "asset") return;
    let page = String(html.source);
    for (const f of Object.values(bundle)) {
      if (f.type === "chunk") page = page.replace(new RegExp(`<script[^>]*src="[^"]*${f.fileName}"[^>]*></script>`), "").replace("</body>", () => `<script type="module">${f.code.replaceAll("</script", "<\\/script")}</script></body>`);
      else if (f.fileName.endsWith(".css")) page = page.replace(new RegExp(`<link[^>]*href="[^"]*${f.fileName}"[^>]*>`), () => `<style>${f.source}</style>`);
      else continue;
      delete bundle[f.fileName];
    }
    html.source = page;
  } },
});

export default defineConfig(({ mode }) => {
  const demo = mode === "demo";
  return {
    plugins: [solid(), demo ? single() : brotli()],
    base: demo ? "./" : "/",
    define: { __DEMO__: JSON.stringify(demo || process.env.DEMO === "1") },
    server: { proxy: { "/api": { target: process.env.ADJ_URL ?? "http://127.0.0.1:7700", ws: true } } },
    build: { target: "es2023", outDir: demo ? "dist-demo" : "dist", assetsInlineLimit: demo ? 1e8 : 0, cssCodeSplit: !demo, modulePreload: demo ? false : { polyfill: false }, reportCompressedSize: false, rollupOptions: demo ? { output: { inlineDynamicImports: true } } : {} },
  };
});
