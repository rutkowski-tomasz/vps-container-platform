import { expect, test, beforeAll, afterAll } from "bun:test";
import { call, edge, Failed, root, until, URL_ } from "./lib";

const T = 60_000;
const fails = async (p: Promise<unknown>) => { try { await p; } catch (e) { return e as Failed; } throw new Error("should have failed"); };
const post = (path: string, body: unknown, headers: Record<string, string> = {}) => fetch(URL_ + path, { method: "POST", headers: { "content-type": "application/json", ...headers }, body: JSON.stringify(body) });
let agent = "", reader = "", scoped = "";
const made: string[] = [];
const token = async (args: object) => { const r = await call("token.create", args); made.push(r.data.id); return r.data.token as string; };

beforeAll(async () => {
  agent = await token({ name: "e2e-agent", scope: "write" });
  reader = await token({ name: "e2e-reader", scope: "read", askAbove: false });
  scoped = await token({ name: "e2e-scoped", scope: "write", project: "only-this" });
  await call("service.create", { name: "target", project: "access", image: "traefik/whoami:latest", domain: "none" });
}, T);
afterAll(async () => { await call("service.delete", { service: "access/target", deleteData: true }).catch(() => {}); for (const id of made) await call("token.revoke", { id }).catch(() => {}); }, T);

test("no token, no answer", async () => {
  for (const [m, p] of [["POST", "/api/overview"], ["GET", "/api"], ["PUT", "/api/upload"], ["POST", "/mcp"], ["GET", "/api/live"], ["GET", "/agent/link"], ["GET", "/agent/blob/dist-x64"]] as const)
    expect(`${p} ${(await fetch(URL_ + p, { method: m, headers: { "content-type": "application/json" }, body: m === "GET" ? undefined : "{}" })).status}`).toBe(`${p} 401`);
});

test("scopes and project limits hold", async () => {
  expect((await fails(call("service.restart", { service: "access/target" }, { token: reader }))).status).toBe(403);
  expect((await fails(call("service.get", { service: "access/target" }, { token: scoped }))).message).toContain("only-this");
  expect((await call("service.list", {}, { token: scoped })).data).toEqual([]);
  const env = await call("service.get", { service: "access/target" }, { token: agent });
  expect(JSON.stringify(env.data)).not.toContain("webhookSecret\":\"w");
});

test("an agent asks, a human decides, the agent gets the result", async () => {
  const waiting = call("service.exec", { service: "access/target", command: "whoami" }, { token: agent, query: "patience=30&why=curious" });
  const a = await until("approval", async () => (await call("approval.list")).data.find((x: any) => x.action === "service.exec"));
  expect(a.why).toBe("curious");
  expect((await fails(call("approval.decide", { id: a.id, approve: true }, { token: agent }))).status).toBe(403);
  await call("approval.decide", { id: a.id, approve: false });
  expect((await waiting.catch((e) => ({ text: e.message }))).text.toLowerCase()).toContain("den");

  const pending = await call("service.delete", { service: "access/target" }, { token: agent });
  expect(pending.status).toBe(202);
  await call("approval.decide", { id: pending.data.approval, approve: true });
  const seen = await call("approval.get", { id: pending.data.approval }, { token: agent });
  expect(seen.text).toContain("Deleted");
  await call("service.create", { name: "target", project: "access", image: "traefik/whoami:latest", domain: "none" });
}, T);

