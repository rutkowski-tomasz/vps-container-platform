// What somebody with limited rights, or somebody else's files and requests, must not be able to do.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { connect } from "node:net";
import { join } from "node:path";
import { app, call, edge, EDGE, Failed, root, sh, until, URL_ } from "./lib";

const T = 120_000;
const fails = async (p: Promise<unknown>) => { try { await p; } catch (e) { return e as Failed; } throw new Error("should have failed"); };
const dir = mkdtempSync(join(process.env.TMPDIR ?? "/tmp", "adj-safety-"));
const names = ["safe/site", "safe/web", "safe/stack", "mine/own", "mine/thief"];
let scoped = "", tokenId = "";

/** Packs files and links ({path: {to: target}}) as they are, and returns the upload's id. */
const pack = async (name: string, files: Record<string, string | { to: string }>) => {
  const at = join(dir, name);
  mkdirSync(at, { recursive: true });
  for (const [p, c] of Object.entries(files)) {
    mkdirSync(join(at, p, ".."), { recursive: true });
    if (typeof c === "string") writeFileSync(join(at, p), c); else if (sh("ln", "-s", c.to, join(at, p)).code) throw new Error("ln failed");
  }
  const tar = Bun.spawnSync(["tar", "-czf", "-", "-C", at, "."]);
  const r = await fetch(`${URL_}/api/upload`, { method: "PUT", headers: { authorization: `Bearer ${root}` }, body: tar.stdout });
  return ((await r.json()) as any).upload as string;
};
const drop = () => Promise.all(names.map((n) => call("service.delete", { service: n, deleteData: true }).catch(() => {})));

/** Sends bytes exactly as written. fetch() would tidy them up. */
const raw = (text: string) => new Promise<string>((done) => {
  const { hostname, port } = new URL(EDGE);
  let got = "";
  const s = connect(Number(port), hostname, () => s.write(text));
  s.on("data", (d) => (got += d));
  s.on("close", () => done(got));
  s.on("error", () => done(got));
  setTimeout(() => s.destroy(), 1500);
});

beforeAll(async () => {
  await drop();
  const t = await call("token.create", { name: "e2e-safety", scope: "write", project: "mine", askAbove: false });
  scoped = t.data.token; tokenId = t.data.id;
  await call("service.create", { name: "web", project: "safe", upload: true, domain: "safe-web.localhost", env: { KEY: "private" } });
  await call("service.deploy", { service: "safe/web", upload: await pack("app", app("one")) });
}, T);
afterAll(async () => { await drop(); await call("token.revoke", { id: tokenId }).catch(() => {}); }, T);

test("links in somebody's files do not lead to the server's files", async () => {
  writeFileSync(join(dir, "secret"), "host-secret");
  await call("service.create", { name: "site", project: "safe", upload: true, domain: "safe-site.localhost" });
  const ok = await pack("site", { "index.html": "hello", "inside.html": { to: "index.html" }, "sub/leak.txt": { to: join(dir, "secret") }, "sub/all": { to: dir } });
  await call("service.deploy", { service: "safe/site", upload: ok });
  expect(await (await edge("safe-site.localhost", "/inside.html")).text()).toContain("hello");
  for (const p of ["/sub/leak.txt", "/sub/all/secret"]) expect(await (await edge("safe-site.localhost", p)).text()).not.toContain("host-secret");
  // The same through the files that say how to build, through the folder to build from, and through what a build writes.
  const manifest = await pack("root", { "index.html": "x", "package.json": { to: join(dir, "secret") } });
  expect((await fails(call("service.deploy", { service: "safe/site", upload: manifest }))).message).toContain("leads out");
  await call("service.update", { service: "safe/site", path: "app", apply: false });
  expect((await fails(call("service.deploy", { service: "safe/site", upload: await pack("sub", { app: { to: dir } }) }))).message).toContain("leads out");
  await call("service.update", { service: "safe/site", path: "", outputDir: "out", dockerfile: "Dockerfile", apply: false });
  const output = await pack("out", { Dockerfile: `FROM busybox\nRUN mkdir /x && ln -s ${dir} /x/out\nFROM scratch\nCOPY --from=0 /x/ /\n` });
  await call("service.deploy", { service: "safe/site", upload: output }).catch(() => {});
  expect(await (await edge("safe-site.localhost", "/secret")).text()).not.toContain("host-secret");
}, T);

test("clients cannot choose the address an app sees", async () => {
  const lie = { "x-forwarded-for": "1.2.3.4", "x-real-ip": "1.2.3.4", forwarded: "for=1.2.3.4;proto=https", "x-forwarded-proto": "https", "x-forwarded-host": "bank.example", "x-forwarded-port": "443", "x-forwarded-prefix": "/evil" };
  const seen = (await (await edge("safe-web.localhost", "/headers", { headers: lie })).json()) as Record<string, string>;
  expect(JSON.stringify(seen)).not.toMatch(/1\.2\.3\.4|bank\.example|evil/);
  expect(seen["x-forwarded-proto"]).toBe("http");
  expect(seen["x-forwarded-host"]).toBe("safe-web.localhost");
});

