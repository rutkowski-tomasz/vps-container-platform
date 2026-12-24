// A backup of a whole stack must be from one moment, and taking it must not cost anybody a request.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { join } from "node:path";
import { Glob } from "bun";
import { call, DATA, edge, sh, until } from "./lib";

const T = 180_000, stack = "bk/shop", box = "bk/box";
const drop = async () => { for (const s of [stack, box]) await call("service.delete", { service: s, deleteData: true }).catch(() => {}); };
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
