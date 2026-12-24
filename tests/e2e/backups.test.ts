// A backup of a whole stack must be from one moment, and taking it must not cost anybody a request.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { join } from "node:path";
import { Glob } from "bun";
import { call, DATA, edge, sh, until } from "./lib";

const T = 180_000, stack = "bk/shop", box = "bk/box";
const drop = async () => { for (const s of [stack, box, "bk/pair", "bk/slow"]) await call("service.delete", { service: s, deleteData: true }).catch(() => {}); };
beforeAll(drop, T); afterAll(drop, T);

const yaml = `
services:
  web:
    image: traefik/whoami
    ports: ["80"]
  db:
    image: postgres:16-alpine
    environment: { POSTGRES_PASSWORD: $SERVICE_PASSWORD_DB }
    volumes: [ "dbdata:/var/lib/postgresql/data" ]
    healthcheck: { test: ["CMD-SHELL", "pg_isready -U postgres"], interval: 2s, timeout: 3s, retries: 20 }
  writer:
    image: busybox
    command: ["sh", "-c", "i=0; while true; do i=$$((i+1)); echo $$i >> /notes/all; done"]
    volumes: [ "./notes:/notes", "shared:/shared" ]
volumes: { dbdata: {}, shared: {} }
`;
const inside = async (container: string, command: string) => (await call("service.exec", { service: stack, container, command })).data.output.trim();
const sql = (q: string) => inside("db", `psql -U postgres -tAc "${q}"`);

test("a stack is backed up as a whole while it works, and comes back as it was at that moment", async () => {
  await call("compose.deploy", { name: "shop", project: "bk", yaml, domain: "shop.bk.localhost" });
  const s = (await call("service.get", { service: stack })).data;
  expect([...s.source.keeps].sort()).toEqual(["./notes", "dbdata", "shared"]);
  expect(s.backup).toMatchObject({ enabled: true, keep: 3 });
  await until("the shop", async () => (await edge("shop.bk.localhost")).status === 200, 60);
  await until("its database", async () => (await sql("select 1")) === "1", 60);
  await sql("create table orders(id serial primary key, body text)");
  await inside("writer", "echo hello > /shared/greeting");

  const db = sh("docker", "ps", "-q", "--filter", `label=adj.svc=${s.id}`, "--filter", "label=com.docker.compose.service=db").out;
  const orders = Bun.spawn(["docker", "exec", db, "sh", "-c", `while true; do psql -U postgres -qc "insert into orders(body) select repeat('x', 500) from generate_series(1, 20)" || exit 1; done`], { stderr: "ignore" });
  let stop = false, bad = 0, ok = 0, slowest = 0;
  const visitors = (async () => {
    while (!stop) { const t = performance.now(), r = await edge("shop.bk.localhost").catch(() => null); if (r?.status === 200) ok++; else bad++; slowest = Math.max(slowest, performance.now() - t); }
  })();
  await Bun.sleep(1500);
  const before = +(await sql("select count(*) from orders"));
  const b = await call("backup.run", { service: stack });
  const after = +(await sql("select count(*) from orders"));
  await Bun.sleep(500);
  const later = +(await sql("select count(*) from orders"));
  stop = true; await visitors; orders.kill();
  console.log(`      ${b.text}`);
  console.log(`      ${ok} requests meanwhile, ${bad} failed, slowest ${slowest.toFixed(0)} ms`);
  expect(bad).toBe(0);
  expect(b.data.still).toBeGreaterThan(0);
  expect(before).toBeGreaterThan(0);
  expect(later).toBeGreaterThan(after); // it went on

  await inside("writer", "echo changed > /shared/greeting; echo later > /shared/new");
  await call("backup.restore", { service: stack, backup: b.data.id });
  await until("the database", async () => (await sql("select 1")) === "1", 60);
  const [n, max] = (await sql("select count(*), max(id) from orders")).split("|").map(Number);
  expect(n).toBeGreaterThanOrEqual(before);
  expect(n).toBeLessThanOrEqual(after);
  expect(n % 20).toBe(0); // whole orders only
  expect(max).toBeGreaterThanOrEqual(n);
  expect(await inside("writer", "cat /shared/greeting; ls /shared")).toBe("hello\ngreeting");
  await until("the shop", async () => (await edge("shop.bk.localhost")).status === 200, 60);
  expect((await call("incident.list")).data.filter((i: any) => i.subject === s.id && !i.resolvedAt)).toEqual([]);
}, T);

