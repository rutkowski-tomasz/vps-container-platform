import type { Service } from "./types";
import { createSignal } from "solid-js";

// One clock for every "3 min ago" on the page, stopped while nobody looks.
const [now, setNow] = createSignal(Date.now());
setInterval(() => { if (!document.hidden) setNow(Date.now()); }, 15_000);
document.addEventListener("visibilitychange", () => { if (!document.hidden) setNow(Date.now()); });

export const ago = (at?: string) => {
  if (!at) return "never";
  const s = Math.max(0, (Math.max(now(), Date.now()) - Date.parse(at)) / 1000);
  return s < 45 ? "just now" : s < 5400 ? `${Math.max(1, Math.round(s / 60))} min ago` : s < 129600 ? `${Math.round(s / 3600)} h ago` : `${Math.round(s / 86400)} days ago`;
};
export const took = (a: string, b?: string) => { const s = ((b ? Date.parse(b) : Date.now()) - Date.parse(a)) / 1000; return s < 90 ? `${Math.round(s)} s` : `${Math.floor(s / 60)} min ${Math.round(s % 60)} s`; };
export const mb = (v: number) => (v >= 1024 ? `${+(v / 1024).toFixed(v >= 10240 ? 0 : 1)} GB` : `${Math.round(v)} MB`);
export const bytes = (b: number) => (b >= 1 << 30 ? `${(b / (1 << 30)).toFixed(1)} GB` : b >= 1 << 20 ? `${(b / (1 << 20)).toFixed(1)} MB` : `${Math.max(1, Math.round(b / 1024))} KB`);
export const cores = (milli: number) => (milli >= 1000 ? `${(milli / 1000).toFixed(1)} cores` : `${milli < 1 ? 0 : (milli / 10).toFixed(milli < 100 ? 1 : 0)}% of a core`);
export const money = (v: number, currency = "EUR") => new Intl.NumberFormat("en-IE", { style: "currency", currency }).format(v);
export const rate = (v: number) => (v >= 10 ? Math.round(v).toLocaleString("en") : +v.toFixed(v >= 1 ? 1 : 2));
export const plural = (k: number, one: string, many = one + "s") => `${k} ${k === 1 ? one : many}`;
export const host = (url?: string) => (url ? url.replace(/^https?:\/\//, "").replace(/\/$/, "") : "");
export const stateWord: Record<string, string> = { pending: "waiting", starting: "starting", running: "running", asleep: "asleep", degraded: "struggling", failed: "down", stopped: "stopped" };
/** Whether it has something that must travel with it. */
export const keepsData = (s: Service) => s.volumes.length > 0 || s.kind === "database" || !!s.source.keeps?.length;
