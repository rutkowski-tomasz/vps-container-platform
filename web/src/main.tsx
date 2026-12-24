import { createEffect, createMemo, createSignal, For, lazy, Match, onCleanup, onMount, Show, Suspense, Switch } from "solid-js";
import { render } from "solid-js/web";
import "./style.css";
import { approvals, demo, fleet, full, go, incidents, link, moving, nodes, place, services, start, toasts, useLink } from "./state";
import { Reactor, type Hit } from "./reactor";
import { answer, ask, brief, canListen, confirm, heard, level, listen, mode, setAnswer } from "./voice";
import { Btn, Dot } from "./ui";
import { mb, rate, stateWord } from "./format";
import { Bridge } from "./views/bridge";
import { Gate } from "./views/gate";

const Service = lazy(() => import("./views/service")), NodePage = lazy(() => import("./views/node")), New = lazy(() => import("./views/new"));
const Services = lazy(() => import("./views/lists").then((m) => ({ default: m.Services }))), Servers = lazy(() => import("./views/lists").then((m) => ({ default: m.Servers })));
const Costs = lazy(() => import("./views/costs")), Access = lazy(() => import("./views/access")), Settings = lazy(() => import("./views/settings"));

const Mic = () => <svg viewBox="0 0 24 24" aria-hidden="true"><rect x="9" y="3" width="6" height="11" rx="3" /><path d="M5.5 11.5a6.5 6.5 0 0 0 13 0M12 18v3" /></svg>;
const Prompt = () => <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M8 6l6 6-6 6" /></svg>;

function Dial(p: { docked: boolean }) {
  let canvas!: HTMLCanvasElement, r: Reactor | undefined;
  const [hover, setHover] = createSignal<Hit>();
  const releasing = createMemo(() => new Set(Object.values(fleet.releases).filter(moving).map((x) => x.serviceId)));
  onMount(() => { r = new Reactor(canvas, setHover, (h) => { if (h) go(`${h.kind}/${h.id}`); }, offerMove); createReactions(); });
  onCleanup(() => r?.dispose());
  const createReactions = () => {
    createEffect(() => { for (const s of services()) { s.load; s.state; s.memoryMb; s.replicas; s.placement.length; } for (const n of nodes()) { n.load; n.status; } r!.update(nodes(), services(), releasing()); });
    createEffect(() => { const [k, id] = place(); r!.set({ docked: p.docked, mode: mode(), selected: id && (k === "service" || k === "node") ? { kind: k, id } : undefined }); });
    createEffect(() => { r!.level = level(); });
  };
  const tip = () => { const h = hover(); if (!h) return; if (h.kind === "node") { const n = fleet.nodes[h.id]; return n && `${n.name}: ${mb(n.committedMb)} of ${mb(n.capacityMb)} reserved`; } const s = fleet.services[h.id]; if (!s) return; const l = s.load; return `${full(s)}: ${stateWord[s.state]}${s.kind !== "static" && l ? `, ${mb(l[1])}` : ""}${l?.[2] ? `, ${rate(l[2])} requests/s` : ""}${nodes().length > 1 && s.replicas === 1 ? ". Drag to move" : ""}`; };
  return <div class="dial">
    <div class="face">
      <canvas ref={canvas} aria-hidden="true" />
      <button type="button" class="core" aria-label={canListen ? "Talk to Adjutant" : "Ask Adjutant"} onClick={() => (canListen ? void listen() : document.querySelector<HTMLInputElement>(".askbar input")?.focus())} />
      <Show when={tip()}><div class="tip small">{tip()}</div></Show>
    </div>
    <Show when={p.docked}><Side /></Show>
  </div>;
}

/** Dropping a service on another ring asks first, and says what the move costs. */
function offerMove(service: string, node: string) {
  const s = fleet.services[service], n = fleet.nodes[node]; if (!s || !n) return;
  const need = s.memoryMb, free = n.capacityMb - n.committedMb, tight = s.kind !== "static" && need > free;
  setAnswer({ by: "rules", conversation: "", speech: `Move ${s.name} to ${n.name}? ${tight ? `It reserves ${mb(need)} and only ${mb(Math.max(0, free))} is free there.` : s.volumes.length ? "Its data moves along, so it is offline while that is copied." : "Nobody will notice; the old copy stops once the new one answers."}`, proposal: { action: "service.move", args: { service: s.id, node: n.name }, summary: tight ? "Move it anyway" : `Move ${s.name}` } });
}