test("an app's volume is copied and restored, and a broken archive changes nothing", async () => {
  await call("service.create", { name: "box", project: "bk", image: "busybox", command: "sleep 100000", volumes: { files: "/files" } });
  expect((await call("service.get", { service: box })).data.backup).toMatchObject({ enabled: true, keep: 3 });
  const run = async (command: string) => (await call("service.exec", { service: box, command })).data.output.trim();
  const up = () => until("it", async () => (await run("echo up")) === "up", 40);
  await up();
  await run("mkdir -p '/files/a b'; echo one > '/files/a b/.hidden'; chown 123:456 '/files/a b/.hidden'; ln -s /etc/passwd /files/link");
  const b = (await call("backup.run", { service: box })).data;
  await run("echo two > '/files/a b/.hidden'; echo more > /files/other");
  await call("backup.restore", { service: box, backup: b.id });
  await up();
  expect(await run("cat '/files/a b/.hidden'; stat -c %u:%g '/files/a b/.hidden'; readlink /files/link; ls /files | wc -l")).toBe("one\n123:456\n/etc/passwd\n2");

  const broken = (await call("backup.run", { service: box })).data;
  const [file] = [...new Glob(`**/${broken.location.slice(6)}`).scanSync({ cwd: DATA })];
  await Bun.write(join(DATA, file!), "this is not an archive");
  await expect(call("backup.restore", { service: box, backup: broken.id })).rejects.toThrow(/restore failed|Nothing was changed/);
  await up();
  expect(await run("cat '/files/a b/.hidden'")).toBe("one");
}, T);

test("a restore looks before it wipes, and leaves alone what the backup does not know", async () => {
  const pair = (volumes: string[]) => `services:\n  main:\n    image: alpine:3.22\n    init: true\n    command: ["sleep", "infinity"]\n    volumes: [${volumes.map((v) => `"${v}:/${v}"`).join(", ")}]\nvolumes: { ${volumes.map((v) => v + ": {}").join(", ")} }\n`;
  const deploy = (...volumes: string[]) => call("compose.deploy", { name: "pair", project: "bk", yaml: pair(volumes) });
  const run = async (command: string) => (await call("service.exec", { service: "bk/pair", container: "main", command })).data.output.trim();
  const id = (await deploy("left", "right"), await call("service.get", { service: "bk/pair" })).data.id;
  const since = () => sh("docker", "ps", "-q", "--filter", `label=adj.svc=${id}`).out + sh("docker", "inspect", "-f", "{{.State.StartedAt}}", sh("docker", "ps", "-q", "--filter", `label=adj.svc=${id}`).out).out;
  await until("it", async () => (await run("echo one > /left/a; echo one > /right/a; echo up")) === "up", 40);
  const b = (await call("backup.run", { service: "bk/pair" })).data;

  await deploy("left");
  expect(sh("docker", "volume", "rm", sh("docker", "volume", "ls", "-q", "--filter", `name=${id.replace("_", "-")}_right`).out).code).toBe(0); // as on another server
  await until("it", async () => (await run("echo two > /left/a; echo up")) === "up", 40);
  const before = since();
  await expect(call("backup.restore", { service: "bk/pair", backup: b.id })).rejects.toThrow(/the volume 'right', which this service does not have any more, so nothing was changed/);
  expect(await run("cat /left/a")).toBe("two");
  expect(since()).toBe(before); // not even stopped

  await deploy("left", "right", "third");
  await until("it", async () => (await run("echo mine > /third/a; echo up")) === "up", 40);
  await call("backup.restore", { service: "bk/pair", backup: b.id });
  await until("it", async () => (await run("cat /left/a /right/a /third/a")) === "one\none\nmine", 40);
}, T);