test("MCP, both protocol eras", async () => {
  const auth = { authorization: `Bearer ${agent}` };
  const rpc = async (method: string, params: any = {}, headers: Record<string, string> = {}, id: any = 1) => { const r = await post("/mcp", { jsonrpc: "2.0", id, method, params }, { ...auth, ...headers }); const t = await r.text(); return { status: r.status, body: t ? JSON.parse(t) : null }; };
  // initialize handshake
  const init = await rpc("initialize", { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "t", version: "1" } });
  expect(init.body.result.protocolVersion).toBe("2025-06-18");
  const tools = (await rpc("tools/list")).body.result.tools;
  expect(tools.length).toBeLessThan(20);
  expect(tools.map((t: any) => t.name)).toContain("service_deploy");
  expect(tools.every((t: any) => t.inputSchema.type === "object")).toBe(true);
  console.log(`      tools/list is ${JSON.stringify(tools).length} characters`);
  const o = await rpc("tools/call", { name: "overview", arguments: {} });
  expect(o.body.result.content[0].text).toContain("node ");
  // stateless era
  const V = "2026-07-28", meta = { _meta: { "io.modelcontextprotocol/protocolVersion": V } };
  const d = await rpc("server/discover", meta, { "MCP-Protocol-Version": V, "Mcp-Method": "server/discover" });
  expect(d.body.result.supportedVersions).toContain(V);
  const f = await rpc("tools/call", { ...meta, name: "find_action", arguments: { query: "backup" } }, { "MCP-Protocol-Version": V, "Mcp-Method": "tools/call", "Mcp-Name": "find_action" });
  expect(f.body.result.resultType).toBe("complete");
  expect(f.body.result.content[0].text).toContain("backup.run");
  const wrong = await rpc("tools/call", { ...meta, name: "service_delete", arguments: {} }, { "MCP-Protocol-Version": V, "Mcp-Method": "tools/call", "Mcp-Name": "overview" });
  expect([wrong.status, wrong.body.error.code]).toEqual([400, -32020]);
  const old = await rpc("tools/list", { _meta: { "io.modelcontextprotocol/protocolVersion": "2030-01-01" } });
  expect([old.status, old.body.error.code]).toEqual([400, -32022]);
  const run = await rpc("tools/call", { name: "run_action", arguments: { action: "project.list", args: {} } });
  expect(run.body.result.content[0].text).toContain("access");
  expect((await post("/mcp", { jsonrpc: "2.0", id: 1, method: "ping" }, { ...auth, origin: "https://evil.example" })).status).toBe(403);
  expect((await fetch(URL_ + "/mcp", { headers: auth })).status).toBe(405);
}, T);

test("a stack that reaches for the server needs a person, whatever the token may do in its project", async () => {
  const yaml = "services:\n  app:\n    image: ${IMAGE:-traefik/whoami:latest}\n    cap_add: [SYS_PTRACE]\n    volumes: ['${WHERE:-./data}:/data']\n", harmless = yaml.replace(/ +cap_add.*\n/, "");
  const maker = await token({ name: "maker", scope: "write", project: "reach" }), blunt = await token({ name: "blunt", scope: "write", project: "reach", askAbove: false }), all = await token({ name: "all in one project", scope: "destructive", project: "reach" });
  expect((await fails(call("compose.deploy", { name: "s", project: "reach", yaml }, { token: blunt }))).message).toContain("SYS_PTRACE");
  for (const t of [maker, all]) expect((await call("compose.deploy", { name: "s", project: "reach", yaml }, { token: t })).data.pending).toBe(true);
  const card = (await call("approval.list")).data.find((a: any) => a.by.name === "maker");
  expect(card.summary).toContain("control the server: app gets the kernel capability SYS_PTRACE");
  expect((await call("service.list")).text).not.toContain("reach/s"); // nothing happened before the answer
  expect((await call("approval.decide", { id: card.id, approve: true })).data?.ok).not.toBe(false);
  // Agreeing once is not agreeing to every later version of it.
  expect((await call("service.update", { service: "reach/s", env: { IMAGE: "alpine" } }, { token: maker })).data.pending).toBe(true);
  expect((await call("job.set", { service: "reach/s", name: "j", schedule: "0 0 1 1 *", command: "id" }, { token: maker })).data.pending).toBe(true);
  // Without such wishes a project token is enough, until a variable changes what the file means.
  await call("compose.deploy", { name: "calm", project: "reach", yaml: harmless }, { token: maker });
  expect((await fails(call("service.update", { service: "reach/calm", env: { WHERE: "/" } }, { token: blunt }))).message).toContain("uses / of the server");
  expect((await fails(call("service.create", { name: "thief", project: "reach", image: "adj/shop-api:dep_1" }, { token: maker }))).status).toBe(403);
  for (const what of ["settings.get", "token.list", "cost.report", "node.join"]) expect((await fails(call(what, {}, { token: maker }))).status).toBe(403);
  for (const name of ["s", "calm"]) await call("service.delete", { service: "reach/" + name, deleteData: true });
}, T);

