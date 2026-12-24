import { createEffect, createMemo, createResource, createSignal, For, lazy, Match, on, onCleanup, Show, Suspense, Switch } from "solid-js";
import { act, fleet, full, get, go, incidents, link, moving, nodes, place, pulse, releasesOf, stream } from "../state";
import type { Backup, Release, Service as S } from "../types";
import { Btn, Copy, Empty, Field, Form, LogView, Snippet, StateText, Tabs, Who } from "../ui";
import { Charts, serviceCharts } from "../chart";
import { ago, bytes, cores, host, mb, plural, rate, took, keepsData } from "../format";
import { IncidentItem } from "./bridge";

const Terminal = lazy(() => import("./terminal"));
const statusWord: Record<Release["status"], string> = { queued: "waiting", building: "building", shipping: "copying to servers", rolling: "starting", live: "live", failed: "failed", superseded: "replaced", cancelled: "cancelled" };

export default function Service(p: { id: string }) {
  const s = () => fleet.services[p.id];
  return <Show when={s()} fallback={<Empty>This service does not exist any more.</Empty>}><Page s={s()!} /></Show>;
}

function Page(p: { s: S }) {
  const tab = () => place()[2] || "overview", name = () => full(p.s);
  const tabs = createMemo<[string, string][]>(() => [
    ["overview", "Overview"], ["releases", "Releases"], ...(p.s.kind === "static" ? [] : [["logs", "Logs"]] as [string, string][]), ["variables", "Variables"], ...(p.s.kind === "database" ? [["connect", "Connect"]] : [["addresses", "Addresses"]]) as [string, string][],
    ...(p.s.kind === "static" ? [] : [["data", "Data and jobs"], ["terminal", "Terminal"]] as [string, string][]), ["settings", "Settings"],
  ]);
  const running = () => releasesOf(p.s.id).find(moving);
  const trouble = () => incidents().filter((i) => i.subject === p.s.id);
  return <div class="page" style={{ gap: "0" }}>
    <div class="head">
      <div class="sect" style={{ gap: "5px" }}>
        <h1>{p.s.name}</h1>
        <div class="row" style={{ gap: "6px 16px" }}><StateText state={p.s.state} /><For each={p.s.urls.slice(0, 2)}>{(u) => <a href={u} target="_blank" rel="noreferrer">{host(u)}</a>}</For>
          <span class="dim">{p.s.previewNumber ? `preview of pull request ${p.s.previewNumber}` : `in ${p.s.project}`}{p.s.placement.length ? ` on ${[...new Set(p.s.placement)].map((n) => fleet.nodes[n]?.name ?? n).join(", ")}` : ""}{p.s.moving ? `, moving to ${fleet.nodes[p.s.moving.to]?.name}` : ""}</span></div>
      </div>
      <div class="row">
        <Show when={p.s.kind !== "database"}><Btn look="main" do={() => act("service.deploy", { service: p.s.id, wait: false })} disabled={!!running() || !!p.s.moving}>{running() ? "Releasing…" : "Release"}</Btn></Show>
        <Show when={p.s.kind !== "static" && !p.s.stopped}><Btn do={() => act("service.restart", { service: p.s.id })}>Restart</Btn></Show>
        <Show when={!p.s.moving}><Show when={p.s.stopped} fallback={<Btn sure="Stop it?" do={() => act("service.stop", { service: p.s.id })}>Stop</Btn>}><Btn do={() => act("service.start", { service: p.s.id })}>Start</Btn></Show></Show>
      </div>
    </div>
    <Show when={trouble().length}><div class="needs" style={{ "margin-top": "22px" }}><For each={trouble()}>{(i) => <IncidentItem i={i} />}</For></div></Show>
    <Tabs at={tab()} tabs={tabs()} go={(t) => go(`service/${p.s.id}${t === "overview" ? "" : "/" + t}`)} />
    <Switch fallback={<Overview s={p.s} />}>
      <Match when={tab() === "releases"}><Releases s={p.s} /></Match>
      <Match when={tab() === "logs"}><Logs s={p.s} /></Match>
      <Match when={tab() === "variables"}><Variables s={p.s} /></Match>
      <Match when={tab() === "addresses"}><Addresses s={p.s} /></Match>
      <Match when={tab() === "connect"}><Connect s={p.s} /></Match>
      <Match when={tab() === "data"}><Data s={p.s} /></Match>
      <Match when={tab() === "terminal"}><Suspense fallback={<Empty>Opening…</Empty>}><Terminal service={name()} /></Suspense></Match>
      <Match when={tab() === "settings"}><Settings s={p.s} /></Match>
    </Switch>
  </div>;
}

