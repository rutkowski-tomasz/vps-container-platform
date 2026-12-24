// What happens to running apps, half-finished releases and open questions when the control plane goes away.
// Run alone: it restarts the server under test through $ADJ_RESTART.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { app, call, edge, sh, until, upload, URL_ } from "./lib";

const T = 120_000;
/** Not the blocking kind: the load in this process has to go on meanwhile. */
const ctl = async (cmd: string) => { const p = Bun.spawn([process.env.ADJ_RESTART!, cmd], { stdout: "ignore", stderr: "inherit" }); if (await p.exited) throw new Error(`${cmd} failed`); };
const drop = (s: string) => call("service.delete", { service: "rst/" + s, deleteData: true }).catch(() => {});
const ids = (id: string) => sh("docker", "ps", "-q", "--no-trunc", "--filter", `label=adj.svc=${id}`).out.split("\n").filter(Boolean).sort();

beforeAll(async () => { await Promise.all(["web", "nap", "slow", "db", "files", "doze"].map(drop)); }, T);
afterAll(async () => { await Promise.all(["web", "nap", "slow", "db", "files", "doze"].map(drop)); }, T);

test("apps keep running, state is kept, and nothing is recreated", async () => {
  await call("service.create", { name: "web", project: "rst", image: "traefik/whoami", port: 80, replicas: 2, domain: "web.rst.localhost", publishPorts: { "18080": 80 }, env: { API_TOKEN: "s3cret" } }).catch(async e => {
    // Two replicas cannot share one host port, and saying so is the right answer.
    expect(e.message).toMatch(/port/i);
    await drop("web");
    await call("service.create", { name: "web", project: "rst", image: "traefik/whoami", port: 80, replicas: 2, domain: "web.rst.localhost", env: { API_TOKEN: "s3cret" } });
  });
  await call("database.create", { engine: "redis", name: "db", project: "rst" });
  const web = (await call("service.get", { service: "rst/web" })).data, db = (await call("service.get", { service: "rst/db" })).data;
  const before = { web: ids(web.id), db: ids(db.id) };
  expect(before.web.length).toBe(2);

  // The containers themselves must answer throughout, whoever proxies to them.
  const ip = sh("docker", "inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", before.web[0]).out;
  let direct = { ok: 0, bad: 0 }, stop = false;
  const load = (async () => { while (!stop) { try { (await fetch(`http://${ip}/`)).ok ? direct.ok++ : direct.bad++; } catch { direct.bad++; } await Bun.sleep(5); } })();
  await ctl("restart");
  await until("the edge", async () => (await edge("web.rst.localhost")).status === 200, 15);
  await ctl("kill"); await ctl("start"); // and without a goodbye
  const t0 = performance.now();
  await until("the edge", async () => (await edge("web.rst.localhost")).status === 200, 15);
  console.log(`      serving again ${(performance.now() - t0).toFixed(0)} ms after a kill -9 and start`);
  await until("the service to be seen", async () => (await call("service.get", { service: "rst/web" })).data.state === "running");
  stop = true; await load;
  expect(direct.bad).toBe(0);
  expect(direct.ok).toBeGreaterThan(20);
  expect({ web: ids(web.id), db: ids(db.id) }).toEqual(before);
  expect((await call("service.get", { service: "rst/web" })).data.activeDeployment).toBe(web.activeDeployment);
  expect(JSON.stringify((await call("service.get", { service: "rst/web" })).data.env)).toContain("API_TOKEN");
}, T);

