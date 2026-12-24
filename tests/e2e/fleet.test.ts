// A real fleet of three servers: joining, placement, traffic and databases across nodes, and what happens when parts of it fail.
// Run through ./fleet.sh.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { app, call, edge, sh, until, upload } from "./lib";

const T = 300_000;
const ip = (n: number) => `172.31.7.1${n}`;
const on = (n: number, cmd: string) => sh("docker", "exec", `vps${n}`, "sh", "-c", cmd);
const via = (n: number, host: string, path = "/", init: RequestInit = {}) => fetch(`http://${ip(n)}${path}`, { redirect: "manual", ...init, headers: { ...(init.headers as any), host } });
const nodes = async () => (await call("node.list")).data as any[];
const node = async (name: string) => (await nodes()).find((n) => n.name === name);
const service = async (s: string) => (await call("service.get", { service: s })).data;
const drop = (s: string) => call("service.delete", { service: s, deleteData: true }).catch(() => {});
const join = async (n: number) => {
  const { command } = (await call("node.join", {})).data;
  const r = on(n, command.replace("sudo sh", "sh"));
  return { ...r, command };
};

/** Requests at a steady pace until stopped; tells how many failed and why. */
const load = (n: number, host: string, every = 5) => {
  const r = { ok: 0, bad: [] as string[], slowest: 0 }; let on_ = true;
  const work = Promise.all(Array.from({ length: 4 }, async () => {
    while (on_) {
      const t = performance.now();
      try { const q = await via(n, host, "/", { signal: AbortSignal.timeout(20_000) }); await q.text(); q.status === 200 ? r.ok++ : r.bad.push(String(q.status)); } catch (e: any) { r.bad.push(e.message); }
      r.slowest = Math.max(r.slowest, performance.now() - t);
      await Bun.sleep(every);
    }
  }));
  return { r, stop: async () => { on_ = false; await work; return r; } };
};

beforeAll(async () => { for (const s of (await call("service.list")).data) await drop(`${s.project}/${s.name}`); }, T);