function Overview(p: { s: S }) {
  const http = () => p.s.domains.length > 0, last = () => releasesOf(p.s.id)[0], l = () => p.s.load ?? [];
  const [traffic, { refetch }] = createResource(() => (http() ? p.s.id : undefined), async (id) => (await link.call("service.traffic", { service: id })).text);
  const from = () => p.s.source.image ?? p.s.source.repo ?? (p.s.source.template ? `the ${p.s.source.template} template` : p.s.source.type === "compose" ? "a compose file" : "an upload");
  return <div class="page">
    <Show when={p.s.error && !incidents().some((i) => i.subject === p.s.id)}><p class="bad">{p.s.error}</p></Show>
    <dl class="facts">
      <dt>Now</dt><dd>{p.s.kind === "static" ? "Files served by the edge, no container running" : p.s.state === "asleep" ? "Asleep. The next visitor wakes it" : p.s.stopped ? (p.s.moving ? "Standing still while its data travels" : "Stopped") : `${plural(p.s.running, "container")} using ${mb(l()[1] ?? 0)} of ${mb(p.s.memoryMb * p.s.replicas)} and ${cores(l()[0] ?? 0)}${http() ? `, ${rate(l()[2] ?? 0)} requests/s` : ""}`}</dd>
      <dt>Made from</dt><dd>{from()}{p.s.source.branch ? `, branch ${p.s.source.branch}` : ""}</dd>
      <Show when={last()}><dt>Last release</dt><dd><a href={`#/service/${p.s.id}/releases`}>{last()!.number}, {statusWord[last()!.status]}</a> {ago(last()!.createdAt)} by <Who by={last()!.by} />{last()!.commitMessage ? `: ${last()!.commitMessage}` : ""}</dd></Show>
    </dl>
    <Charts subject={p.s.id} charts={serviceCharts(http()).filter(([t]) => p.s.kind !== "static" || (t !== "Processor" && t !== "Memory"))} caps={{ Memory: p.s.memoryMb * p.s.replicas }} />
    <Show when={http()}><section class="sect"><div class="head"><h2>Latest requests</h2><Btn do={refetch}>Refresh</Btn></div><pre class="log short" tabindex="0">{traffic.latest ?? "Reading…"}</pre></section></Show>
  </div>;
}