test("a restart in the middle of a restore waits for it", async () => {
  // Tells at every start how many files it found.
  await call("service.create", { name: "slow", project: "bk", image: "busybox", command: `sh -c "echo found $(ls /files/many 2>/dev/null | wc -l); exec sleep 100000"`.replace("$(", "`").replace("wc -l)", "wc -l`"), volumes: { files: "/files" } });
  const run = async (command: string) => (await call("service.exec", { service: "bk/slow", command })).data.output.trim();
  await until("it", async () => (await run("mkdir -p /files/many && cd /files/many && seq 60000 | split -l 1 -a 5 - n && ls | wc -l")) === "60000", 60);
  const b = (await call("backup.run", { service: "bk/slow" })).data;
  await run("rm -r /files/many");
  const restore = call("backup.restore", { service: "bk/slow", backup: b.id });
  await until("the restore to write", async () => sh("docker", "ps", "-q", "--filter", "label=adj.tool=rw").out !== "", 60);
  await call("service.restart", { service: "bk/slow" });
  await restore;
  await until("it", async () => (await run("ls /files/many | wc -l")) === "60000", 40);
  const starts = [...(await call("service.logs", { service: "bk/slow", tail: 50 })).text.matchAll(/found (\d+)/g)].map((m) => +m[1]);
  expect(starts.length).toBeGreaterThan(1);
  for (const n of starts.slice(1)) expect(n).toBe(60000);
}, T);

test("a stack comes back after it was stopped, and what had finished is not run again", async () => {
  const yaml = `services:
  init:
    image: alpine:3.22
    restart: "no"
    command: ["sh", "-c", "echo ran >> /data/init"]
    volumes: ["data:/data"]
  db:
    image: alpine:3.22
    command: ["sh", "-c", "trap 'exit 0' TERM; touch /tmp/ok; while true; do sleep 1 & wait; done"]
    volumes: ["data:/data"]
    healthcheck: { test: ["CMD", "test", "-e", "/tmp/ok"], interval: 1s, retries: 20 }
  web:
    image: traefik/whoami
    ports: ["80"]
    depends_on: { init: { condition: service_completed_successfully }, db: { condition: service_healthy } }
volumes: { data: {} }
`;
  await call("service.delete", { service: "bk/pair", deleteData: true });
  await call("compose.deploy", { name: "pair", project: "bk", yaml, domain: "pair.bk.localhost" });
  const answers = async () => (await edge("pair.bk.localhost")).status === 200;
  const ran = async () => (await call("service.exec", { service: "bk/pair", container: "db", command: "wc -l < /data/init" })).data.output.trim();
  await until("the stack", answers, 40);
  expect(await ran()).toBe("1");
  await call("service.stop", { service: "bk/pair" });
  await until("it to stop", async () => (await edge("pair.bk.localhost")).status !== 200, 20);
  await call("service.start", { service: "bk/pair" });
  await until("the stack again", answers, 40);
  expect(await ran()).toBe("1");
  await until("it to be well", async () => (await call("service.get", { service: "bk/pair" })).data.state === "running", 20);
  // Also when somebody stops a part of it by hand, but what gives up by itself is left alone.
  const { id } = (await call("service.get", { service: "bk/pair" })).data;
  sh("docker", "stop", "-t", "1", sh("docker", "ps", "-q", "--filter", `label=adj.svc=${id}`, "--filter", "label=com.docker.compose.service=web").out);
  await until("the web part again", answers, 90);
  expect(await ran()).toBe("1");
}, T);