test("stopping in the middle of a copy lets go of everything first; a restore is brought to its end", async () => {
  const paused = () => sh("docker", "ps", "-q", "--filter", "status=paused").out, tools = () => sh("docker", "ps", "-aq", "--filter", "label=adj.tool").out;
  await call("service.create", { name: "files", project: "rst", image: "busybox", command: "sleep 100000", volumes: { files: "/files" } });
  const run = async (command: string) => (await call("service.exec", { service: "rst/files", command })).data.output.trim();
  const id = (await call("service.get", { service: "rst/files" })).data.id;
  await until("it", async () => (await run("mkdir -p /files/many && cd /files/many && seq 100000 | split -l 1 -a 5 - n && ls | wc -l")) === "100000", 60);
  const good = (await call("backup.run", { service: "rst/files" })).data;

  const backup = call("backup.run", { service: "rst/files" }).catch(() => {});
  await until("it to stand still", async () => paused() !== "", 30);
  await ctl("stop");
  expect({ paused: paused(), tools: tools() }).toEqual({ paused: "", tools: "" }); // before anybody comes back to clean up
  expect(ids(id).length).toBe(1);
  await ctl("start"); await backup;

  await until("it", async () => (await run("rm -r /files/many; echo up")) === "up", 40);
  const restore = call("backup.restore", { service: "rst/files", backup: good.id }).catch(() => {});
  await until("the restore", async () => sh("docker", "ps", "-q", "--filter", "label=adj.tool=rw").out !== "", 60);
  await ctl("kill"); await restore;
  expect(ids(id)).toEqual([]);
  await ctl("start");
  await until("it", async () => (await run("ls /files/many | wc -l")) === "100000", 60);
  expect(tools()).toBe("");
}, T);

test("what an interrupted backup left frozen continues", async () => {
  const { id } = (await call("service.get", { service: "rst/web" })).data, [c] = ids(id);
  expect(sh("docker", "pause", c!).code).toBe(0);
  await ctl("restart");
  await until("it to continue", async () => sh("docker", "inspect", "-f", "{{.State.Status}}", c!).out === "running", 15);
  expect(ids(id)).toContain(c!);
}, T);

test("a sleeping service still wakes after a restart", async () => {
  await call("service.create", { name: "nap", project: "rst", image: "traefik/whoami", port: 80, domain: "nap.rst.localhost", sleepAfterMinutes: 0.05 });
  const id = (await call("service.get", { service: "rst/nap" })).data.id;
  await until("it to sleep", async () => (await call("service.get", { service: "rst/nap" })).data.state === "asleep", 40);
  await ctl("restart");
  await Bun.sleep(1500);
  expect(ids(id)).toEqual([]); // a restart is no reason to wake anything
  const t0 = performance.now();
  expect((await edge("nap.rst.localhost")).status).toBe(200);
  expect(performance.now() - t0).toBeLessThan(5000);
}, T);

test("a release interrupted while building starts over; one interrupted while rolling finishes", async () => {
  const slowBuild = { ...app("one"), "Dockerfile": "FROM node:22-alpine\nWORKDIR /a\nCOPY . .\nRUN sleep 4\nCMD [\"node\",\"server.js\"]\n" };
  await call("service.create", { name: "slow", project: "rst", upload: true, deploy: false, port: 3000, env: { PORT: "3000" }, domain: "slow.rst.localhost" });
  await call("service.deploy", { service: "rst/slow", upload: await upload(slowBuild), wait: false });
  await until("the build to start", async () => (await call("deployment.list", { service: "rst/slow" })).data[0]?.status === "building");
  await ctl("kill"); await ctl("start");
  await until("the first release", async () => { const d = (await call("deployment.list", { service: "rst/slow" })).data[0]; if (d.status === "failed") throw new Error(d.error); return d.status === "live"; }, 60);
  expect(await (await edge("slow.rst.localhost")).text()).toBe("one");

  // Now one that needs a few seconds before it is healthy.
  await call("service.deploy", { service: "rst/slow", upload: await upload({ ...app("two"), "server.js": `setTimeout(() => { ${app("two")["server.js"]} }, 4000);` }), wait: false });
  await until("the rollout", async () => (await call("deployment.list", { service: "rst/slow" })).data.some((d: any) => d.number === 2 && d.status === "rolling"), 60);
  await ctl("kill"); await ctl("start");
  await until("the edge", async () => (await (await edge("slow.rst.localhost")).text()) === "one", 10);
  await until("the second release", async () => (await call("deployment.list", { service: "rst/slow" })).data.find((d: any) => d.number === 2)?.status === "live", 60);
  expect(await (await edge("slow.rst.localhost")).text()).toBe("two");
  const id = (await call("service.get", { service: "rst/slow" })).data.id;
  await until("leftovers to go", async () => sh("docker", "ps", "-aq", "--filter", `label=adj.svc=${id}`).out.split("\n").length === 1);
}, T);