function Releases(p: { s: S }) {
  const live = createMemo(() => releasesOf(p.s.id));
  const [older] = createResource(() => p.s.id, (id) => get<Release[]>("deployment.list", { service: id }).catch(() => []));
  const all = createMemo(() => { const m = new Map((older() ?? []).map((r) => [r.id, r])); for (const r of live()) m.set(r.id, r); return [...m.values()].sort((a, b) => b.number - a.number); });
  const [picked, setPicked] = createSignal<string>();
  const shown = () => all().find((r) => r.id === picked()) ?? all()[0];
  return <div class="page">
    <Show when={shown()} fallback={<Empty>No releases yet.</Empty>}>{(r) => <section class="sect">
      <div class="head"><div><h2>Release {r().number} {r().status === "live" && r().id !== p.s.activeDeployment ? "was live" : `${r().status === "failed" ? "" : "is "}${statusWord[r().status]}`}</h2><p class="dim">{r().commitMessage ?? r().reason}{r().commit ? ` (${r().commit!.slice(0, 7)})` : ""}, {ago(r().createdAt)} by <Who by={r().by} />{r().finishedAt ? `, took ${took(r().createdAt, r().finishedAt)}` : ""}</p></div>
        <div class="row"><Show when={moving(r())} fallback={<Show when={r().id !== p.s.activeDeployment && r().status !== "failed" && r().status !== "cancelled"}><Btn sure={`Return to release ${r().number}?`} do={() => act("service.rollback", { service: p.s.id, release: r().number, wait: false })}>Return to this one</Btn></Show>}><Btn do={() => act("deployment.cancel", { id: r().id })}>Cancel</Btn></Show></div></div>
      <Show when={r().error}><p class="bad">{r().error}</p></Show>
      <BuildLog id={r().id} />
    </section>}</Show>
    <section class="sect"><h2>All releases</h2><div class="wide"><table class="table"><thead><tr><th class="r">No.</th><th>Result</th><th>What</th><th>When</th><th class="r">Took</th></tr></thead>
      <tbody><For each={all()}>{(r) => <tr class="go" onClick={() => setPicked(r.id)}><td class="r"><button type="button" class="link" aria-pressed={shown()?.id === r.id}>{r.number}</button></td><td class={r.status === "failed" ? "bad" : ""}>{r.id === p.s.activeDeployment ? "live now" : statusWord[r.status]}</td><td>{r.commitMessage ?? r.reason} <span class="small dim">by <Who by={r.by} /></span></td><td>{ago(r.createdAt)}</td><td class="r">{r.finishedAt ? took(r.createdAt, r.finishedAt) : ""}</td></tr>}</For></tbody></table></div></section>
  </div>;
}

/** The whole log is sent when watching starts; new lines follow while the release is moving. */
function BuildLog(p: { id: string }) {
  const [text, setText] = createSignal("");
  createEffect(on(() => [p.id, fleet.online] as const, ([id]) => { setText(""); const [, close] = stream({ op: "release", id }, (m) => setText((t) => (m.reset ? m.text : t + m.text))); onCleanup(close); }));
  return <LogView text={text()} wait="Waiting for the first line." />;
}

function Logs(p: { s: S }) {
  const [text, setText] = createSignal(""), [filter, setFilter] = createSignal(""), [tail, setTail] = createSignal(300), [state, setState] = createSignal("");
  createEffect(on(() => [p.s.id, tail(), fleet.online, p.s.activeDeployment] as const, ([id, n]) => {
    setText(""); setState("");
    const [, close] = stream({ op: "logs", service: id, tail: n }, (m) => { if (m.t === "data") setText((t) => (t + m.data).slice(-400_000)); else if (m.t === "end") setState(m.error ?? "The container stopped writing."); }); onCleanup(close);
  }));
  const shown = createMemo(() => (filter() ? text().split("\n").filter((l) => l.toLowerCase().includes(filter().toLowerCase())).join("\n") : text()));
  return <div class="sect"><div class="row"><input class="search" type="search" style={{ width: "min(320px, 100%)" }} placeholder="Only lines containing" aria-label="Only lines containing" value={filter()} onInput={(e) => setFilter(e.currentTarget.value)} /><Show when={tail() < 2000}><Btn do={() => setTail(2000)}>Go further back</Btn></Show><Copy text={shown()} label="Copy all" /></div>
    <LogView text={shown()} wait={p.s.state === "asleep" ? "It is asleep, so nothing is being written." : "Waiting for output."} /><Show when={state()}><p class="dim">{state()}</p></Show></div>;
}

