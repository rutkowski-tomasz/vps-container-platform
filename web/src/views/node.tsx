import { createSignal, For, Show } from "solid-js";
import { act, fleet, go, incidents, services } from "../state";
import { Btn, Empty, Field, Form, StateText } from "../ui";
import { Charts, nodeCharts } from "../chart";
import { ago, mb, money, plural, keepsData } from "../format";
import { IncidentItem } from "./bridge";

export const Meter = (p: { label: string; value: number; text: string }) => <div class="sect" style={{ gap: "5px" }}><div class="head" style={{ gap: "8px" }}><span>{p.label}</span><span class="num">{p.text}</span></div><div class="bar"><i class={p.value > 0.9 ? "hot" : ""} style={{ width: `${Math.max(1, Math.min(100, p.value * 100))}%` }} /></div></div>;

export default function NodePage(p: { id: string }) {
  const n = () => fleet.nodes[p.id], l = () => n()?.load ?? [], here = () => services().filter((s) => s.placement.includes(p.id));
  const [edit, setEdit] = createSignal(false);
  return <Show when={n()} fallback={<Empty>This server is not in the fleet any more.</Empty>}><div class="page">
    <div class="head"><div class="sect" style={{ gap: "5px" }}><h1>{n().name}</h1><p>{n().status === "online" ? (n().cordoned ? "Online, taking no new services" : "Online") : n().status === "offline" ? <span class="bad">Offline since {ago(n().lastSeen)}</span> : n().status === "draining" ? "Moving its services away" : n().status === "provisioning" ? "Being set up" : "Being removed"} <span class="dim">{[n().serverType, n().region, n().ip].filter(Boolean).join(", ")}{n().monthlyCost ? `, ${money(n().monthlyCost)} a month` : ""}</span></p></div>
      <div class="row"><Btn do={() => act("node.update", { node: n().id, cordoned: !n().cordoned })}>{n().cordoned ? "Accept new services" : "Take no new services"}</Btn><Btn do={() => act("node.prune", { node: n().id })}>Free up disk</Btn></div></div>
    <For each={incidents().filter((i) => i.subject === p.id)}>{(i) => <IncidentItem i={i} />}</For>
    <Show when={n().load}><section class="two" style={{ gap: "26px" }}>
      <Meter label="Processor" value={l()[0] / 100} text={`${Math.round(l()[0])}% of ${plural(n().facts.cpus, "core")}`} /><Meter label="Memory" value={l()[1] / n().facts.memoryMb} text={`${mb(l()[1])} of ${mb(n().facts.memoryMb)}`} />
      <Meter label="Reserved" value={n().committedMb / n().capacityMb} text={`${mb(n().committedMb)} of ${mb(n().capacityMb)}`} /><Meter label="Disk" value={l()[2] / n().facts.diskGb} text={`${Math.round(l()[2])} of ${n().facts.diskGb} GB`} /></section></Show>
    <section class="sect"><h2>What runs here</h2><Show when={here().length} fallback={<Empty>Nothing yet. New services come here when it is the best fit.</Empty>}><table class="table"><tbody><For each={here()}>{(s) => <tr class="go" onClick={() => go(`service/${s.id}`)}><td><a href={`#/service/${s.id}`}>{s.project}/{s.name}</a></td><td><StateText state={s.state} /></td><td class="r">{s.kind === "static" ? "" : `${mb(s.load?.[1] ?? 0)} of ${mb(s.memoryMb)}`}</td></tr>}</For></tbody></table></Show></section>
    <Charts subject={p.id} charts={nodeCharts} caps={{ Memory: n().facts.memoryMb, Disk: n().facts.diskGb }} />
    <section class="sect"><h2>About</h2><dl class="facts"><dt>System</dt><dd>{n().facts.os}, kernel {n().facts.kernel}, {n().facts.arch}</dd><dt>Docker</dt><dd>{n().facts.docker}</dd><dt>Agent</dt><dd>{n().facts.version}<Show when={fleet.version && n().facts.version && n().facts.version !== fleet.version}> <Btn do={() => act("node.upgrade", { node: n().id })}>Upgrade to {fleet.version}</Btn></Show></dd></dl>
      <Show when={edit()} fallback={<div class="row"><Btn do={() => setEdit(true)}>Rename or set its price</Btn></div>}><Form action="node.update" with={{ node: n().id }} save="Save" done={() => setEdit(false)}><div class="two"><Field label="Name"><input name="name" value={n().name} /></Field><Field label="Price per month"><input name="monthlyCost" type="number" step="0.01" min="0" value={n().monthlyCost} /></Field></div></Form></Show></section>
    <Show when={!n().local}><section class="sect"><h2>Take it out of service</h2><p class="dim">Draining moves everything elsewhere without downtime, except what keeps data: that stays, or stands still while its files travel. A rented server is cancelled when you remove it.</p><div class="row"><Btn sure="Move everything away?" do={() => act("node.drain", { node: n().id })}>Drain</Btn><Show when={here().some(keepsData)}><Btn sure="Move the data as well?" do={() => act("node.drain", { node: n().id, withData: true })}>Drain, data included</Btn></Show><Btn sure={`Remove ${n().name}?`} do={async () => { if (await act("node.remove", { node: n().id })) go("nodes"); }}>Remove from the fleet</Btn></div></section></Show>
  </div></Show>;
}