test("an approval can be given after a restart, and runs exactly what was asked", async () => {
  const t = (await call("token.create", { name: "rst-agent", scope: "read", askAbove: true })).data;
  const ask = (args: object) => call("service.update", args, { token: t.token });
  const a = (await ask({ service: "rst/web", env: { API_TOKEN: "rotated-value" } })).data;
  const b = (await ask({ service: "rst/web", env: { API_TOKEN: "another-value" } })).data;
  expect(a.pending).toBe(true);
  expect(a.approval).not.toBe(b.approval); // same action, different secret: not the same question
  const shown = JSON.stringify((await call("approval.list")).data);
  expect(shown).not.toContain("rotated-value");
  expect(shown).toContain("API_TOKEN");
  await ctl("restart");
  expect((await call("approval.list")).data.map((x: any) => x.id)).toEqual(expect.arrayContaining([a.approval, b.approval]));
  await call("approval.decide", { id: a.approval, approve: true });
  const c = ids((await call("service.get", { service: "rst/web" })).data.id)[0];
  expect(sh("docker", "inspect", "-f", "{{json .Config.Env}}", c).out).toContain("API_TOKEN=rotated-value");
  expect((await call("approval.get", { id: a.approval }, { token: t.token })).data.status).toBe("approved");
  await call("token.revoke", { id: t.id });
  await expect(call("approval.decide", { id: b.approval, approve: true })).rejects.toThrow(/revoked/);
  await expect(call("approval.decide", { id: b.approval, approve: true })).rejects.toThrow(/already/);
}, T);

test("agents talking to a stateless MCP endpoint do not notice a restart", async () => {
  const list = async () => ((await (await fetch(`${URL_}/mcp`, { method: "POST", headers: { "content-type": "application/json", accept: "application/json, text/event-stream", authorization: `Bearer ${(await import("./lib")).root}`, "mcp-protocol-version": "2025-06-18" }, body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" }) })).json()) as any).result.tools.length;
  const n = await list();
  await ctl("restart");
  expect(await list()).toBe(n);
}, T);

test("a stack goes to sleep as a whole, and a visitor wakes it without running its one-shots again", async () => {
  const yaml = `services:
  init:
    image: alpine:3.22
    restart: "no"
    command: ["sh", "-c", "echo ran >> /data/init"]
    volumes: ["data:/data"]
  db:
    image: alpine:3.22
    command: ["sh", "-c", "trap 'exit 0' TERM; rm -f /tmp/ok; sleep 2; touch /tmp/ok; while true; do sleep 1 & wait; done"]
    volumes: ["data:/data"]
    healthcheck: { test: ["CMD", "test", "-e", "/tmp/ok"], interval: 1s, retries: 20 }
  web:
    image: traefik/whoami
    ports: ["80"]
    depends_on: { init: { condition: service_completed_successfully }, db: { condition: service_healthy } }
volumes: { data: {} }
`;
  await call("compose.deploy", { name: "doze", project: "rst", yaml, domain: "doze.rst.localhost" });
  await until("the stack", async () => (await edge("doze.rst.localhost")).status === 200, 40);
  await call("service.update", { service: "rst/doze", sleepAfterMinutes: 0.05 });
  const { id } = (await call("service.get", { service: "rst/doze" })).data;
  await until("it to sleep", async () => ids(id).length === 0, 40);
  await Bun.sleep(3000); // it stays that way
  expect(ids(id)).toEqual([]);
  expect((await call("service.get", { service: "rst/doze" })).data.state).toBe("asleep");
  const since = performance.now(), visits = await Promise.all(Array.from({ length: 5 }, () => edge("doze.rst.localhost")));
  console.log(`      a sleeping stack answered in ${Math.round(performance.now() - since)} ms`);
  expect(visits.map((r) => r.status)).toEqual([200, 200, 200, 200, 200]);
  expect((await call("service.exec", { service: "rst/doze", container: "db", command: "wc -l < /data/init" })).data.output.trim()).toBe("1");
}, T);
