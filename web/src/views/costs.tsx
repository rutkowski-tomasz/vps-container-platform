import { createEffect, createResource, For, on, Show } from "solid-js";
import { act, fleet, get, go, pulse } from "../state";
import type { Advice } from "../types";
import { Btn, Empty } from "../ui";
import { mb, money } from "../format";
import { subject } from "./bridge";

type Report = { currency: string; total: number; working: number; budget: number; couldSave: number; nodes: { id: string; name: string; monthly: number; used: number }[]; projects: { project: string; monthly: number; memoryMb: number }[] };
export default function Costs() {
  const [r, { refetch: a }] = createResource(() => get<Report>("cost.report")), [tips, { refetch: b }] = createResource(() => get<Advice[]>("advice.list"));
  createEffect(on([() => Object.keys(fleet.nodes).length, () => Object.keys(fleet.services).length, pulse], () => { void a(); void b(); }, { defer: true }));
  const Tip = (p: { t: Advice }) => { const s = () => subject(p.t.subject); return <li class="sect" style={{ gap: "5px", padding: "15px 0", "border-top": "1px solid var(--line)" }}><h3>{p.t.title}</h3><p class="dim" style={{ "max-width": "68ch" }}>{p.t.detail}</p><div class="row" style={{ "margin-top": "5px" }}><Show when={p.t.action}><Btn look="main" do={async () => { if (await act("advice.apply", { id: p.t.id })) void b(); }}>Do it</Btn></Show><Show when={s()}><Btn do={() => go(s()!.to)}>Open {s()!.name.split("/").pop()}</Btn></Show></div></li>; };
  return <div class="page"><h1>Costs</h1><Show when={r.latest} fallback={<Empty>Adding it up…</Empty>}>{(x) => <>
    <Show when={x().total > 0} fallback={<p class="dim">No server has a price yet. Set it on the server's page and this shows where the money goes.</p>}><section class="sect"><p class="big">{money(x().total, x().currency)} a month</p>
      <p class="dim">{money(x().working, x().currency)} of it runs your services, {money(x().total - x().working, x().currency)} is spare capacity.{x().budget ? ` The budget is ${money(x().budget, x().currency)}.` : ""}{x().couldSave > 0 ? ` You could save ${money(x().couldSave, x().currency)}.` : ""}</p></section></Show>
    <section class="sect"><h2>What I would change</h2><Show when={tips.latest?.length} fallback={<Empty>{tips.loading ? "Looking…" : "Nothing. Every server earns its keep. Advice gets better after a few days of measurements."}</Empty>}><ul class="list"><For each={tips.latest}>{(t) => <Tip t={t} />}</For></ul></Show></section>
    <section class="sect"><h2>By server</h2><div class="wide"><table class="table"><thead><tr><th>Server</th><th style={{ width: "46%" }}>In use</th><th class="r">Per month</th></tr></thead><tbody><For each={x().nodes}>{(n) => <tr><td><a href={`#/node/${n.id}`}>{n.name}</a></td><td><div class="row" style={{ "flex-wrap": "nowrap" }}><div class="bar" style={{ flex: 1 }}><i style={{ width: `${Math.max(1, Math.min(100, n.used * 100))}%` }} /></div><span class="num">{Math.round(n.used * 100)}%</span></div></td><td class="r">{n.monthly ? money(n.monthly, x().currency) : <span class="dim">not set</span>}</td></tr>}</For></tbody></table></div></section>
    <section class="sect"><h2>By project</h2><p class="dim">A project pays for the memory it reserves.</p><div class="wide"><table class="table"><thead><tr><th>Project</th><th class="r">Memory</th><th class="r">Per month</th></tr></thead><tbody><For each={x().projects}>{(g) => <tr><td>{g.project}</td><td class="r">{mb(g.memoryMb)}</td><td class="r">{x().total ? money(g.monthly, x().currency) : ""}</td></tr>}</For></tbody></table></div></section>
  </>}</Show></div>;
}