test("two requests cannot hide in one", async () => {
  const hidden = "GET /env?k=KEY HTTP/1.1\r\nHost: safe-web.localhost\r\n\r\n";
  const post = (headers: string, body: string) => raw(`POST /echo HTTP/1.1\r\nHost: safe-web.localhost\r\n${headers}\r\n\r\n${body}`);
  // Refused, or read one way only: then the rest is a second request of the same client, which it may send anyway.
  expect(await post(`Content-Length: ${5 + hidden.length}\r\nTransfer-Encoding: chunked`, `0\r\n\r\n${hidden}`)).toMatch(/^HTTP\/1\.1 (400|200)/);
  expect(await post("Content-Length: 3\r\nContent-Length: 30", `abc${hidden}`)).toMatch(/^HTTP\/1\.1 400/);
  expect(await post("Transfer-Encoding: xchunked", "0\r\n\r\n")).toMatch(/^HTTP\/1\.1 (400|501)/);
  expect(await raw("GET / HTTP/1.1\r\nHost: safe-web.localhost\r\nHost: other.localhost\r\n\r\n")).toMatch(/^HTTP\/1\.1 400/);
  expect(await raw("GET / HTTP/1.1\r\nHost : safe-web.localhost\r\n\r\n")).toMatch(/^HTTP\/1\.1 400/);
}, T);

test("a password on a path covers every spelling of it", async () => {
  await call("domain.add", { service: "safe/web", host: "safe-web.localhost", path: "/private", basicAuth: "me:secret" });
  await until("the password", async () => (await edge("safe-web.localhost", "/private")).status === 401);
  for (const p of ["/private", "//private", "/private/", "/x/../private", "/%70rivate", "/./private"])
    expect(`${p} ${(await raw(`GET ${p} HTTP/1.1\r\nHost: safe-web.localhost\r\nConnection: close\r\n\r\n`)).slice(9, 12)}`).toBe(`${p} 401`);
  expect((await edge("safe-web.localhost", "/private", { headers: { authorization: "Basic " + btoa("me:secret") } })).status).toBe(200);
}, T);

test("a token for one project stays in it", async () => {
  const mine = { token: scoped };
  const create = (o: object) => call("service.create", { name: "thief", project: "mine", image: "traefik/whoami:latest", domain: "none", ...o }, mine);
  expect((await fails(create({ env: { STOLEN: "${{safe/web.KEY}}" } }))).message).toContain("another project");
  expect((await fails(create({ domain: "safe-web.localhost" }))).message).toContain("already belongs");
  expect((await fails(create({ image: "adj/safe-web:latest" }))).status).toBe(403);
  expect((await fails(create({ project: "safe" }))).status).toBe(403);
  await call("service.create", { name: "own", project: "mine", image: "traefik/whoami:latest", domain: "own.localhost" }, mine);
  // A path below somebody else's hostname would receive their visitors' cookies.
  expect((await fails(call("domain.add", { service: "mine/own", host: "safe-web.localhost", path: "/login" }, mine))).message).toContain("another project");
  expect((await fails(call("service.update", { service: "mine/own", env: { X: "${{ safe/web.KEY }}" } }, mine))).status).toBe(403);
  expect((await fails(call("service.logs", { service: "safe/web" }, mine))).status).toBe(403);
  for (const a of ["overview", "briefing"]) expect((await call(a, {}, mine)).text).not.toMatch(/safe\/|\bweb\b/);
  for (const say of ["what changed", "how much do we spend", "any advice"]) expect((await call("ask", { text: say }, mine)).text).not.toMatch(/safe\//);
}, T);

test("a health check stays with its container", async () => {
  expect((await fails(call("service.update", { service: "mine/own", healthPath: "@127.0.0.1:7700/healthz" }))).message).toContain("slash");
});

test("a stack cannot read the environment of Adjutant itself", async () => {
  const yaml = "services:\n  show:\n    image: busybox\n    command: ['sh', '-c', 'echo seen-$$SEEN; sleep 1000']\n    environment:\n      SEEN: ${ADJ_DATA:-none}${DOTNET_ROOT:-none}\n";
  await call("compose.deploy", { name: "stack", project: "safe", yaml });
  const out = await until("its output", async () => { const t = (await call("service.logs", { service: "safe/stack" })).text; return t.includes("seen-") && t; });
  expect(out).toContain("seen-nonenone");
}, T);
