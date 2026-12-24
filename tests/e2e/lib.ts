// Helpers for tests that drive a real control plane and a real Docker daemon.
import { readFileSync } from "node:fs";
import { join } from "node:path";

export const URL_ = process.env.ADJ_URL ?? "http://127.0.0.1:7700";
export const EDGE = process.env.ADJ_EDGE ?? "http://127.0.0.1:8080";
export const DATA = process.env.ADJ_DATA ?? "/var/lib/adjutant";
export const root = process.env.ADJ_TOKEN ?? readFileSync(join(DATA, "local-token"), "utf8").trim();

// The panel signs its own certificate; tests against one name the file it must match.
const tls = process.env.ADJ_CA ? { tls: { ca: readFileSync(process.env.ADJ_CA, "utf8"), checkServerIdentity: () => undefined } } : {};

export class Failed extends Error { constructor(public status: number, message: string) { super(message); } }
export type Result = { text: string; data: any; status: number };

export async function call(action: string, args: object = {}, opts: { token?: string; query?: string } = {}): Promise<Result> {
  const r = await fetch(`${URL_}/api/${action}${opts.query ? "?" + opts.query : ""}`, { method: "POST", headers: { "content-type": "application/json", authorization: `Bearer ${opts.token ?? root}` }, body: JSON.stringify(args), ...tls } as any);
  const j = (await r.json()) as any;
  if (!r.ok) throw new Failed(r.status, j.error);
  return { ...j, status: r.status };
}

export const edge = (host: string, path = "/", init: RequestInit = {}) => fetch(EDGE + path, { redirect: "manual", ...init, headers: { ...(init.headers as any), host } });

export async function until<T>(what: string, check: () => Promise<T | false | undefined | null>, seconds = 30): Promise<T> {
  const end = Date.now() + seconds * 1000;
  let last: unknown;
  while (Date.now() < end) {
    try { const v = await check(); if (v) return v; } catch (e) { last = e; }
    await Bun.sleep(150);
  }
  throw new Error(`timed out waiting for ${what}${last ? `: ${last}` : ""}`);
}

/** Packs {path: content} as an upload and returns its id. */
export async function upload(files: Record<string, string>): Promise<string> {
  const dir = `${process.env.TMPDIR ?? "/tmp"}/adj-e2e-${crypto.randomUUID()}`;
  for (const [p, c] of Object.entries(files)) await Bun.write(join(dir, p), c);
  const tar = Bun.spawnSync(["tar", "-czf", "-", "-C", dir, "."]);
  const r = await fetch(`${URL_}/api/upload`, { method: "PUT", headers: { authorization: `Bearer ${root}` }, body: tar.stdout, ...tls } as any);
  Bun.spawnSync(["rm", "-rf", dir]);
  return ((await r.json()) as any).upload;
}

export const sh = (...cmd: string[]) => { const r = Bun.spawnSync(cmd); return { code: r.exitCode, out: r.stdout.toString().trim(), err: r.stderr.toString().trim() }; };

/** A server with every behaviour the tests need, in one file and no dependencies. */
export const app = (version: string, extra = "") => ({
  "package.json": JSON.stringify({ name: "app", version: "1.0.0", scripts: { start: "node server.js" } }),
  "server.js": `
const http = require("http");
let hog = [];
${extra}
http.createServer((q, s) => {
  const u = new URL(q.url, "http://x");
  if (u.pathname === "/crash") { console.error("Error: crashed on purpose"); process.exit(3); }
  if (u.pathname === "/hog") { const t = setInterval(() => hog.push(Buffer.alloc(8e6, 1)), 20); return s.end("eating"); }
  if (u.pathname === "/slow") return setTimeout(() => s.end("slow ${version}"), 1500);
  if (u.pathname === "/500") { s.statusCode = 500; return s.end("no"); }
  if (u.pathname === "/env") return s.end(process.env[u.searchParams.get("k")] ?? "");
  if (u.pathname === "/headers") return s.end(JSON.stringify(q.headers));
  if (u.pathname === "/echo") { let n = 0; q.on("data", d => n += d.length); return q.on("end", () => s.end(String(n))); }
  console.log("GET " + u.pathname);
  s.end("${version}");
}).listen(process.env.PORT);
process.on("SIGTERM", () => setTimeout(() => process.exit(0), 200));
`,
});