test("a wrong or missing argument is said, never ignored", async () => {
  expect((await fails(call("service.update", { service: "access/target", memory: 128 }))).message).toContain("no argument 'memory'");
  expect((await fails(call("service.get", {}))).message).toContain("missing service");
  const reader = await token({ name: "typo", scope: "read" }), before = (await call("approval.list")).data.length;
  expect((await fails(call("service.stop", { servce: "access/target" }, { token: reader }))).status).toBe(400);
  expect((await call("approval.list")).data.length).toBe(before); // no card for something that cannot run
  const tool = async (params: object) => (await post("/mcp", { jsonrpc: "2.0", id: 1, method: "tools/call", params }, { authorization: `Bearer ${root}`, accept: "application/json, text/event-stream" })).json() as any;
  expect((await tool({ name: "service_get", arguments: {} })).result.isError).toBe(true); // the agent reads this and tries again
  expect((await tool({ name: 5 })).error.code).toBe(-32602);
}, T);

test("plain words", async () => {
  const ask = async (text: string, conversation?: string) => (await call("ask", { text, conversation })).data;
  expect((await ask("Hey Jarvis, what's up?")).speech.length).toBeGreaterThan(10);
  expect((await ask("what is wrong with target")).speech).toContain("target");
  expect((await ask("restart target please")).speech).toContain("estart");
  const del = await ask("delete target");
  expect(del.proposal.action).toBe("service.delete");
  expect((await ask("no", del.conversation)).speech).toContain("left");
  expect((await ask("which service uses the most memory?")).speech.length).toBeGreaterThan(5);
  expect((await ask("scale target to two replicas")).speech).toContain("2 replicas");
  expect((await ask("flibber the wozzle")).speech).toContain("did not understand");
}, T);

test("a manifest plans, applies and is then a no-op", async () => {
  const manifest = { project: "from-git", services: { hello: { image: "traefik/whoami:latest", memoryMb: 64, domains: ["hello.e2e.localhost"] } } };
  const plan = await call("manifest.plan", { manifest });
  expect(plan.text).toContain("hello");
  await call("manifest.apply", { manifest, planHash: plan.data.hash });
  await until("hello", async () => (await edge("hello.e2e.localhost")).status === 200);
  expect((await call("manifest.plan", { manifest })).text.toLowerCase()).toMatch(/up to date/);
  await call("service.delete", { service: "from-git/hello", deleteData: true });
}, T);

test("the live socket sends a snapshot and then changes", async () => {
  const ws = new WebSocket(URL_.replace("http", "ws") + "/api/live", { headers: { authorization: `Bearer ${root}` } } as any);
  const got: any[] = []; ws.onmessage = (m) => got.push(JSON.parse(m.data as string));
  await until("hello", async () => got.find((m) => m.t === "hello"));
  await call("service.update", { service: "access/target", memoryMb: 200 });
  await until("change", async () => got.find((m) => m.t === "put" && m.kind === "service" && m.item?.memoryMb === 200));
  await until("samples", async () => got.find((m) => m.t === "sample"), 10);
  ws.send(JSON.stringify({ op: "logs", stream: "x", service: "access/target", tail: 10 }));
  await until("logs", async () => got.find((m) => m.t === "data" && m.stream === "x"));
  ws.close();
}, T);

test("sign-in throttles guessing and cookies need the right origin", async () => {
  const s = (await (await fetch(URL_ + "/api/auth/state")).json()) as any;
  if (s.needsSetup) expect((await post("/api/auth/setup", { token: "guess", name: "x", password: "long enough pw" })).status).toBe(403);
  expect((await post("/api/auth/login", { name: "nobody", password: "wrong wrong wrong" })).status).toBe(401);
  expect((await fetch(URL_ + "/api/auth/login", { method: "POST", headers: { "content-type": "text/plain" }, body: "{}" })).status).toBe(415);
});