/** The same fleet as text: what the dial shows, for the keyboard, screen readers and long names. */
function Side() {
  const [q, setQ] = createSignal("");
  const groups = createMemo(() => { const m = new Map<string, ReturnType<typeof services>>(); for (const s of services()) if (full(s).includes(q().toLowerCase())) m.set(s.project, [...(m.get(s.project) ?? []), s]); return [...m]; });
  return <nav class="side" aria-label="Services">
    <Show when={services().length > 12}><input class="search" type="search" placeholder="Find a service" aria-label="Find a service" value={q()} onInput={(e) => setQ(e.currentTarget.value)} /></Show>
    <For each={groups()}>{([project, list]) => <><h2>{project}</h2><For each={list}>{(s) => <a href={`#/service/${s.id}`} aria-current={place()[1] === s.id ? "page" : undefined}><Dot state={s.state} /><b>{s.name}</b><span>{s.state === "running" ? (s.load?.[2] ? `${rate(s.load[2])}/s` : "") : stateWord[s.state]}</span></a>}</For></>}</For>
    <h2>Servers</h2><For each={nodes()}>{(n) => <a href={`#/node/${n.id}`} aria-current={place()[1] === n.id ? "page" : undefined}><Dot state={n.status === "online" ? "running" : n.status === "offline" ? "failed" : "starting"} /><b>{n.name}</b><span>{n.load ? `${Math.round(n.load[0])}%` : ""}</span></a>}</For>
  </nav>;
}

type Hint = { text: string; more: string; run: () => void };
/** While you type: the places and everyday commands that match, so that a name is enough. */
function hints(q: string): Hint[] {
  const words = q.toLowerCase().trim().split(/\s+/), last = words.at(-1) ?? ""; if (last.length < 2) return [];
  const found = services().filter((s) => full(s).includes(last)).slice(0, words.length > 1 ? 4 : 3), servers = nodes().filter((n) => n.name.includes(last)).slice(0, 2);
  if (words.length > 1) return found.filter((s) => s.name !== last).map((s) => { const t = [...words.slice(0, -1), s.name].join(" "); return { text: t, more: s.project, run: () => void ask(t) }; });
  const pages = [["services", "Services"], ["nodes", "Servers"], ["costs", "Costs"], ["access", "Agents"], ["settings", "Settings"], ["new", "Deploy something"], ["nodes/new", "Add a server"]].filter(([, l]) => l.toLowerCase().includes(last)).slice(0, 2);
  const one = found.length === 1 ? found[0] : undefined;
  return [...found.map((s) => ({ text: s.name, more: `in ${s.project}, ${stateWord[s.state]}`, run: () => go(`service/${s.id}`) })), ...(one ? [{ text: `logs of ${one.name}`, more: "", run: () => go(`service/${one.id}/logs`) }, { text: `restart ${one.name}`, more: "", run: () => void ask(`restart ${full(one)}`) }] : []), ...servers.map((n) => ({ text: n.name, more: "server", run: () => go(`node/${n.id}`) })), ...pages.map(([to, l]) => ({ text: l, more: "page", run: () => go(to) }))].slice(0, 6);
}

function AskBar() {
  let input!: HTMLInputElement;
  const [text, setText] = createSignal(""), [at, setAt] = createSignal(-1), [focus, setFocus] = createSignal(false), history: string[] = []; let back = 0;
  const list = createMemo(() => (focus() ? hints(text()) : []));
  const type = (t: string) => { setText(t); setAt(-1); };
  const run = (h: Hint) => { type(""); setAnswer(undefined); h.run(); };
  const submit = (e: Event) => { e.preventDefault(); const h = list()[at()]; if (h) return run(h); const t = text().trim(); if (!t) return; history.push(t); back = history.length; type(""); void ask(t); };
  const key = (e: KeyboardEvent) => {
    const n = list().length;
    if (n && (e.key === "ArrowDown" || e.key === "ArrowUp")) { e.preventDefault(); setAt((i) => (e.key === "ArrowUp" ? (i < 0 ? n - 1 : i - 1) : i + 1 >= n ? -1 : i + 1)); }
    else if (e.key === "ArrowUp" && back > 0) { e.preventDefault(); type(history[--back]); } else if (e.key === "ArrowDown" && back < history.length) { back++; type(history[back] ?? ""); }
    else if (e.key === "Escape") { if (text()) type(""); else input.blur(); }
  };
  onMount(() => { const k = (e: KeyboardEvent) => { const el = e.target as HTMLElement, typing = /INPUT|TEXTAREA|SELECT/.test(el.tagName) || !!el.closest?.(".xterm"); if ((e.key === "/" && !typing) || (e.key === "k" && (e.metaKey || e.ctrlKey))) { e.preventDefault(); input.focus(); } else if (e.key === "Escape" && !typing) { if (answer()) setAnswer(undefined); else go("bridge"); } }; addEventListener("keydown", k); onCleanup(() => removeEventListener("keydown", k)); });
  return <div class="askbar">
    <Show when={list().length}><ul class="tray hints" id="hints" role="listbox" aria-label="Suggestions"><For each={list()}>{(h, i) => <li role="option" id={`hint-${i()}`} aria-selected={i() === at()} onPointerDown={(e) => { e.preventDefault(); run(h); }}><span>{h.text}</span><span class="dim small">{h.more}</span></li>}</For></ul></Show>
    <Show when={!list().length && answer()}>{(a) => <div class="tray" role="status" aria-live="polite">
      <button type="button" class="x" aria-label="Dismiss" onClick={() => setAnswer(undefined)}>×</button>
      <p class="voice">{a().speech}</p>
      <Show when={a().detail}><pre>{a().detail}</pre></Show>
      <Show when={a().did?.length}><ul class="list small dim"><For each={a().did}>{(d) => <li>{d}</li>}</For></ul></Show>
      <Show when={a().proposal}><div class="row"><Btn look="gold" do={() => confirm(a())}>{a().proposal!.summary}</Btn><Btn do={() => setAnswer(undefined)}>Leave it</Btn></div></Show>
      <Show when={a().choices?.length}><div class="row"><For each={a().choices}>{(c) => <Btn do={() => ask(c)}>{c}</Btn>}</For></div></Show>
    </div>}</Show>
    <form onSubmit={submit}>
      <button type="button" class="mic" aria-pressed={mode() === "listening"} aria-label={canListen ? "Speak" : "Ask"} onClick={() => (canListen ? void listen() : input.focus())}>{canListen ? <Mic /> : <Prompt />}</button>
      <input ref={input} aria-label="Ask Adjutant" autocomplete="off" spellcheck={false} value={mode() === "listening" || mode() === "thinking" ? heard() : text()} readOnly={mode() === "thinking"} placeholder={mode() === "listening" ? "Listening…" : innerWidth < 700 ? "Ask, or tell me what to do" : "Ask or tell me what to do, for example: restart api, or why did the last release fail"} role="combobox" aria-expanded={list().length > 0} aria-controls="hints" aria-activedescendant={at() >= 0 ? `hint-${at()}` : undefined} onFocus={() => setFocus(true)} onBlur={() => setFocus(false)} onInput={(e) => type(e.currentTarget.value)} onKeyDown={key} />
    </form>
  </div>;
}

