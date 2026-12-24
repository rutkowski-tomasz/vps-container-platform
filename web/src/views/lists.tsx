import { createMemo, createResource, createSignal, For, Match, Show, Switch } from "solid-js";
import { act, fleet, full, get, go, nodes, place, services } from "../state";
import { Btn, Empty, Field, Form, Snippet, StateText } from "../ui";
import { ago, host, mb, money, plural, rate } from "../format";

export function Services() {
  const [q, setQ] = createSignal("");
  const shown = createMemo(() => services().filter((s) => `${full(s)} ${s.state} ${s.engine ?? ""} ${s.urls.join(" ")}`.toLowerCase().includes(q().toLowerCase())));
  const groups = createMemo(() => [...new Set(shown().map((s) => s.project))]);
  return <div class="page"><div class="head"><h1>Services</h1><div class="row"><input class="search" type="search" style={{ width: "240px" }} placeholder="Name, state or address" aria-label="Find services" value={q()} onInput={(e) => setQ(e.currentTarget.value)} /><a class="btn main" href="#/new">Deploy something</a></div></div>
    <For each={groups()} fallback={<Empty>{q() ? "Nothing matches." : "Nothing is deployed yet."}</Empty>}>{(g) => <section class="sect"><h2>{g}</h2><div class="wide"><table class="table"><thead><tr><th style={{ width: "24%" }}>Name</th><th style={{ width: "14%" }}>State</th><th>Address</th><th class="r opt" style={{ width: "19%" }}>Memory</th><th class="r opt" style={{ width: "12%" }}>Requests/s</th></tr></thead><tbody>
      <For each={shown().filter((s) => s.project === g)}>{(s) => <tr class="go" onClick={(e) => { if (!(e.target as HTMLElement).closest("a")) go(`service/${s.id}`); }}><td><a href={`#/service/${s.id}`}>{s.name}</a></td><td><StateText state={s.state} /></td><td>{s.urls[0] ? <a class="dim" href={s.urls[0]} target="_blank" rel="noreferrer">{host(s.urls[0])}</a> : <span class="dim">{s.engine ?? "internal"}</span>}</td><td class="r opt">{s.kind === "static" || !s.running ? "" : `${mb(s.load?.[1] ?? 0)} of ${mb(s.memoryMb * s.replicas)}`}</td><td class="r opt">{s.load?.[2] ? rate(s.load[2]) : ""}</td></tr>}</For></tbody></table></div></section>}</For></div>;
}

export function Servers() {
  return <Show when={place()[1] !== "new"} fallback={<AddServer />}><div class="page"><div class="head"><h1>Servers</h1><a class="btn main" href="#/nodes/new">Add a server</a></div>
    <div class="wide"><table class="table"><thead><tr><th>Name</th><th>State</th><th class="r">Processor</th><th class="r opt">Memory</th><th class="r opt">Reserved</th><th class="r opt">Disk</th><th class="r">Per month</th></tr></thead><tbody><For each={nodes()}>{(n) => <tr class="go" onClick={() => go(`node/${n.id}`)}><td><a href={`#/node/${n.id}`}>{n.name}</a><br /><span class="small dim">{plural(services().filter((s) => s.placement.includes(n.id)).length, "service")}{n.local ? ", runs the control plane" : ""}</span></td><td class={n.status === "offline" ? "bad" : ""}>{n.status === "offline" ? `offline since ${ago(n.lastSeen)}` : n.status === "provisioning" ? "being set up" : n.cordoned ? "online, closed" : n.status}</td><td class="r">{n.load ? `${Math.round(n.load[0])}%` : ""}</td><td class="r opt">{n.load ? `${mb(n.load[1])} of ${mb(n.facts.memoryMb)}` : ""}</td><td class="r opt">{n.capacityMb ? `${Math.round((n.committedMb / n.capacityMb) * 100)}%` : ""}</td><td class="r opt">{n.load ? `${Math.round(n.load[2])} of ${n.facts.diskGb} GB` : ""}</td><td class="r">{n.monthlyCost ? money(n.monthlyCost) : ""}</td></tr>}</For></tbody></table></div></div></Show>;
}

type Offer = { type: string; arch: string; cpus: number; memoryGb: number; diskGb: number; monthly: number; currency: string; regions: string[] };
function AddServer() {
  const [command, setCommand] = createSignal(""), [settings] = createResource(() => get("settings.get"));
  const rent = () => (settings()?.secrets as string[] | undefined)?.includes("hetzner");
  const [offers] = createResource(rent, () => get<Offer[]>("node.offers", { provider: "hetzner" }));
  const [region, setRegion] = createSignal("nbg1"), regions = createMemo(() => [...new Set((offers() ?? []).flatMap((o) => o.regions))]);
  const before = Object.keys(fleet.nodes), joined = () => nodes().find((n) => !before.includes(n.id) && n.status === "online");
  return <div class="page"><h1>Add a server</h1>
    <section class="sect"><h2>One you already have</h2><p class="dim">Any Linux server with a public or private network works, from any provider. The server calls home, so it needs no open SSH port.</p>
      <Show when={command()} fallback={<Form action="node.join" quiet save="Get the command" done={(r) => setCommand(r.data.command)}><div class="two"><Field label="Name" hint="Leave empty to use its hostname"><input name="name" /></Field><Field label="Price per month"><input name="monthlyCost" type="number" step="0.01" min="0" /></Field></div></Form>}>
        <p>Run this as root on the new server. It works once, within an hour.</p><Snippet text={command()} /><Show when={joined()} fallback={<p class="state"><span class="dot starting" />Waiting for it to call…</p>}>{(n) => <p>{n().name} is in. <a href={`#/node/${n().id}`}>See it</a></p>}</Show></Show></section>
    <section class="sect"><h2>A new one from Hetzner</h2><Switch>
      <Match when={!settings.loading && !rent()}><p class="dim">Save a Hetzner Cloud key and Adjutant orders, sets up and cancels servers for you.</p><div class="row"><a class="btn" href="#/settings/connections">Connect Hetzner</a></div></Match>
      <Match when={offers.error}><p class="bad">{offers.error?.message}</p></Match>
      <Match when={offers()}><Field label="Location"><select style={{ width: "200px" }} value={region()} onChange={(e) => setRegion(e.currentTarget.value)}><For each={regions()}>{(r) => <option>{r}</option>}</For></select></Field>
        <div class="wide"><table class="table"><thead><tr><th>Type</th><th class="r">Cores</th><th class="r">Memory</th><th class="r">Disk</th><th class="r">Per month</th><th class="r">Per GB of memory</th><th /></tr></thead><tbody><For each={(offers() ?? []).filter((o) => o.regions.includes(region())).slice(0, 14)}>{(o) => <tr><td>{o.type}<br /><span class="small dim">{o.arch === "arm64" ? "ARM" : "Intel or AMD"}</span></td><td class="r">{o.cpus}</td><td class="r">{o.memoryGb} GB</td><td class="r">{o.diskGb} GB</td><td class="r">{money(o.monthly, o.currency)}</td><td class="r">{money(o.monthly / o.memoryGb, o.currency)}</td><td class="r"><Btn sure={`Pay ${money(o.monthly, o.currency)} a month?`} do={async () => { if (await act("node.provision", { type: o.type, region: region() })) go("nodes"); }}>Order</Btn></td></tr>}</For></tbody></table></div></Match>
    </Switch></section></div>;
}
