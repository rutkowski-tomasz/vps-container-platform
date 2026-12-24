import { createMemo, For, Show } from "solid-js";
import { act, approvals, fleet, full, incidents, nodes, services } from "../state";
import { answer, ask, briefing, greeting, mode, suggestions } from "../voice";
import { Btn, Who } from "../ui";
import { ago } from "../format";
import type { Approval, Incident } from "../types";

export const subject = (id?: string) => { const s = id ? fleet.services[id] : undefined, n = id ? fleet.nodes[id] : undefined; return s ? { name: full(s), to: `service/${s.id}` } : n ? { name: n.name, to: `node/${n.id}` } : undefined; };

const sentence = (t: string) => (/[.!?]$/.test(t) || !t ? t : t + ".");
export const ApprovalItem = (p: { a: Approval }) => <div class="need ask">
  <h2><Who by={p.a.by} /> asks to {p.a.summary[0].toLowerCase() + p.a.summary.slice(1)}</h2>
  <p>{p.a.why ? `“${sentence(p.a.why)}” ` : ""}Asked {ago(p.a.createdAt)}.</p>
  <div class="row"><Btn look="gold" do={() => act("approval.decide", { id: p.a.id, approve: true })}>Allow</Btn><Btn do={() => act("approval.decide", { id: p.a.id, approve: false })}>Refuse</Btn>
    <details><summary class="small">Exact request</summary><pre>{p.a.action} {p.a.args}</pre></details></div>
</div>;

export const IncidentItem = (p: { i: Incident }) => { const s = () => subject(p.i.subject); return <div class="need">
  <h2>{p.i.title}</h2>
  <p>{sentence(p.i.detail)} Started {ago(p.i.openedAt)}.</p>
  <Show when={p.i.evidence}><details><summary class="small">What it said</summary><pre>{p.i.evidence}</pre></details></Show>
  <div class="row"><Show when={s()}><a class="btn" href={`#/${s()!.to}`}>Open {s()!.name.split("/").pop()}</a><Show when={s()!.to.startsWith("service")}><Btn do={() => ask(`why is ${s()!.name} failing`)}>Find out why</Btn></Show></Show><Btn do={() => act("incident.acknowledge", { id: p.i.id })}>I know</Btn></div>
</div>; };

export function Bridge() {
  const lines = createMemo(() => fleet.activity.slice(0, 7));
  // What needs a person is listed right below with its buttons, so the voice only announces it.
  const needs = () => approvals().length + incidents().length, count = (n: number) => ["", "One thing", "Two things", "Three things", "Four things", "Five things"][n] ?? `${n} things`;
  const words = () => { if (!briefing() || !needs()) return briefing(); const rest = services().length - new Set(incidents().map((i) => i.subject)).size; return `${greeting()} ${count(needs())} need${needs() === 1 ? "s" : ""} you.${rest > 1 ? ` The other ${rest} services are fine.` : ""}`; };
  return <div class="bridge">
    <p classList={{ voice: true, long: words().length > 210 }} aria-live="polite">{mode() === "thinking" && !answer() ? "One moment." : words() || " "}</p>
    <Show when={needs()}><div class="needs"><For each={incidents().slice(0, 3)}>{(i) => <IncidentItem i={i} />}</For><For each={approvals().slice(0, 3)}>{(a) => <ApprovalItem a={a} />}</For></div></Show>
    <Show when={services().length} fallback={<div class="row"><a class="btn main" href="#/new">Deploy something</a><For each={suggestions()}>{(s) => <Btn do={() => ask(s)}>{s}</Btn>}</For></div>}>
      <section><div class="head"><h2>Lately</h2><a class="small dim" href="#/access/activity">Everything that happened</a></div>
        <Show when={lines().length} fallback={<p class="empty">Nothing yet.</p>}><ul class="feed"><For each={lines()}>{(a) => <li><time datetime={a.at}>{ago(a.at)}</time><span>{a.text} <span class="small dim">by <Who by={a.by} /></span></span></li>}</For></ul></Show></section>
      <div class="row"><a class="btn main" href="#/new">Deploy something</a><a class="btn" href="#/nodes/new">Add a server</a><Show when={nodes().length === 0}><span class="dim">Waiting for the first server to report.</span></Show></div>
    </Show>
  </div>;
}
