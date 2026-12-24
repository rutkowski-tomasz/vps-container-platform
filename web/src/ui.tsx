import { createEffect, createSignal, For, onCleanup, Show, type JSX, type ParentProps } from "solid-js";
import { act, say } from "./state";
import type { Actor, State } from "./types";
import { stateWord } from "./format";

export const Dot = (p: { state: State }) => <span class={`dot ${p.state}`} aria-hidden="true" />;
export const StateText = (p: { state: State }) => <span class="state"><Dot state={p.state} />{stateWord[p.state]}</span>;
/** Gold is reserved for software that acts on its own; people are plain ink. */
export const Who = (p: { by: Actor }) => <span classList={{ who: true, gold: p.by.kind === "agent" || p.by.kind === "assistant" }}>{p.by.kind === "system" ? "Adjutant" : p.by.name}</span>;

/** A button that stays busy until its work is done, so nothing gets clicked twice. */
export function Btn(p: ParentProps<{ do: () => unknown; look?: "main" | "plain" | "bad" | "gold"; sure?: string; disabled?: boolean; label?: string }>) {
  const [busy, setBusy] = createSignal(false), [asking, setAsking] = createSignal(false);
  let timer: ReturnType<typeof setTimeout>;
  onCleanup(() => clearTimeout(timer));
  const click = async (e: MouseEvent) => {
    e.stopPropagation();
    if (p.sure && !asking()) { setAsking(true); timer = setTimeout(() => setAsking(false), 5000); return; }
    clearTimeout(timer); setAsking(false); setBusy(true);
    try { await p.do(); } finally { setBusy(false); }
  };
  return <button type="button" class={`btn ${asking() ? "bad" : (p.look ?? "plain")}`} disabled={busy() || p.disabled} aria-busy={busy()} aria-label={p.label} onClick={click}>{asking() ? p.sure : p.children}</button>;
}

export function Copy(p: { text: string; label?: string }) {
  const [done, setDone] = createSignal(false);
  return <button type="button" class="btn plain" onClick={async () => { try { await navigator.clipboard.writeText(p.text); setDone(true); setTimeout(() => setDone(false), 1500); } catch { say("The browser did not allow copying. Select the text instead.", true); } }}>{done() ? "Copied" : (p.label ?? "Copy")}</button>;
}

/** Text to run or paste somewhere else. */
export const Snippet = (p: { text: string }) => <div class="snippet"><pre>{p.text}</pre><Copy text={p.text} /></div>;

export function Field(p: ParentProps<{ label: string; hint?: JSX.Element }>) {
  return <label class="field"><span>{p.label}</span>{p.children}<Show when={p.hint}><small>{p.hint}</small></Show></label>;
}

/** A form that sends an action with its named fields. Empty fields are left out; "number" inputs and checkboxes keep their type. */
export function Form(p: ParentProps<{ action: string; with?: object; save: string; look?: "main" | "plain"; done?: (r: any) => void; reset?: boolean; map?: (v: Record<string, any>) => object | undefined; keepEmpty?: boolean; quiet?: boolean }>) {
  const [busy, setBusy] = createSignal(false);
  const submit = async (e: SubmitEvent) => {
    e.preventDefault();
    const form = e.currentTarget as HTMLFormElement, v: Record<string, any> = {};
    for (const el of form.elements as unknown as HTMLInputElement[]) {
      if (!el.name || el.disabled) continue;
      if (el.type === "checkbox") v[el.name] = el.checked;
      else if (el.type === "radio") { if (el.checked) v[el.name] = el.value; }
      else if (el.value === "" && !p.keepEmpty) continue;
      else v[el.name] = el.type === "number" ? (el.value === "" ? undefined : Number(el.value)) : el.value.trim();
    }
    const body = p.map ? p.map(v) : v; if (!body) return;
    setBusy(true);
    const r = await act(p.action, { ...p.with, ...body }, p.quiet); setBusy(false);
    if (r) { if (p.reset) form.reset(); p.done?.(r); }
  };
  return <form class="form" onSubmit={submit}>{p.children}<div class="row"><button class={`btn ${p.look ?? "main"}`} disabled={busy()} aria-busy={busy()}>{p.save}</button></div></form>;
}

export function Tabs(p: { at: string; tabs: [id: string, label: string][]; go: (id: string) => void }) {
  let el!: HTMLElement;
  createEffect(() => { p.at; el.querySelector("[aria-selected=true]")?.scrollIntoView({ block: "nearest", inline: "nearest" }); });
  const key = (e: KeyboardEvent) => {
    const d = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0; if (!d) return;
    const i = p.tabs.findIndex((t) => t[0] === p.at), n = p.tabs[(i + d + p.tabs.length) % p.tabs.length][0];
    p.go(n); queueMicrotask(() => (el.querySelector("[aria-selected=true]") as HTMLElement)?.focus());
  };
  return <nav class="tabs" role="tablist" ref={el} onKeyDown={key}><For each={p.tabs}>{([id, label]) => <button type="button" role="tab" aria-selected={p.at === id} tabindex={p.at === id ? 0 : -1} onClick={() => p.go(id)}>{label}</button>}</For></nav>;
}

export const Empty = (p: ParentProps) => <p class="empty">{p.children}</p>;

/** A scrolling log that follows the end until the reader scrolls away. */
export function LogView(p: { text: string; wait?: string }) {
  let el!: HTMLPreElement, stick = true;
  createEffect(() => { p.text; if (stick) queueMicrotask(() => { if (el) el.scrollTop = el.scrollHeight; }); });
  return <pre class="log" ref={el} tabindex="0" onScroll={() => { stick = el.scrollHeight - el.scrollTop - el.clientHeight < 40; }}>{p.text || <span class="dim">{p.wait ?? "Nothing yet."}</span>}</pre>;
}
