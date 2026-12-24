import { createEffect, createResource, createSignal, For, Match, on, Show, Switch } from "solid-js";
import { act, approvals, fleet, get, go, place, services } from "../state";
import type { Activity, Token } from "../types";
import { Btn, Empty, Field, Form, Snippet, Tabs, Who } from "../ui";
import { ago } from "../format";
import { ApprovalItem } from "./bridge";

const scope: Record<Token["scope"], string> = { read: "look around", write: "make changes", destructive: "do anything, deleting included" };
export default function Access() {
  const tab = () => (place()[0] === "activity" ? "activity" : (place()[1] ?? "tokens"));
  return <div class="page" style={{ gap: 0 }}><h1>Agents and access</h1><Tabs at={tab()} go={(t) => go(`access/${t}`)} tabs={[["tokens", "Tokens"], ["requests", approvals().length ? `Waiting for you (${approvals().length})` : "Waiting for you"], ["activity", "Everything that happened"]]} />
    <Switch fallback={<Tokens />}><Match when={tab() === "requests"}><Show when={approvals().length} fallback={<Empty>No agent is waiting. When one wants to do more than its token allows, it asks here.</Empty>}><div class="needs"><For each={approvals()}>{(a) => <ApprovalItem a={a} />}</For></div></Show></Match><Match when={tab() === "activity"}><Log /></Match></Switch></div>;
}

function Tokens() {
  const [list, { refetch }] = createResource(() => get<Token[]>("token.list")), [made, setMade] = createSignal<{ name: string; token: string }>(), [known] = createResource(() => get<{ panelUrl?: string }>("settings.get"));
  // Port 7700 answers with the server's own certificate. Browsers let people pass; agents refuse.
  const base = () => known.latest?.panelUrl ?? location.origin, direct = () => base().startsWith("http:") || new URL(base()).port !== "7700";
  return <div class="page">
    <p class="dim" style={{ "max-width": "70ch" }}>Every agent, CLI and script gets its own token. It may do what you allow, asks you for the rest, and everything it does is written down.</p>
    <Show when={made()} fallback={<Form action="token.create" quiet save="Create token" done={(r) => { setMade({ name: r.data.name ?? "agent", token: r.data.token }); void refetch(); }} map={(v) => { const { project, ...x } = v; return project ? { ...x, project } : x; }}>
      <h2>New token</h2><div class="two"><Field label="Who is it for?"><input name="name" required placeholder="claude-code" /></Field><Field label="May, on its own"><select name="scope"><option value="read">look around</option><option value="write" selected>make changes</option><option value="destructive">do anything, deleting included</option></select></Field></div>
      <div class="two"><Field label="Only in project"><select name="project"><option value="">all projects</option><For each={[...new Set(services().map((s) => s.project))]}>{(p) => <option>{p}</option>}</For></select></Field><Field label="Valid for days" hint="0 means until revoked"><input name="days" type="number" min="0" value="0" /></Field></div>
      <label class="check"><input type="checkbox" name="askAbove" checked />Let it ask me when it needs more than that</label></Form>}>{(m) => <section class="sect"><h2>The token is ready</h2><p>Copy it now. It is not shown again.</p><Snippet text={m().token} />
        <Show when={direct()} fallback={<><p class="dim">Claude Code, on a computer with adj</p><Snippet text={`adj login ${base()} ${m().token}\nclaude mcp add adjutant -- adj mcp`} /><p class="dim" style={{ "max-width": "70ch" }}>This address uses your server's own certificate. adj remembers and checks it; other programs refuse it. Turn on HTTPS under <a href="#/settings/addresses">Addresses</a> and agents can connect without adj.</p></>}>
          <p class="dim">Claude Code</p><Snippet text={`claude mcp add --transport http adjutant ${base()}/mcp --header "Authorization: Bearer ${m().token}"`} />
          <p class="dim">Other agents: an MCP server at {base()}/mcp with the same header. Terminal and CI:</p><Snippet text={`adj login ${base()} ${m().token}`} /></Show><div class="row"><Btn do={() => setMade(undefined)}>Done</Btn></div></section>}</Show>
    <section class="sect"><h2>Tokens in use</h2><Show when={list.latest?.length} fallback={<Empty>{list.loading ? "Reading…" : "None yet."}</Empty>}><div class="wide"><table class="table"><thead><tr><th>Name</th><th>May</th><th>Last used</th><th /></tr></thead><tbody><For each={list.latest}>{(t) => <tr><td class="gold">{t.name}</td><td>{scope[t.scope]}{t.project ? ` in ${t.project}` : ""}{t.askAbove && t.scope !== "destructive" ? ", asks for more" : ""}</td><td>{ago(t.lastUsed)}{t.expiresAt ? <span class="small dim"><br />until {new Date(t.expiresAt).toLocaleDateString("en-GB")}</span> : ""}</td><td class="r"><Btn sure={`Revoke ${t.name}?`} do={async () => { await act("token.revoke", { id: t.id }); void refetch(); }}>Revoke</Btn></td></tr>}</For></tbody></table></div></Show></section>
  </div>;
}

function Log() {
  const [list, { refetch }] = createResource(() => get<Activity[]>("activity.list", { limit: 200 })); const [q, setQ] = createSignal("");
  createEffect(on(() => fleet.activity[0]?.id, () => void refetch(), { defer: true }));
  const shown = () => (list.latest ?? []).filter((a) => `${a.by.name} ${a.text} ${a.verb}`.toLowerCase().includes(q().toLowerCase()));
  return <div class="sect"><input class="search" type="search" style={{ width: "min(320px, 100%)" }} placeholder="Who or what" aria-label="Filter" onInput={(e) => setQ(e.currentTarget.value)} /><ul class="feed"><For each={shown()} fallback={<Empty>Nothing matches.</Empty>}>{(a) => <li><time datetime={a.at} title={new Date(a.at).toLocaleString("en-GB")}>{ago(a.at)}</time><span>{a.text} <span class="small dim">by <Who by={a.by} /></span></span></li>}</For></ul></div>;
}