test("servers join with the one-line command, and only with a valid invite and the right key", async () => {
  if (!(await node("vps2"))) {
    const { command, code, out, err } = await join(2);
    if (code) throw new Error(out + err);
    expect(command).toMatch(/--pinnedpubkey sha256\/\//);
    // A used invite is worthless.
    const again = on(3, command.replace("sudo sh", "sh"));
    expect(again.code !== 0 || !on(3, "test -f /var/lib/adjutant/membership.json").code === false).toBe(true);
    // Somebody else's key: curl refuses before anything runs.
    const forged = (await call("node.join", {})).data.command.replace(/sha256\/\/[^ ]+/, "sha256//AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");
    expect(on(3, `${forged.split("|")[0]} ; echo "exit $?"`).out).toContain("exit 90");
  }
  if (!(await node("vps3"))) { const r = await join(3); if (r.code) throw new Error(r.out + r.err); }
  await until("all three to be online", async () => (await nodes()).filter((n) => n.status === "online").length === 3);
  expect((await nodes()).map((n) => [n.name, n.ip]).sort()).toEqual([1, 2, 3].map((n) => [`vps${n}`, ip(n)]));
}, T);

test("replicas spread over the servers and every server answers for them", async () => {
  await call("service.create", { name: "web", project: "fleet", image: "traefik/whoami:latest", port: 80, replicas: 3, domain: "web.fleet.localhost" });
  const s = await service("fleet/web");
  expect(new Set(s.placement).size).toBe(3);
  // Each server pulled the same release, pinned by digest.
  const images = [1, 2, 3].map((n) => on(n, "docker inspect -f '{{.Config.Image}}' $(docker ps -q --filter name=adj-fleet-web)").out);
  expect(images[0]).toMatch(/^traefik\/whoami@sha256:[0-9a-f]{64}$/);
  expect(new Set(images).size).toBe(1);
  for (const n of [1, 2, 3]) {
    const seen = new Set<string>();
    await until(`all replicas through vps${n}`, async () => { const q = await via(n, "web.fleet.localhost"); seen.add((await q.text()).match(/IP: (172[^\s]+)|IP: ([^\s:]+)$/m)?.[0] ?? ""); return q.status === 200; });
    expect((await via(n, "web.fleet.localhost")).status).toBe(200);
  }
}, T);

test("a service on one server is reachable through all of them, client address intact", async () => {
  await call("service.create", { name: "pinned", project: "fleet", image: "traefik/whoami:latest", port: 80, node: "vps3", domain: "pinned.fleet.localhost" });
  expect(on(3, "docker ps --format '{{.Names}}' | grep -c pinned").out).toBe("1");
  expect(on(1, "docker ps --format '{{.Names}}' | grep -c pinned").out).toBe("0");
  for (const n of [1, 2, 3]) {
    const q = await until(`vps${n} to route`, async () => { const r = await via(n, "pinned.fleet.localhost", "/x", { headers: { "x-forwarded-for": "6.6.6.6" } }); return r.status === 200 && r.text(); }, 10);
    expect(q).toContain("GET /x");
    expect(q).toMatch(/X-Forwarded-For: 172\.31\.7\.1\r?\n/);
    expect(q).not.toContain("6.6.6.6");
  }
}, T);

test("a database on one server serves an app on another, and nobody else", async () => {
  await call("database.create", { engine: "postgres", name: "db", project: "fleet", node: "vps2" });
  await call("service.create", { name: "client", project: "fleet", image: "postgres:17-alpine", command: "sleep infinity", port: 0, node: "vps3", domain: "none", env: { DATABASE_URL: "${{db.URL}}" } });
  const q = await call("service.exec", { service: "fleet/client", command: `psql "$DATABASE_URL" -Atc "select 'across', version()"` });
  expect(q.text).toContain("across|PostgreSQL 17");
  // Bulk both ways through the tunnel.
  const bulk = await call("service.exec", { service: "fleet/client", command: `psql "$DATABASE_URL" -c "create table if not exists b(v text)" && psql "$DATABASE_URL" -c "insert into b select repeat(md5(i::text), 32) from generate_series(1, 50000) i" && psql "$DATABASE_URL" -Atc "select v from b" | md5sum && psql "$DATABASE_URL" -Atc "select count(*) from b"`, timeoutSeconds: 120 });
  expect(bulk.text).toContain("50000");
  // From outside the fleet the database port must not answer.
  const open = on(1, `for p in $(seq 20000 20010) 5432; do timeout 1 bash -c "echo > /dev/tcp/${ip(2)}/$p" 2>/dev/null && echo $p; done; true`).out;
  expect(open).toBe("");
}, T);

test("an app built on one server runs on another", async () => {
  await call("service.create", { name: "built", project: "fleet", upload: true, deploy: false, domain: "built.fleet.localhost", replicas: 2 });
  await call("service.deploy", { service: "fleet/built", upload: await upload(app("built")) });
  const where = new Set((await service("fleet/built")).placement);
  expect(where.size).toBe(2);
  for (const n of [1, 2, 3]) await until(`vps${n}`, async () => (await (await via(n, "built.fleet.localhost")).text()) === "built", 10);
}, T);

test("draining a server moves its services without a failed request", async () => {
  await call("service.create", { name: "moving", project: "fleet", image: "traefik/whoami:latest", port: 80, domain: "moving.fleet.localhost" });
  const id = (await service("fleet/moving")).placement[0];
  const from = (await nodes()).find((n) => n.id === id);
  // Not the control plane's own server: move it off there first if that is where it landed.
  if (from.local) { await call("service.move", { service: "fleet/moving", node: "vps3" }); await until("the move", async () => on(3, "docker ps --format '{{.Names}}' | grep -c moving").out === "1"); await call("service.update", { service: "fleet/moving", node: "" }); }
  const name = from.local ? "vps3" : from.name;
  const l = [load(1, "moving.fleet.localhost"), load(2, "moving.fleet.localhost")];
  await Bun.sleep(1000);
  await call("node.drain", { node: name });
  await until("it to run elsewhere", async () => { const s = await service("fleet/moving"); return s.state === "running" && !s.placement.includes((await node(name)).id); });
  await until("the old copy to stop", async () => on(+name.slice(-1), "docker ps --format '{{.Names}}' | grep -c moving").out === "0");
  await Bun.sleep(1000);
  const r = await Promise.all(l.map((x) => x.stop()));
  console.log(`      drained under load: ${r[0].ok + r[1].ok} requests, ${r[0].bad.length + r[1].bad.length} failed, slowest ${Math.max(r[0].slowest, r[1].slowest).toFixed(0)} ms`);
  const during = (await node(name)).status;
  await call("node.update", { node: name, cordoned: false });
  expect([...r[0].bad, ...r[1].bad]).toEqual([]);
  expect(during).toBe("draining");
  await until("it to take work again", async () => (await node(name)).status === "online");
}, T);

test("agents keep serving while the control plane is away, and come back to it by themselves", async () => {
  expect(on(1, "systemctl stop adjutant adjutant-http.socket adjutant-https.socket adjutant-panel.socket").code).toBe(0);
  const r = { local: 0, across: 0, bad: [] as string[] };
  for (let i = 0; i < 40; i++) {
    for (const [n, kind] of [[2, "across"], [3, "local"]] as const) try { (await via(n, "pinned.fleet.localhost")).status === 200 ? r[kind]++ : r.bad.push(kind); } catch (e: any) { r.bad.push(e.message); }
    await Bun.sleep(50);
  }
  // A container that dies meanwhile is brought back without orders from above.
  const id = on(3, "docker ps -q --filter name=pinned").out;
  on(3, `docker exec ${id} kill 1; docker kill -s KILL ${id}`);
  expect(r.bad).toEqual([]);
  const t0 = performance.now();
  expect(on(1, "systemctl start adjutant-http.socket adjutant-https.socket adjutant-panel.socket adjutant").code).toBe(0);
  await until("everybody to be back", async () => { const l = await nodes(); return l.length === 3 && l.every((n) => n.status === "online" && Date.now() - new Date(n.lastSeen).getTime() < 20_000); }, 60);
  console.log(`      everybody reconnected ${((performance.now() - t0) / 1000).toFixed(1)} s after the control plane started`);
  await until("the killed container", async () => (await via(1, "pinned.fleet.localhost")).status === 200);
}, T);

test("upgrading an agent drops no request", async () => {
  const pid = on(2, "systemctl show -p MainPID --value adjutant").out;
  const l = load(2, "pinned.fleet.localhost");
  await Bun.sleep(500);
  // Right after a restart the control plane still waits for its nodes, and says so instead of losing the order.
  await until("vps2 to take the order", async () => (await call("node.upgrade", { node: "vps2" })).text.includes("vps2 now runs"));
  await until("the new process", async () => { const now = on(2, "systemctl show -p MainPID --value adjutant").out; return now !== pid && now !== "0"; });
  await until("it to report in", async () => { const n = await node("vps2"); return n.status === "online" && (await call("node.list")).data.length === 3; });
  await Bun.sleep(3000);
  const r = await l.stop();
  console.log(`      upgraded under load: ${r.ok} requests, ${r.bad.length} failed, slowest ${r.slowest.toFixed(0)} ms`);
  expect(r.bad).toEqual([]);
  expect(on(2, "ls /usr/local/bin/adj.old").code).toBe(0);
}, T);

test("installing an agent again on a server that has one drops no request either", async () => {
  const l = load(3, "pinned.fleet.localhost");
  await Bun.sleep(300);
  const r = on(3, "adj install agent");
  expect(r.code).toBe(0);
  await until("it to report in", async () => (await node("vps3")).status === "online" && on(3, "systemctl is-active adjutant adjutant-http.socket adjutant-https.socket adjutant-link.socket").out === "active\nactive\nactive\nactive");
  await Bun.sleep(1500);
  const { ok, bad, slowest } = await l.stop();
  console.log(`      reinstalled under load: ${ok} requests, ${bad.length} failed, slowest ${slowest.toFixed(0)} ms`);
  expect(bad).toEqual([]);
}, T);

test("an agent can be told that the control plane moved", async () => {
  const before = (await node("vps3")).lastSeen;
  const r = on(3, "adj rehome https://vps1:7700");
  expect(r.code).toBe(0);
  expect(on(3, "cat /var/lib/adjutant/membership.json").out).toContain("https://vps1:7700");
  await until("it to report there", async () => { const n = await node("vps3"); return n.status === "online" && n.lastSeen > before && on(3, "journalctl -u adjutant -n 5 --no-pager").out.includes("connected to https://vps1:7700"); });
  expect((await via(1, "pinned.fleet.localhost")).status).toBe(200);
}, T);

const inNotes = async (command: string) => (await call("service.exec", { service: "fleet/notes", container: "keeper", command })).data.output.trim();
const frozen = () => on(2, "docker ps -q --filter status=paused").out;

test("a stack on another server is backed up through the control plane, and restored", async () => {
  const yaml = `services:\n  web:\n    image: traefik/whoami\n    ports: ["80"]\n  keeper:\n    image: alpine:3.22\n    init: true\n    command: ["sleep", "infinity"]\n    volumes: ["pages:/pages", "./own:/own"]\nvolumes: { pages: {} }\n`;
  await call("compose.deploy", { name: "notes", project: "fleet", yaml, domain: "notes.fleet.localhost", node: "vps2" });
  await until("the stack", async () => (await via(1, "notes.fleet.localhost")).status === 200, 60);
  expect(on(2, "docker ps --format '{{.Image}}'").out).toContain("alpine:3.22");
  // Many small files, because reading them is what takes long while the stack stands still.
  await inNotes("mkdir -p /pages/many && cd /pages/many && seq 60000 | split -l 1 -a 5 - n && echo first > /pages/title && echo kept > /own/file");
  const { data } = await call("backup.run", { service: "fleet/notes" });
  expect(data.still).toBeGreaterThan(0);
  expect(on(1, `gzip -t < /var/lib/adjutant/blobs/${data.location.slice(6)}`).code).toBe(0); // the archive is on vps1
  expect(on(2, "ls -A /var/lib/adjutant/node/tmp").out).toBe("");
  await inNotes("echo second > /pages/title; rm -r /pages/many; echo x > /pages/new");
  await call("backup.restore", { service: "fleet/notes", backup: data.id });
  await until("the stack", async () => (await via(1, "notes.fleet.localhost")).status === 200, 60);
  expect(await inNotes("cat /pages/title; ls /pages; ls /pages/many | wc -l")).toBe("first\nmany\ntitle\n60000");
  expect(frozen()).toBe("");
}, T);

const rows = async () => (await call("service.exec", { service: "fleet/client", command: `psql "$DATABASE_URL" -Atc "select count(*) from b"` })).data.output.trim();
const home = async (s: string) => { const { placement } = await service(s); return (await nodes()).filter((n) => placement.includes(n.id)).map((n) => n.name).join(); };
const containers = (n: number, name: string) => on(n, `docker ps -a --format '{{.Names}} {{.State}}' | grep ${name}`).out;

test("a database and a stack move to another server with everything they keep", async () => {
  const had = await rows();
  const l = load(1, "notes.fleet.localhost", 20);
  console.log(`      ${(await call("service.move", { service: "fleet/db", node: "vps1" })).text}`);
  expect(await home("fleet/db")).toBe("vps1");
  await until("the app to find it again", async () => (await rows()) === had, 60);
  await until("the old place to be empty", async () => containers(2, "fleet-db") === "");
  expect((await l.stop()).bad).toEqual([]); // nobody else noticed

  const id = (await service("fleet/notes")).id.replace("_", "-");
  console.log(`      ${(await call("service.move", { service: "fleet/notes", node: "vps3" })).text}`);
  for (const n of [1, 2, 3]) await until(`vps${n} to route there`, async () => (await via(n, "notes.fleet.localhost")).status === 200);
  expect(await inNotes("cat /pages/title; ls /pages/many | wc -l")).toBe("first\n60000");
  expect(await inNotes("cat /own/file")).toBe("kept"); // a folder of the stack, not a volume
  expect([containers(2, id), containers(3, id).split("\n").length]).toEqual(["", 2]);
  await inNotes("echo moved > /pages/title; rm -r /pages/many/xaaaa; true");
  await call("service.move", { service: "fleet/notes", node: "vps2" }); // over the copy that stayed behind
  expect(await inNotes("cat /pages/title; ls /pages/many | wc -l")).toBe("moved\n60000");
  await inNotes("echo first > /pages/title");
}, T);

test("a stack moves whole: volumes without a name too, and it stays if something would be left out", async () => {
  const yaml = (volumes: string, top = "") => `services:\n  box:\n    image: alpine:3.22\n    init: true\n    command: ["sleep", "infinity"]\n    volumes: [${volumes}]\n${top}`;
  const deploy = (y: string, node?: string) => call("compose.deploy", { name: "odd", project: "fleet", yaml: y, node });
  const inOdd = async (command: string) => (await call("service.exec", { service: "fleet/odd", container: "box", command })).data.output.trim();
  await deploy(yaml(`"/nameless", "before:/named"`, "volumes: { before: {} }\n"), "vps2");
  await inOdd("echo nameless > /nameless/f; echo before > /named/f");
  await deploy(yaml(`"/nameless", "after:/named"`, "volumes: { after: {} }\n")); // the volume 'before' lies around from now on
  expect(await inOdd("cat /nameless/f; ls /named")).toBe("nameless");
  await inOdd("echo after > /named/f");
  const { text } = await call("service.move", { service: "fleet/odd", node: "vps3" });
  console.log(`      ${text}`);
  expect(text).toContain("Left behind, because it is not used any more: the volume 'before'");
  expect(await inOdd("cat /nameless/f /named/f")).toBe("nameless\nafter");
  expect(await home("fleet/odd")).toBe("vps3");

  await deploy(yaml(`"/nameless", "after:/named", "/srv/photos:/photos"`, "volumes: { after: {} }\n"));
  const why = await call("service.move", { service: "fleet/odd", node: "vps2" }).then(() => "moved", (e) => e.message);
  expect(why).toContain("It keeps files in /srv/photos of the server itself");
  expect([await home("fleet/odd"), await inOdd("cat /named/f")]).toEqual(["vps3", "after"]);
  await call("service.delete", { service: "fleet/odd", deleteData: true });
}, T);

test("a move that is cut off ends where it began, and can be done again", async () => {
  const had = await rows();
  const going = call("service.move", { service: "fleet/db", node: "vps2" }).then(() => "moved", (e) => e.message);
  await until("it to stand still", async () => (await service("fleet/db")).stopped, 60);
  on(1, "systemctl kill -s KILL adjutant");
  const killed = new Date().toISOString();
  expect(await going).not.toBe("moved");
  await until("everybody to report again", async () => (await nodes()).every((n) => n.status === "online" && n.lastSeen > killed), 60);
  await until("the database", async () => (await rows()) === had, 60);
  expect([await home("fleet/db"), (await service("fleet/db")).stopped]).toEqual(["vps1", false]);
  expect((await call("incident.list")).data.some((i: any) => i.kind === "move" && /did not move/.test(i.title))).toBe(true);
  await call("service.move", { service: "fleet/db", node: "vps2" });
  await until("the database on vps2", async () => (await rows()) === had, 60);
  expect((await call("incident.list")).data.some((i: any) => i.kind === "move" && !i.resolvedAt)).toBe(false);
}, T);

test("a server is emptied completely, data included", async () => {
  const had = await rows();
  expect((await call("node.drain", { node: "vps2" })).text).toMatch(/Staying, because their data is there: .*fleet\/db/);
  await call("node.drain", { node: "vps2", withData: true });
  await until("it to be empty", async () => (await call("service.list")).data.every((s: any) => s.kind === "static" || !s.placement.includes("vps2")) && !(await home("fleet/db")).includes("vps2") && !(await home("fleet/notes")).includes("vps2"), 120);
  await until("the database", async () => (await rows()) === had, 60);
  await until("no container of ours", async () => on(2, "docker ps -q --filter label=adj.svc").out === "", 60);
  await call("node.update", { node: "vps2", cordoned: false });
  await until("it to take work again", async () => (await node("vps2")).status === "online");
  for (const s of ["fleet/db", "fleet/notes"]) await call("service.move", { service: s, node: "vps2" });
  expect(await inNotes("cat /pages/title; ls /pages/many | wc -l")).toBe("first\n60000");
}, T);

const agent = () => on(2, "systemctl show -p MainPID --value adjutant").out;
const replaced = (pid: string) => until("the new process", async () => agent() !== pid && agent() !== "0", 60);
const tools = (mode: string) => on(2, `docker ps -q --filter label=adj.tool=${mode}`).out;

test("an upgrade in the middle of a backup waits for it, and leaves nothing frozen", async () => {
  await inNotes("cd /pages/many && seq 140000 | split -l 1 -a 5 - m");
  const pid = agent(), l = load(1, "notes.fleet.localhost");
  const backup = call("backup.run", { service: "fleet/notes" });
  await until("the stack to stand still", async () => frozen() !== "", 60);
  const up = call("node.upgrade", { node: "vps2" });
  expect((await backup).data.ok).toBe(true);
  expect((await up).text).toContain("vps2 now runs");
  await replaced(pid);
  await until("it to report in", async () => (await node("vps2")).status === "online");
  const { ok, bad, slowest } = await l.stop();
  console.log(`      ${ok} requests meanwhile, ${bad.length} failed, slowest ${slowest.toFixed(0)} ms`);
  expect(bad).toEqual([]);
  expect(frozen()).toBe("");
}, T);

test("an agent that dies in the middle of a backup or a restore cleans up after itself", async () => {
  await until("a backup", async () => { try { return (await call("backup.run", { service: "fleet/notes" })).data.ok; } catch { return false; } });
  let pid = agent();
  const backup = call("backup.run", { service: "fleet/notes" }).then(() => "done", (e) => e.message);
  await until("the stack to stand still", async () => frozen() !== "", 60);
  on(2, "systemctl kill -s KILL adjutant");
  expect(frozen()).not.toBe("");
  const t0 = performance.now();
  await until("everything to run", async () => frozen() === "", 30);
  console.log(`      killed during a backup, running again after ${(performance.now() - t0).toFixed(0)} ms`);
  expect(await backup).toMatch(/offline/);
  await replaced(pid);
  await until("the copy to be gone", async () => tools("ro") === "" && on(2, "ls -A /var/lib/adjutant/node/tmp 2>/dev/null").out === "");

  // What it was busy restoring is completed before the stack may use it.
  await until("vps2", async () => (await node("vps2")).status === "online" && (await via(1, "notes.fleet.localhost")).status === 200);
  await inNotes("echo third > /pages/title; rm -r /pages/many");
  pid = agent();
  const restore = call("backup.restore", { service: "fleet/notes" }).then(() => "done", (e) => e.message);
  await until("the restore", async () => tools("rw") !== "", 60);
  on(2, "systemctl kill -s KILL adjutant");
  expect(await restore).toMatch(/offline/);
  await replaced(pid);
  await until("the stack", async () => (await via(1, "notes.fleet.localhost")).status === 200 && on(2, "docker ps --format '{{.Names}}' | grep -c keeper").out === "1", 90);
  expect(await inNotes("cat /pages/title; ls /pages/many | wc -l")).toBe("first\n200000");
  expect(tools("rw")).toBe("");
  await drop("fleet/notes");
}, T);

test("a lost server: its services come up elsewhere, and it is welcome back", async () => {
  await call("service.move", { service: "fleet/moving", node: "vps3" });
  await until("it to run on vps3", async () => on(3, "docker ps --format '{{.Names}}' | grep -c moving").out === "1");
  await call("service.update", { service: "fleet/moving", node: "" });
  await Bun.sleep(3000);
  expect((await service("fleet/moving")).placement).toEqual([(await node("vps3")).id]);
  await until("vps1 to route there", async () => (await via(1, "moving.fleet.localhost")).status === 200);
  const had = await rows();
  await call("service.move", { service: "fleet/db", node: "vps3" });
  await until("the database on vps3", async () => (await rows()) === had, 60);
  await call("service.exec", { service: "fleet/client", command: `psql "$DATABASE_URL" -c "insert into b values ('new')"` });
  const t0 = performance.now();
  expect(sh("docker", "network", "disconnect", "-f", "adj-fleet", "vps3").code).toBe(0);
  // Replicated services lose nothing but the odd slow request while the edge learns.
  let bad = 0; for (let i = 0; i < 30; i++) { const q = await via(1, "web.fleet.localhost", "/", { signal: AbortSignal.timeout(15_000) }).catch(() => null); if (q?.status !== 200) bad++; }
  expect(bad).toBe(0);
  const at = () => ((performance.now() - t0) / 1000).toFixed(0);
  await until("the alarm", async () => (await call("incident.list")).data.some((i: any) => i.kind === "offline" && /vps3/.test(i.title)), 130);
  console.log(`      reported offline after ${at()} s`);
  // The database had moved there a moment ago, so its old server still has almost everything.
  expect(await call("service.move", { service: "fleet/db", node: "vps2" }).then(() => "moved", (e) => e.message)).toContain("vps3 is offline");
  console.log(`      ${(await call("service.move", { service: "fleet/db", node: "vps2", oldCopy: true })).text}`);
  const inDb = async () => (await call("service.exec", { service: "fleet/db", command: `psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atc "select count(*) from b"` })).data.output.trim();
  await until("the database to answer from its old copy", async () => (await inDb()) === had, 60); // the client sits on vps3
  await until("the service to be back", async () => { const s = await service("fleet/moving"); return !s.placement.includes((await node("vps3")).id) && (await via(1, "moving.fleet.localhost", "/", { signal: AbortSignal.timeout(5000) })).status === 200; }, 180);
  console.log(`      serving elsewhere after ${at()} s`);
  expect(sh("docker", "network", "connect", "--ip", ip(3), "adj-fleet", "vps3").code).toBe(0);
  await until("it to return", async () => (await node("vps3")).status === "online", 90);
  await until("its stale copy to go", async () => on(3, "docker ps --format '{{.Names}}' | grep -c moving").out === "0");
  await until("its stale database to go", async () => containers(3, "fleet-db") === "");
  await call("service.move", { service: "fleet/db", node: "vps3", oldCopy: true }); // what was written there is not lost
  await until("the newer data", async () => +(await rows()) === +had + 1, 60);
  await call("service.move", { service: "fleet/db", node: "vps2", oldCopy: true });
  await until("the older data", async () => (await rows()) === had, 60);
  await until("vps3 to let go", async () => containers(3, "fleet-db") === "");
  expect(on(3, `docker volume rm $(docker volume ls -q | grep ${(await service("fleet/db")).id.replace("svc_", "")})`).code).toBe(0); // somebody tidies up
  expect(await call("service.move", { service: "fleet/db", node: "vps3", oldCopy: true }).then(() => "moved", (e) => e.message)).toMatch(/old copy on vps3 cannot be used: the volume 'data' is gone/);
  expect([await home("fleet/db"), await rows()]).toEqual(["vps2", had]);
  expect((await call("incident.list")).data.some((i: any) => i.kind === "offline")).toBe(false);
  await until("the pinned service", async () => (await via(1, "pinned.fleet.localhost")).status === 200);
}, T);

test("a server that reboots brings its services back alone", async () => {
  expect(sh("docker", "restart", "vps2").code).toBe(0);
  await until("the agent", async () => { const n = await node("vps2"); return n.status === "online" && on(2, "systemctl is-active adjutant").out === "active"; }, 90);
  await until("the database", async () => (await call("service.exec", { service: "fleet/client", command: `psql "$DATABASE_URL" -Atc "select count(*) from b"` })).text.includes("50000"), 60);
  await until("its edge", async () => (await via(2, "web.fleet.localhost")).status === 200);
}, T);
