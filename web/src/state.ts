import { batch, createMemo, createRoot, createSignal } from "solid-js";
import { createStore, produce, reconcile } from "solid-js/store";
import { http, Refused, type Link } from "./link";
import type { Activity, Approval, Incident, Message, Node, Release, Reply, Service } from "./types";

type Fleet = {
  ready: boolean; online: boolean; you: string; version: string;
  services: Record<string, Service>; nodes: Record<string, Node>; releases: Record<string, Release>; incidents: Record<string, Incident>; approvals: Record<string, Approval>; activity: Activity[];
};
export const [fleet, set] = createStore<Fleet>({ ready: false, online: true, you: "", version: "", services: {}, nodes: {}, releases: {}, incidents: {}, approvals: {}, activity: [] });

declare const __DEMO__: boolean;
export const demo = __DEMO__;
export let link: Link = http;
export const useLink = (l: Link) => (link = l);

const kinds: Record<string, "services" | "nodes" | "releases" | "incidents" | "approvals"> = { service: "services", node: "nodes", release: "releases", incident: "incidents", approval: "approvals" };
const byId = <T extends { id: string }>(l: T[]) => Object.fromEntries(l.map((x) => [x.id, x]));

let send: (m: object) => void = () => {};
const streams = new Map<string, (m: Message) => void>();
const samplers = new Set<(at: number, v: Record<string, number[]>) => void>();
export const onSample = (f: (at: number, v: Record<string, number[]>) => void) => { samplers.add(f); return () => samplers.delete(f); };
/** Changes to things that are not kept in the store, such as finished backups. */
export const [pulse, setPulse] = createSignal<Message>();

/** A problem that opened while you were here. */
export const [alarm, setAlarm] = createSignal<Incident>();

function receive(m: Message) {
  if (m.t === "hello") batch(() => {
    set({ ready: true, you: m.you, version: m.version });
    set("services", reconcile(byId(m.services as Service[]))); set("nodes", reconcile(byId(m.nodes as Node[]))); set("releases", reconcile(byId(m.releases as Release[])));
    set("incidents", reconcile(byId(m.incidents as Incident[]))); set("approvals", reconcile(byId(m.approvals as Approval[]))); set("activity", reconcile(m.activity));
  });
  else if (m.t === "put") {
    const k = kinds[m.kind];
    if (!k) { setPulse(m); return; }
    if (m.kind === "incident" && m.item && !fleet.incidents[m.id] && !m.item.resolvedAt) setAlarm(m.item);
    if (m.item) set(k as "services", m.id, reconcile(m.item)); else set(k as "services", produce((o: any) => { delete o[m.id]; }));
  }
  else if (m.t === "sample") {
    batch(() => { for (const [k, v] of Object.entries(m.values as Record<string, number[]>)) { if (fleet.services[k]) set("services", k, "load", v); else if (fleet.nodes[k]) set("nodes", k, "load", v); } });
    for (const f of samplers) f(m.at, m.values);
  }
  else if (m.t === "activity") set("activity", (l) => [m.item, ...l].slice(0, 80));
  else if (m.t === "log") streams.get("release:" + m.id)?.(m);
  else if (m.stream) streams.get(m.stream)?.(m);
}

export const start = () => { send = link.connect(receive, (yes) => set("online", yes)); };

/** Opens a log, terminal or build stream; returns [send, close]. */
export function stream(open: { op: string; id?: string; [k: string]: unknown }, on: (m: Message) => void): [(m: object) => void, () => void] {
  const name = open.op === "release" ? "release:" + open.id : Math.random().toString(36).slice(2, 9);
  streams.set(name, on);
  send({ ...open, stream: name });
  return [(m) => send({ ...m, stream: name }), () => { streams.delete(name); send(open.op === "release" ? { op: "release" } : { op: "close", stream: name }); }];
}

// ── Derived ───────────────────────────────────────────────────────────────

export const { services, nodes, incidents, approvals } = createRoot(() => ({
  services: createMemo(() => Object.values(fleet.services).sort((a, b) => a.project.localeCompare(b.project) || a.name.localeCompare(b.name))),
  nodes: createMemo(() => Object.values(fleet.nodes).sort((a, b) => Number(b.local) - Number(a.local) || a.name.localeCompare(b.name))),
  incidents: createMemo(() => { const w = { critical: 0, warning: 1, info: 2 }; return Object.values(fleet.incidents).filter((i) => !i.resolvedAt && !i.acknowledged).sort((a, b) => w[a.severity] - w[b.severity] || b.openedAt.localeCompare(a.openedAt)); }),
  approvals: createMemo(() => Object.values(fleet.approvals).filter((a) => a.status === "pending").sort((a, b) => a.createdAt.localeCompare(b.createdAt))),
}));
export const releasesOf = (id: string) => Object.values(fleet.releases).filter((r) => r.serviceId === id).sort((a, b) => b.number - a.number);
export const moving = (r?: Release) => !!r && ["queued", "building", "shipping", "rolling"].includes(r.status);
export const full = (s: Service) => `${s.project}/${s.name}`;

// ── Places ────────────────────────────────────────────────────────────────

const parse = (h: string) => { h = h.replace(/^#?\/?/, ""); return h.startsWith("setup=") ? ["setup", h.slice(6)] : h.split("/").filter(Boolean).map(decodeURIComponent); };
const [place, setPlace] = createSignal(parse(location.hash));
export { place };
/** The demo may run inside a frame that owns the address, so it keeps its place to itself. */
export const go = (to: string) => { const h = "#/" + (to === "bridge" ? "" : to); if (demo) setPlace(parse(h)); else if (location.hash !== h) location.hash = h; };
if (demo) addEventListener("click", (e) => { const h = (e.target as HTMLElement).closest?.("a")?.getAttribute("href"); if (h?.startsWith("#/")) { e.preventDefault(); go(h.slice(2)); } });
else addEventListener("hashchange", () => setPlace(parse(location.hash)));

// ── Doing things ──────────────────────────────────────────────────────────

export type Toast = { id: number; text: string; bad?: boolean };
export const [toasts, setToasts] = createSignal<Toast[]>([]);
let n = 0;
export function say(text: string, bad = false) {
  const id = ++n;
  setToasts((l) => [...l.slice(-2), { id, text, bad }]);
  setTimeout(() => setToasts((l) => l.filter((t) => t.id !== id)), bad ? 9000 : 4500);
}

/** Runs an action. Success says what happened; failure says why. Resolves to undefined when it failed. */
export async function act<T = any>(action: string, args: object = {}, quiet = false, explain?: (error: string) => string | undefined): Promise<Reply<T> | undefined> {
  try { const r = await link.call(action, args); if (!quiet) say(r.text.split("\n")[0].replace(/ Follow it with .*$/, "")); return r; }
  catch (e) { say(e instanceof Refused ? (explain?.(e.message) ?? e.message.split("\n")[0]) : String(e), true); if (e instanceof Refused && e.status === 401) location.reload(); }
}
/** Reads something, failing loudly only to the caller. */
export const get = async <T = any>(action: string, args: object = {}): Promise<T> => (await link.call(action, args)).data as T;
