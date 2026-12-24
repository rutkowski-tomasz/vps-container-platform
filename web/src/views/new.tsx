import { createResource, createSignal, For, Match, Show, Switch } from "solid-js";
import { act, demo, go, place, say, services } from "../state";
import { get } from "../state";
import { Btn, Empty, Field, Form, Snippet } from "../ui";
import { dropped, pack } from "../tar";

const kinds: [string, string, string][] = [
  ["git", "Git repository", "Builds it with your Dockerfile, or works out how on its own. New releases on every push."],
  ["folder", "Folder on this computer", "Drop a project or a built website here. No git needed."],
  ["image", "Docker image", "Runs a ready image from any registry."],
  ["app", "App from the catalogue", "Over 300 self-hosted apps with passwords generated for you."],
  ["database", "Database", "Postgres, MySQL, MariaDB, Redis or MongoDB with daily backups."],
  ["compose", "Compose file", "Paste a docker-compose.yml. It runs as one stack."],
];
const slug = (s: string) => s.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 40);

export default function New() {
  const kind = () => place()[1];
  const projects = () => [...new Set(services().map((s) => s.project))];
  const opened = async (r: any) => { const id = r.data?.deployment?.serviceId ?? r.data?.service ?? services().at(-1)?.id; go(id ? `service/${id}/releases` : "services"); };
  const Where = (p: { name?: string }) => <><datalist id="projects"><For each={projects()}>{(x) => <option value={x} />}</For></datalist><div class="two"><Field label="Name"><input name="name" required pattern="[a-zA-Z0-9][a-zA-Z0-9 _.\-]*" value={p.name ?? ""} placeholder="api" /></Field><Field label="Project" hint="Services in one project reach each other by name"><input name="project" list="projects" value={projects()[0] ?? "main"} /></Field></div></>;
  const Domain = () => <Field label="Address" hint="Leave empty for a generated one, or write “none” to keep it internal"><input name="domain" placeholder="app.example.com" /></Field>;
  const back = <a class="small dim" href="#/new">Choose something else</a>;
  return <div class="page"><Switch fallback={<><h1>What should run?</h1><div class="kinds"><For each={kinds}>{([id, name, text]) => <button type="button" onClick={() => go(`new/${id}`)}><b>{name}</b><small>{text}</small></button>}</For></div>
      <section class="sect"><h2>From a terminal or an agent</h2><p class="dim">In any project folder, <code>adj up</code> packs it, uploads it and prints the address.</p></section></>}>
    <Match when={kind() === "git"}><div><h1>From a git repository</h1>{back}</div><Form action="service.create" with={{ wait: false }} save="Create and release" done={opened} map={(v) => ({ ...v, name: slug(v.name) })}>
      <Field label="Repository" hint={<>For a private one, save a token under <a href="#/settings/connections">Connections</a> first</>}><input name="repo" required placeholder="https://github.com/acme/api" autofocus onChange={(e) => { const n = e.currentTarget.form!.elements.namedItem("name") as HTMLInputElement; if (!n.value) n.value = slug(e.currentTarget.value.replace(/\.git$/, "").split("/").pop() ?? ""); }} /></Field>
      <div class="two"><Field label="Branch"><input name="branch" placeholder="default branch" /></Field><Field label="Token to use"><input name="credential" placeholder="github" /></Field></div>
      <Where /><Domain />
      <details><summary>Build and size</summary><div class="form"><div class="two"><Field label="Folder in the repository"><input name="path" placeholder="/" /></Field><Field label="Port"><input name="port" type="number" placeholder="detected" /></Field></div><Field label="Build command"><input name="buildCommand" placeholder="detected" /></Field><Field label="Folder with built files" hint="Serves a static site without a container"><input name="outputDir" placeholder="dist" /></Field><Size /></div></details>
    </Form></Match>
    <Match when={kind() === "folder"}><div><h1>From a folder</h1>{back}</div><Folder where={Where} /></Match>
    <Match when={kind() === "image"}><div><h1>From a Docker image</h1>{back}</div><Form action="service.create" with={{ wait: false }} save="Create and release" done={opened} map={(v) => ({ ...v, name: slug(v.name) })}>
      <Field label="Image"><input name="image" required placeholder="ghcr.io/acme/api:1.4" autofocus onChange={(e) => { const n = e.currentTarget.form!.elements.namedItem("name") as HTMLInputElement; if (!n.value) n.value = slug(e.currentTarget.value.split("/").pop()!.split(/[:@]/)[0]); }} /></Field><Where /><Domain />
      <details><summary>Port and size</summary><div class="form"><Field label="Port"><input name="port" type="number" placeholder="detected" /></Field><Size /></div></details></Form></Match>
    <Match when={kind() === "app"}><div><h1>From the catalogue</h1>{back}</div><Catalogue where={Where} done={opened} /></Match>
    <Match when={kind() === "database"}><div><h1>A database</h1>{back}</div><Form action="database.create" with={{ wait: false }} save="Create database" done={opened} map={(v) => ({ ...v, name: slug(v.name) })}><Field label="Engine"><select name="engine" autofocus><option value="postgres">PostgreSQL</option><option value="mysql">MySQL</option><option value="mariadb">MariaDB</option><option value="redis">Redis</option><option value="mongodb">MongoDB</option></select></Field><Where name="db" /><Field label="Memory limit (MB)"><input name="memoryMb" type="number" min="64" placeholder="256" /></Field></Form></Match>
    <Match when={kind() === "compose"}><div><h1>From a compose file</h1>{back}</div><Form action="compose.deploy" with={{ wait: false }} save="Create and release" done={opened} map={(v) => ({ ...v, name: slug(v.name) })}><Where /><Field label="docker-compose.yml"><textarea name="yaml" required spellcheck={false} placeholder={"services:\n  web:\n    image: nginx\n    ports: [\"80\"]"} /></Field><Domain /></Form></Match>
  </Switch></div>;
}