function Variables(p: { s: S }) {
  const lines = () => p.s.env.filter((e) => !e.secret).map((e) => `${e.key}=${e.value}`).join("\n");
  const [text, setText] = createSignal<string>();
  const secrets = () => p.s.env.filter((e) => e.secret);
  const save = async () => {
    const env: Record<string, string | null> = {};
    for (const raw of (text() ?? "").split("\n")) { const l = raw.trim().replace(/^export\s+/, ""); if (!l || l.startsWith("#")) continue; const i = l.indexOf("="); if (i > 0) env[l.slice(0, i).trim()] = l.slice(i + 1).trim().replace(/^(["'])(.*)\1$/, "$2"); }
    for (const e of p.s.env) if (!e.secret && !(e.key in env)) env[e.key] = null;
    if (await act("service.update", { service: p.s.id, env, wait: false })) setText(undefined);
  };
  return <div class="page">
    <section class="sect"><h2>Variables</h2><p class="dim">One per line, as in a .env file. Names that look like passwords or keys are encrypted and never shown here again. Use <code>{"${{db.URL}}"}</code> to point at a neighbouring service.</p>
      <div class="field"><textarea aria-label="Variables" spellcheck={false} value={text() ?? lines()} onInput={(e) => setText(e.currentTarget.value)} /></div>
      <div class="row"><Btn look="main" do={save} disabled={text() === undefined}>Save and restart</Btn><Show when={text() !== undefined}><Btn do={() => setText(undefined)}>Undo changes</Btn></Show></div></section>
    <Show when={secrets().length}><section class="sect"><h2>Encrypted</h2><table class="table"><tbody><For each={secrets()}>{(e) => <tr><td><code>{e.key}</code></td><td class="dim">set, hidden</td><td class="r"><Btn sure="Remove it?" do={() => act("service.update", { service: p.s.id, env: { [e.key]: null }, wait: false })}>Remove</Btn></td></tr>}</For></tbody></table></section></Show>
  </div>;
}

function Addresses(p: { s: S }) {
  const [adding, setAdding] = createSignal(false), ip = () => fleet.nodes[p.s.placement[0]]?.ip || nodes().find((n) => n.local)?.ip || "your server";
  return <div class="page"><section class="sect"><h2>Addresses</h2>
    <Show when={p.s.domains.length} fallback={<Empty>Not reachable from the internet. Neighbours in {p.s.project} reach it as <code>{p.s.name}</code>.</Empty>}><div class="wide"><table class="table"><thead><tr><th>Address</th><th>Leads to</th><th /></tr></thead><tbody><For each={p.s.domains}>{(d, i) => <tr><td><a href={p.s.urls[i()]} target="_blank" rel="noreferrer">{d.host}{d.pathPrefix === "/" ? "" : d.pathPrefix}</a>{d.generated ? <span class="small dim"> generated</span> : ""}</td><td>{d.redirectTo ? `redirects to ${d.redirectTo}` : d.composeService ? `${d.composeService}${d.port ? `, port ${d.port}` : ""}` : p.s.kind === "static" ? "files" : `port ${d.port ?? p.s.port ?? "detected"}`}{d.basicAuth ? ", asks for a password" : ""}{d.rateLimit ? `, ${d.rateLimit} requests a minute per visitor` : ""}</td><td class="r"><Btn sure="Remove it?" do={() => act("domain.remove", { service: p.s.id, host: d.host, path: d.pathPrefix })}>Remove</Btn></td></tr>}</For></tbody></table></div></Show>
    <Show when={adding()} fallback={<div class="row"><Btn do={() => setAdding(true)}>Add an address</Btn></div>}><Form action="domain.add" with={{ service: p.s.id }} save="Add address" done={() => setAdding(false)}>
      <Field label="Hostname" hint={<>Point it at {ip()} with an A record. With Cloudflare connected this happens on its own, and so does HTTPS.</>}><input name="host" required placeholder="app.example.com" autofocus /></Field>
      <details><summary>More options</summary><div class="form"><div class="two"><Field label="Path"><input name="path" placeholder="/" /></Field><Field label="Container port"><input name="port" type="number" placeholder={String(p.s.port ?? "")} /></Field></div>
        <Show when={p.s.kind === "compose"}><Field label="Container in the stack"><input name="container" /></Field></Show><Field label="Redirect to instead"><input name="redirectTo" placeholder="www.example.com" /></Field><Field label="Ask for a password"><input name="basicAuth" placeholder="user:password" autocomplete="off" /></Field><Field label="Requests per visitor and minute" hint="Slows down scrapers and password guessing. Empty means no limit"><input name="rateLimit" type="number" min="0" placeholder="no limit" /></Field></div></details>
    </Form></Show></section></div>;
}

function Connect(p: { s: S }) {
  const [url, setUrl] = createSignal("");
  return <div class="page"><section class="sect"><h2>From a neighbour</h2><p class="dim">Give another service in {p.s.project} a variable like this. The password is filled in when it starts and changes with the database.</p><Snippet text={`DATABASE_URL=\${{${p.s.name}.URL}}`} /></section>
    <section class="sect"><h2>Connection string</h2><Show when={url()} fallback={<div class="row"><Btn do={async () => { const r = await act("database.url", { service: p.s.id }, true); if (r) setUrl(r.text); }}>Reveal it with the password</Btn></div>}><Snippet text={url()} /></Show></section></div>;
}

function Data(p: { s: S }) {
  const [list, { refetch }] = createResource(() => p.s.id, (id) => get<Backup[]>("backup.list", { service: id }).catch(() => []));
  createEffect(on(pulse, (m) => { if (m?.kind === "backup") void refetch(); }));
  const still = () => list.latest?.find((b) => b.ok)?.still;
  const keeps = () => keepsData(p.s), [job, setJob] = createSignal(false);
  // Broken data often cannot be copied first, and that is when a restore matters most.
  const [stuck, setStuck] = createSignal("");
  const restore = async (backup: string, skipCopy = false) => { setStuck(""); if (!(await act("backup.restore", { service: p.s.id, backup, skipCopy }, false, (e) => { if (e.includes("skipCopy")) { setStuck(backup); return "Nothing was changed, because the data that is there now could not be copied first."; } }))) return; void refetch(); };
  return <div class="page">
    <section class="sect"><div class="head"><h2>Backups</h2><Show when={keeps()}><Btn do={async () => { await act("backup.run", { service: p.s.id }); void refetch(); }}>Back up now</Btn></Show></div>
      <Show when={keeps()} fallback={<Empty>{p.s.kind === "compose" ? "This stack keeps no data. Give a container a volume in its compose file if it should." : "This service keeps no data. Add a volume in Settings if it should."}</Empty>}>
        <p class="dim">{p.s.backup?.enabled ? `Runs on ${p.s.backup.schedule} (UTC) and keeps the last ${p.s.backup.keep}.` : "Not scheduled."}{p.s.kind !== "database" ? ` While its files are copied, the service stands still and visitors wait${still() ? `, last time for ${Math.max(0.1, still()!).toFixed(1)} s` : ""}.` : ""}</p>
        <Show when={list.latest?.length} fallback={<Empty>No backups yet.</Empty>}><div class="wide"><table class="table"><thead><tr><th>When</th><th>Result</th><th class="r">Size</th><th /></tr></thead><tbody><For each={list.latest}>{(b) => <tr><td>{ago(b.at)}</td><td class={b.ok ? "" : "bad"}>{b.ok ? "good" : b.error}</td><td class="r">{b.ok ? bytes(b.bytes) : ""}</td><td class="r"><Show when={b.ok}><Show when={stuck() === b.id} fallback={<Btn sure="Overwrite the data?" do={() => restore(b.id)}>Restore</Btn>}><Btn look="bad" sure="Lose what is there now?" do={() => restore(b.id, true)}>Restore without a copy</Btn></Show></Show></td></tr>}</For></tbody></table></div></Show>
        <details><summary>Change the schedule</summary><Form action="backup.policy" with={{ service: p.s.id }} save="Save schedule"><div class="two"><Field label="When (cron, UTC)"><input name="schedule" value={p.s.backup?.schedule ?? "15 3 * * *"} /></Field><Field label="Keep"><input name="keep" type="number" min="1" value={p.s.backup?.keep ?? 7} /></Field></div><label class="check"><input type="checkbox" name="enabled" checked={p.s.backup?.enabled ?? true} />Back up on this schedule</label></Form></details>
      </Show></section>
    <section class="sect"><div class="head"><h2>Scheduled jobs</h2><Show when={!job()}><Btn do={() => setJob(true)}>Add a job</Btn></Show></div>
      <Show when={p.s.jobs.length} fallback={<Empty>Nothing runs on a schedule. A job is a command inside this container.</Empty>}><div class="wide"><table class="table"><tbody><For each={p.s.jobs}>{(j) => <tr><td>{j.name}<br /><code class="dim">{j.command}</code></td><td><code>{j.schedule}</code></td><td class={j.lastExit ? "bad" : "dim"}>{j.lastRun ? `${j.lastExit ? `failed with ${j.lastExit}` : "ran"} ${ago(j.lastRun)}` : "has not run"}</td><td class="r"><div class="row" style={{ "justify-content": "end" }}><Btn do={() => act("job.run", { service: p.s.id, name: j.name })}>Run now</Btn><Btn sure="Delete it?" do={() => act("job.delete", { service: p.s.id, name: j.name })}>Delete</Btn></div></td></tr>}</For></tbody></table></div></Show>
      <Show when={job()}><Form action="job.set" with={{ service: p.s.id }} save="Save job" done={() => setJob(false)}><div class="two"><Field label="Name"><input name="name" required /></Field><Field label="When (cron, UTC)"><input name="schedule" required placeholder="0 4 * * *" /></Field></div><Field label="Command"><input name="command" required placeholder="npm run cleanup" /></Field></Form></Show></section>
    <Show when={p.s.volumes.length}><section class="sect"><h2>Volumes</h2><dl class="facts"><For each={p.s.volumes}>{(v) => <><dt>{v.name}</dt><dd><code>{v.mountPath}</code></dd></>}</For></dl></section></Show>
    <Show when={p.s.source.keeps?.length}><section class="sect"><h2>Volumes</h2><p>{p.s.source.keeps!.map((v, i) => <>{i ? ", " : ""}<code>{v}</code></>)}</p></section></Show>
  </div>;
}

function Settings(p: { s: S }) {
  const git = () => p.s.source.type === "git", app = () => p.s.kind === "app" || p.s.kind === "static";
  const hook = () => `${location.origin}/hooks/${p.s.id}`;
  const [full_, setFull] = createSignal<S>();
  const old = () => p.s.placement.includes(p.s.oldCopy?.node ?? "") ? undefined : nodes().find((n) => n.id === p.s.oldCopy?.node);
  const map = (v: Record<string, any>) => { const { vol, mount, ...rest } = v; if (vol && mount) rest.volumes = { [vol]: mount }; if (rest.node === "any") rest.node = ""; return rest; };
  return <div class="page">
    <Form action="service.update" with={{ service: p.s.id, wait: false }} save="Save and release" map={map}>
      <h2>Size and behaviour</h2>
      <Show when={p.s.kind !== "static"}><div class="two"><Field label="Memory limit (MB)" hint={p.s.load?.[1] ? `Uses ${mb(p.s.load[1])} now` : undefined}><input name="memoryMb" type="number" min="16" value={p.s.memoryMb} /></Field><Field label="Processor limit (cores)"><input name="cpu" type="number" step="0.05" min="0.05" value={p.s.cpu} /></Field><Show when={app()}><Field label="Copies"><input name="replicas" type="number" min="1" max="20" value={p.s.replicas} /></Field></Show></div>
        <div class="two"><Show when={p.s.domains.length}><Field label="Sleep after idle minutes" hint="0 keeps it awake. The next visitor wakes it"><input name="sleepAfterMinutes" type="number" min="0" value={p.s.sleepAfterSeconds / 60} /></Field></Show><Field label="Server"><select name="node" value={p.s.node ?? "any"}><option value="any">Wherever it fits best</option><For each={nodes()}>{(n) => <option value={n.name} selected={p.s.node === n.id}>{n.name}</option>}</For></select></Field></div></Show>
      <Show when={app()}><h2 style={{ "margin-top": "10px" }}>Where it comes from</h2>
        <Show when={git()} fallback={<Show when={p.s.source.type === "image"}><Field label="Image"><input name="image" value={p.s.source.image ?? ""} /></Field></Show>}><Field label="Repository"><input name="repo" value={p.s.source.repo ?? ""} /></Field><div class="two"><Field label="Branch"><input name="branch" value={p.s.source.branch ?? ""} placeholder="default branch" /></Field><Field label="Folder"><input name="path" value={p.s.source.path ?? ""} placeholder="/" /></Field></div>
          <label class="check"><input type="checkbox" name="autoDeploy" checked={p.s.autoDeploy} />Release on every push</label><label class="check"><input type="checkbox" name="previews" checked={p.s.previews.enabled} />Make a preview for every pull request</label></Show>
        <Show when={p.s.kind === "app"}><div class="two"><Field label="Port"><input name="port" type="number" value={p.s.port ?? ""} placeholder="detected" /></Field><Field label="Health check path" hint="Must answer before a release goes live"><input name="healthPath" value={p.s.health.path ?? ""} placeholder="/healthz" /></Field></div></Show>
        <details><summary>Commands and volumes</summary><div class="form"><Show when={p.s.source.type !== "image"}><Field label="Build command"><input name="buildCommand" value={p.s.build.buildCommand ?? ""} placeholder="detected" /></Field><Field label="Folder with built files" hint="Set it to serve a static site without a container"><input name="outputDir" value={p.s.build.outputDir ?? ""} /></Field></Show><Field label="Start command"><input name={p.s.source.type === "image" ? "command" : "startCommand"} value={(p.s.source.type === "image" ? p.s.command : p.s.build.startCommand) ?? ""} placeholder="as built" /></Field><div class="two"><Field label="New volume name"><input name="vol" placeholder="data" /></Field><Field label="Mounted at"><input name="mount" placeholder="/data" /></Field></div></div></details>
      </Show>
    </Form>
    <Show when={git()}><section class="sect"><h2>Release from a push</h2><p class="dim">Add this webhook to the repository. It works with GitHub, GitLab and Gitea.</p><Snippet text={hook()} /><Show when={full_()} fallback={<div class="row"><Btn do={async () => setFull(await get<S>("service.get", { service: p.s.id }))}>Show its secret</Btn></div>}><Snippet text={full_()!.webhookSecret || "Only people with full access can see the secret."} /></Show></section></Show>
    <Show when={nodes().length > 1 && p.s.kind !== "static"}><Form action="service.move" with={{ service: p.s.id, wait: false }} save="Move" look="plain"><h2>Move to another server</h2><Field label="Server" hint={keepsData(p.s) ? "Its data goes along. It works until the other server is ready, then stands still while the files travel" : "Visitors do not notice"}><select name="node"><For each={nodes().filter((n) => !p.s.placement.includes(n.id))}>{(n) => <option value={n.name}>{n.name}</option>}</For></select></Field></Form></Show>
    <Show when={old()}>{(o) => <section class="sect"><h2>Go back to the old copy</h2><p class="dim">{o().name} still has the data from {ago(p.s.oldCopy!.at)}. What was written since stays on the server it runs on now, and is not used.<Show when={nodes().some((n) => p.s.placement.includes(n.id) && n.status === "offline")}> That server does not answer. If it is only cut off, it goes on with its own copy until it is back.</Show></p><div class="row"><Btn sure={`Use the data from ${ago(p.s.oldCopy!.at)}?`} do={() => act("service.move", { service: p.s.id, node: o().name, oldCopy: true, wait: false })}>Go back to {o().name}</Btn></div></section>}</Show>
    <section class="sect"><h2>Delete</h2><div class="row"><Btn sure={`Delete ${p.s.name}?`} do={async () => { if (await act("service.delete", { service: p.s.id })) go("services"); }}>Delete the service, keep its data</Btn><Show when={p.s.volumes.length}><Btn sure="Delete the data for good?" do={async () => { if (await act("service.delete", { service: p.s.id, deleteData: true })) go("services"); }}>Delete it with its data</Btn></Show></div></section>
  </div>;
}