function Shell() {
  const at = () => place()[0] ?? "";
  const docked = () => at() !== "";
  const links: [string, string, () => boolean][] = [["", "Bridge", () => at() === ""], ["services", "Services", () => ["services", "service", "new"].includes(at())], ["nodes", "Servers", () => ["nodes", "node"].includes(at())], ["costs", "Costs", () => at() === "costs"], ["access", "Agents", () => ["access", "activity"].includes(at())], ["settings", "Settings", () => at() === "settings"]];
  createEffect(() => { if (fleet.ready && at() === "") void brief(); });
  createEffect(() => { const s = at() === "service" ? fleet.services[place()[1]]?.name : at() === "node" ? fleet.nodes[place()[1]]?.name : links.find((l) => l[2]())?.[1]; const n = incidents().length + approvals().length; document.title = `${n ? `(${n}) ` : ""}${s && at() ? s + ", " : ""}Adjutant`; });
  let pane!: HTMLElement; createEffect(() => { place()[0]; place()[1]; if (pane) pane.scrollTop = 0; });
  return <div class="app">
    <div>
      <Show when={!fleet.online}><div class="offline" role="alert">Connection to the control plane lost. Trying again. Your services keep running without it.</div></Show>
      <header class="top"><a class="brand" href="#/">Adjutant{demo ? <span class="dim" style={{ "font-weight": 400 }}> demo with a simulated fleet</span> : ""}</a>
        <nav aria-label="Main"><For each={links}>{([to, label, on]) => <a href={`#/${to}`} aria-current={on() ? "page" : undefined}>{label}<Show when={to === "access" && approvals().length}><span class="count">{approvals().length}</span></Show></a>}</For></nav></header>
    </div>
    <main classList={{ stage: true, docked: docked() }}>
      <Dial docked={docked()} />
      <section class="pane" ref={pane}>
        <Suspense><Switch fallback={<Bridge />}>
          <Match when={at() === "service" && place()[1]} keyed>{(id) => <Service id={id} />}</Match>
          <Match when={at() === "node" && place()[1]} keyed>{(id) => <NodePage id={id} />}</Match>
          <Match when={at() === "services"}><Services /></Match>
          <Match when={at() === "nodes"}><Servers /></Match>
          <Match when={at() === "new"}><New /></Match>
          <Match when={at() === "costs"}><Costs /></Match>
          <Match when={at() === "access" || at() === "activity"}><Access /></Match>
          <Match when={at() === "settings"}><Settings /></Match>
        </Switch></Suspense>
      </section>
    </main>
    <AskBar />
    <div class="toasts" role="status" aria-live="polite"><For each={toasts()}>{(t) => <div classList={{ toast: true, bad: !!t.bad }}>{t.text}</div>}</For></div>
  </div>;
}

function App() {
  const [auth, setAuth] = createSignal<{ needsSetup: boolean; user: string | null } | "down">();
  const check = async () => { try { const a = await link.auth("state"); setAuth(a); if (a.user && place()[0] !== "setup") start(); } catch { setAuth("down"); setTimeout(check, 3000); } };
  onMount(check);
  return <Switch>
    <Match when={auth() === "down"}><div class="gate"><p>The control plane does not answer. Trying again every few seconds.</p></div></Match>
    <Match when={auth() && !(auth() as any).user}><Gate setup={(auth() as any).needsSetup} /></Match>
    <Match when={auth() && fleet.ready}><Shell /></Match>
  </Switch>;
}

declare const __DEMO__: boolean;
if (__DEMO__) useLink((await import("./simulator")).simulator());
render(() => <App />, document.getElementById("root")!);
