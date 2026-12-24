// Builds from git, webhooks and pull request previews, against a local git server.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { createHmac } from "node:crypto";
import { app, call, edge, sh, until, URL_ } from "./lib";

const T = 120_000;
const dir = `${process.env.TMPDIR ?? "/tmp"}/adj-git-${crypto.randomUUID()}`;
const repo = `${dir}/work`, bare = `${dir}/srv/app.git`;
const git = (...a: string[]) => { const r = sh("git", "-C", repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", ...a); if (r.code) throw new Error(r.err); return r.out; };
let server: ReturnType<typeof Bun.serve>, url = "", secret = "", id = "";

const commit = async (files: Record<string, string>, message: string) => {
  for (const [p, c] of Object.entries(files)) await Bun.write(`${repo}/${p}`, c);
  git("add", "-A"); git("commit", "-qm", message); git("push", "-q", "origin", "HEAD"); sh("git", "-C", bare, "update-server-info");
  return git("rev-parse", "HEAD");
};

beforeAll(async () => {
  sh("mkdir", "-p", repo, `${dir}/srv`); sh("git", "init", "-q", "--bare", "-b", "main", bare); sh("git", "init", "-q", "-b", "main", repo); git("remote", "add", "origin", bare);
  // git http-backend through CGI: the smart protocol, as real hosts speak it. The token check mirrors a private repository.
  server = Bun.serve({ port: 0, async fetch(q) {
    const u = new URL(q.url);
    if (u.pathname.startsWith("/private/") && q.headers.get("authorization") !== "Basic " + btoa("x-access-token:sesame")) return new Response("no", { status: 401, headers: { "www-authenticate": "Basic" } });
    const p = Bun.spawn(["git", "http-backend"], { stdin: new Uint8Array(await q.arrayBuffer()), stdout: "pipe", env: { ...process.env, GIT_PROJECT_ROOT: `${dir}/srv`, GIT_HTTP_EXPORT_ALL: "1", PATH_INFO: u.pathname.replace("/private", ""), QUERY_STRING: u.search.slice(1), REQUEST_METHOD: q.method, CONTENT_TYPE: q.headers.get("content-type") ?? "", GIT_PROTOCOL: q.headers.get("git-protocol") ?? "", HTTP_CONTENT_ENCODING: q.headers.get("content-encoding") ?? "" } });
    const out = new Uint8Array(await new Response(p.stdout).arrayBuffer());
    const text = new TextDecoder("latin1").decode(out), cut = text.indexOf("\r\n\r\n"), headers = new Headers();
    let status = 200;
    for (const l of text.slice(0, cut).split("\r\n")) { const [k, v] = [l.slice(0, l.indexOf(":")), l.slice(l.indexOf(":") + 1).trim()]; if (k === "Status") status = parseInt(v); else headers.set(k, v); }
    return new Response(out.slice(cut + 4), { status, headers });
  } });
  url = `http://127.0.0.1:${server.port}/app.git`;
  await call("service.delete", { service: "git/app", deleteData: true }).catch(() => {});
  await call("service.delete", { service: "git/private", deleteData: true }).catch(() => {});
  await commit({ ...app("first"), "docs/readme.md": "hi" }, "first version");
}, T);
afterAll(async () => { for (const s of ["app", "private"]) await call("service.delete", { service: "git/" + s, deleteData: true }).catch(() => {}); server.stop(true); sh("rm", "-rf", dir); }, T);

const push = (body: object, opts: { event?: string; sign?: string; headers?: Record<string, string> } = {}) => {
  const raw = JSON.stringify(body);
  return fetch(`${URL_}/hooks/${id}`, { method: "POST", body: raw, headers: { "content-type": "application/json", "x-github-event": opts.event ?? "push", "x-hub-signature-256": "sha256=" + createHmac("sha256", opts.sign ?? secret).update(raw).digest("hex"), ...opts.headers } });
};
const event = (after: string, message: string, files: string[], ref = "refs/heads/main") => ({ ref, after, head_commit: { message }, pusher: { name: "ada" }, repository: { default_branch: "main" }, commits: [{ message, modified: files, added: [], removed: [] }] });
const releases = async () => (await call("deployment.list", { service: "git/app" })).data as any[];

test("clones, builds and names the commit", async () => {
  const r = await call("service.create", { name: "app", project: "git", repo: url, domain: "app.git.localhost" });
  expect(r.text).toContain("live");
  expect(await (await edge("app.git.localhost")).text()).toBe("first");
  const [d] = await releases();
  expect(d.commitMessage).toBe("first version");
  const s = (await call("service.get", { service: "git/app" })).data;
  secret = s.webhookSecret; id = s.id;
  expect(secret.length).toBeGreaterThan(20);
}, T);

test("a private repository needs its stored credential", async () => {
  const p = url.replace("/app.git", "/private/app.git");
  await expect(call("service.create", { name: "private", project: "git", repo: p, domain: "none" })).rejects.toThrow(/Clone failed/);
  // A credential goes to the host it was stored for and nowhere else.
  await call("secret.set", { name: "e2e-git", value: "sesame", host: "git.example.com" });
  await call("service.update", { service: "git/private", credential: "e2e-git", apply: false });
  await expect(call("service.deploy", { service: "git/private" })).rejects.toThrow(/only sent to git.example.com/);
  await call("secret.set", { name: "e2e-git", value: "sesame", host: "127.0.0.1" });
  expect((await call("service.deploy", { service: "git/private" })).text).toContain("live");
  await call("secret.set", { name: "e2e-git", value: "" });
}, T);

test("webhooks: only genuine, relevant pushes start a release", async () => {
  const before = (await releases()).length;
  const sha = await commit(app("second"), "second version");
  expect((await push(event(sha, "x", ["server.js"]), { sign: "wrong" })).status).toBe(401);
  expect((await fetch(`${URL_}/hooks/${id}`, { method: "POST", body: "{}" })).status).toBe(401);
  expect((await fetch(`${URL_}/hooks/svc_nope`, { method: "POST", body: "{}" })).status).toBe(401);
  expect(await (await push({ zen: "x" }, { event: "ping" })).text()).toContain("Connected");
  expect(await (await push(event(sha, "x", ["server.js"], "refs/heads/other"))).text()).toContain("follows main");
  expect(await (await push(event(sha, "wip [skip ci]", ["server.js"]))).text()).toContain("Skipped");
  expect(await (await push(event("0".repeat(40), "", []))).text()).toContain("deleted");
  expect((await releases()).length).toBe(before);

  expect((await push(event(sha, "second version", ["server.js"]))).status).toBe(202);
  await until("the push to go live", async () => (await (await edge("app.git.localhost")).text()) === "second", 60);
  const d = (await releases()).sort((a, b) => b.number - a.number)[0];
  expect([d.by.name, d.commit]).toEqual(["ada", sha]);

  // GitLab proves itself with a shared token instead of a signature
  const third = await commit(app("third"), "third version");
  const gl = await fetch(`${URL_}/hooks/${id}`, { method: "POST", headers: { "x-gitlab-event": "Push Hook", "x-gitlab-token": secret }, body: JSON.stringify({ ref: "refs/heads/main", after: third, user_name: "grace", project: { default_branch: "main" }, commits: [{ message: "third version", modified: ["server.js"] }] }) });
  expect(gl.status).toBe(202);
  await until("the GitLab push to go live", async () => (await (await edge("app.git.localhost")).text()) === "third", 60);
}, T);

test("a monorepo service ignores pushes outside its folder", async () => {
  await call("service.update", { service: "git/app", path: "docs", apply: false });
  expect(await (await push(event("a".repeat(40), "x", ["server.js"]))).text()).toContain("Nothing under docs changed");
  await call("service.update", { service: "git/app", path: "", apply: false });
}, T);

test("pull requests get a preview, forks do not, and closing removes it", async () => {
  await call("service.update", { service: "git/app", previews: true, apply: false });
  git("checkout", "-q", "-b", "feature");
  const sha = await commit(app("preview"), "try something");
  const pr = (action: string, from = "me/app") => ({ action, number: 7, pull_request: { title: "Try something", head: { ref: "feature", sha, repo: { full_name: from } }, base: { repo: { full_name: "me/app" } } } });
  expect(await (await push(pr("opened", "stranger/app"), { event: "pull_request" })).text()).toContain("forks");
  expect((await push(pr("opened"), { event: "pull_request" })).status).toBe(202);
  const s = await until("the preview", async () => (await call("service.list", { project: "git" })).data.find((x: any) => x.name === "app-pr-7" && x.state === "running"), 60);
  const host = s.domains[0].host;
  expect(await (await edge(host)).text()).toBe("preview");
  expect(await (await edge("app.git.localhost")).text()).toBe("third");
  expect((await push(pr("closed"), { event: "pull_request" })).status).toBe(202);
  await until("the preview to go", async () => !(await call("service.list", { project: "git" })).data.some((x: any) => x.name === "app-pr-7"));
  await until("its address to go", async () => (await edge(host)).status === 404);
}, T);