const Size = () => <div class="two"><Field label="Memory limit (MB)"><input name="memoryMb" type="number" min="16" placeholder="512" /></Field><Field label="Sleep after idle minutes" hint="0 keeps it awake"><input name="sleepAfterMinutes" type="number" min="0" placeholder="0" /></Field></div>;

function Folder(p: { where: (x: { name?: string }) => any }) {
  const [files, setFiles] = createSignal<{ path: string; file: File }[]>([]), [over, setOver] = createSignal(false), [step, setStep] = createSignal(""), Where = p.where;
  let pick!: HTMLInputElement;
  const send = async (e: SubmitEvent) => {
    e.preventDefault(); const v = Object.fromEntries([...new FormData(e.currentTarget as HTMLFormElement)].filter(([, x]) => x)) as Record<string, string>, name = slug(v.name);
    if (demo) return say("The demo cannot take files. On a real server this folder would be live in a few seconds.", true);
    try {
      setStep("Packing"); const { blob, count } = await pack(files()); if (!count) throw new Error("There is nothing to upload in this folder.");
      setStep(`Uploading ${count} files`); const r = await fetch("/api/upload", { method: "PUT", headers: { "content-type": "application/gzip" }, body: blob }); const j = await r.json(); if (!r.ok) throw new Error(j.error);
      setStep("Creating"); if (!services().some((s) => s.name === name && s.project === slug(v.project))) { const c = await act("service.create", { ...v, name, upload: true, deploy: false }, true); if (!c) return; }
      const d = await act("service.deploy", { service: `${slug(v.project)}/${name}`, upload: j.upload, wait: false }); if (d) go(`service/${d.data.deployment.serviceId}/releases`);
    } catch (x) { say((x as Error).message, true); } finally { setStep(""); }
  };
  return <Show when={files().length} fallback={<><div classList={{ drop: true, over: over() }} onDragOver={(e) => { e.preventDefault(); setOver(true); }} onDragLeave={() => setOver(false)} onDrop={async (e) => { e.preventDefault(); setOver(false); setFiles(await dropped(e.dataTransfer!.items)); }}>
      <p>Drop a folder here</p><Btn do={() => pick.click()}>Choose a folder</Btn><input ref={pick} type="file" hidden {...{ webkitdirectory: true }} multiple onChange={(e) => setFiles([...e.currentTarget.files!].map((f) => ({ path: f.webkitRelativePath.split("/").slice(1).join("/") || f.name, file: f })))} />
      <small class="dim">node_modules and .git stay behind</small></div><section class="sect"><p class="dim">The same from a terminal:</p><Snippet text="adj up" /></section></>}>
    <form class="form" onSubmit={send}><p>{files().length.toLocaleString("en")} files ready. <button type="button" class="link" onClick={() => setFiles([])}>Choose another folder</button></p><Where /><Field label="Address" hint="Leave empty for a generated one"><input name="domain" placeholder="app.example.com" /></Field><div class="row"><button class="btn main" disabled={!!step()} aria-busy={!!step()}>{step() || "Upload and release"}</button></div></form></Show>;
}

type Template = { id: string; title: string; slogan: string; category: string; docs?: string; reach?: string[] };
function Catalogue(p: { where: (x: { name?: string }) => any; done: (r: any) => void }) {
  const [q, setQ] = createSignal(""), [picked, setPicked] = createSignal<Template>(), Where = p.where; let t: ReturnType<typeof setTimeout>;
  const [list] = createResource(() => ({ q: q() }), (k) => get<Template[]>("template.search", { query: k.q || undefined, limit: 60 }));
  return <Show when={picked()} fallback={<><input class="search" type="search" autofocus placeholder="What do you need? For example analytics, photos or n8n" aria-label="Search the catalogue" onInput={(e) => { clearTimeout(t); const v = e.currentTarget.value; t = setTimeout(() => setQ(v), 180); }} />
    <Show when={list.latest?.length} fallback={<Empty>{list.loading ? "Searching…" : "Nothing in the catalogue matches. A compose file may still work."}</Empty>}><div class="kinds"><For each={list.latest}>{(x) => <button type="button" onClick={() => setPicked(x)}><b>{x.title}</b><small>{x.slogan}</small></button>}</For></div></Show></>}>
    {(x) => <Form action="template.deploy" with={{ template: x().id, wait: false }} save={`Install ${x().title}`} done={p.done} map={(v) => ({ ...v, name: slug(v.name) })}><div><h2>{x().title}</h2><p class="dim">{x().slogan} <Show when={x().docs}><a href={x().docs} target="_blank" rel="noreferrer">Documentation</a></Show></p></div><Show when={x().reach}><p>Install this only if you trust it: it can control the whole server.<br /><span class="dim">{x().reach!.join("; ")}.</span></p></Show><Where name={x().id} /><Field label="Address" hint="Leave empty for a generated one"><input name="domain" placeholder="app.example.com" /></Field><button type="button" class="link small" onClick={() => setPicked(undefined)}>Back to the catalogue</button></Form>}</Show>;
}
