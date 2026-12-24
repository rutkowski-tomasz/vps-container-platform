import { describe, expect, test, beforeAll, afterAll } from "bun:test";
import { app, call, edge, Failed, root, sh, until, upload, URL_ } from "./lib";

const T = 120_000;
const P = "e2e";
const names = ["web", "site", "db", "client", "bad", "sleepy", "hog", "crashy", "stack", "vol", "jobs", "auth", "roll"];
const clean = async () => { for (const n of names) await call("service.delete", { service: `${P}/${n}`, deleteData: true }).catch(() => {}); };
beforeAll(clean, T);
afterAll(clean, T);

const fails = async (p: Promise<unknown>) => { try { await p; } catch (e) { return e as Failed; } throw new Error("should have failed"); };

describe("services", () => {
  test("a built app goes live, changes config, and rolls without dropping requests", async () => {
    await call("service.create", { name: "web", project: P, upload: true, deploy: false, domain: "web.e2e.localhost", env: { MODE: "one" } });
    const r = await call("service.deploy", { service: "e2e/web", upload: await upload(app("v1")) });
    expect(r.text).toContain("live");
    expect(await (await edge("web.e2e.localhost")).text()).toBe("v1");
    expect(await (await edge("web.e2e.localhost", "/env?k=MODE")).text()).toBe("one");

    // Hammer it during a release and count what goes wrong.
    let stop = false, ok = 0; const bad: string[] = [];
    const load = Array.from({ length: 8 }, async () => { while (!stop) { try { const x = await edge("web.e2e.localhost"); const t = await x.text(); if (x.status === 200) ok++; else bad.push(`${x.status} ${t.slice(0, 80)}`); } catch (e) { bad.push(String(e)); } } });
    await call("service.deploy", { service: "e2e/web", upload: await upload(app("v2")) });
    await call("service.update", { service: "e2e/web", env: { MODE: "two" } });
    await call("service.restart", { service: "e2e/web" });
    stop = true; await Promise.all(load);
    expect(bad).toEqual([]);
    expect(ok).toBeGreaterThan(100);
    expect(await (await edge("web.e2e.localhost")).text()).toBe("v2");
    expect(await (await edge("web.e2e.localhost", "/env?k=MODE")).text()).toBe("two");

    await call("service.rollback", { service: "e2e/web", release: 1 });
    expect(await (await edge("web.e2e.localhost")).text()).toBe("v1");
    const list = (await call("deployment.list", { service: "e2e/web" })).data;
    expect(list.length).toBeGreaterThanOrEqual(4);
    expect((await call("service.logs", { service: "e2e/web", tail: 20 })).text).toContain("GET /");
    expect((await call("service.exec", { service: "e2e/web", command: "echo $MODE && id -u" })).text).toContain("two");
  }, T);

  test("a request larger than any default limit and a slow one survive a release", async () => {
    await until("web", async () => (await edge("web.e2e.localhost")).status === 200);
    const big = new Uint8Array(60 << 20);
    expect(await (await edge("web.e2e.localhost", "/echo", { method: "POST", body: big })).text()).toBe(String(big.length));
    const slow = edge("web.e2e.localhost", "/slow");
    await Bun.sleep(200);
    await call("service.restart", { service: "e2e/web" });
    expect(await (await slow).text()).toStartWith("slow");
  }, T);

  test("clients cannot forge their address", async () => {
    const h = await (await edge("web.e2e.localhost", "/headers", { headers: { "x-forwarded-for": "6.6.6.6", "x-real-ip": "6.6.6.6" } })).json() as any;
    expect(h["x-forwarded-for"]).toBe("127.0.0.1");
    expect(h["x-real-ip"]).toBe("127.0.0.1");
  }, T);
});

test("a release that never becomes healthy fails with a reason and leaves the old one serving", async () => {
  await call("service.create", { name: "bad", project: P, upload: true, deploy: false, domain: "bad.e2e.localhost", graceSeconds: 8 });
  await call("service.deploy", { service: "e2e/bad", upload: await upload(app("good")) });
  const e = await fails(call("service.deploy", { service: "e2e/bad", upload: await upload(app("broken", 'console.error("Error: DATABASE_URL is missing"); process.exit(1);')) }));
  expect(e.message).toContain("DATABASE_URL is missing");
  expect(await (await edge("bad.e2e.localhost")).text()).toBe("good");
  const d = await call("service.diagnose", { service: "e2e/bad" });
  expect(d.text).toContain("DATABASE_URL is missing");
}, T);

test("a build error names the line that broke", async () => {
  await call("service.create", { name: "roll", project: P, upload: true, deploy: false });
  const e = await fails(call("service.deploy", { service: "e2e/roll", upload: await upload({ Dockerfile: "FROM alpine\nRUN echo hi && cat /nope\n" }) }));
  expect(e.message).toContain("/nope");
}, T);

test("static files are served without a container, compressed and cached", async () => {
  await call("service.create", { name: "site", project: P, upload: true, deploy: false, domain: "site.e2e.localhost" });
  const js = "console.log('" + "x".repeat(5000) + "')";
  await call("service.deploy", { service: "e2e/site", upload: await upload({ "index.html": "<h1>hi</h1>", "assets/app-Bx81kQ2f.js": js, "docs/index.html": "docs", ".env": "SECRET=1" }) });
  const r = await edge("site.e2e.localhost");
  expect(await r.text()).toBe("<h1>hi</h1>");
  const a = await edge("site.e2e.localhost", "/assets/app-Bx81kQ2f.js", { headers: { "accept-encoding": "br" } });
  expect(a.headers.get("cache-control")).toContain("immutable");
  expect(await a.text()).toBe(js);
  const again = await edge("site.e2e.localhost", "/", { headers: { "if-none-match": r.headers.get("etag")! } });
  expect(again.status).toBe(304);
  expect((await edge("site.e2e.localhost", "/.env")).status).toBe(404);
  expect((await edge("site.e2e.localhost", "/..%2f..%2f..%2fetc%2fpasswd")).status).not.toBe(200);
  expect(sh("docker", "ps", "-q", "--filter", "label=adj.service.name=site").out).toBe("");
}, T);

test("a database and an app that references it", async () => {
  await call("database.create", { engine: "postgres", name: "db", project: P });
  await call("service.create", { name: "client", project: P, upload: true, deploy: false, env: { DATABASE_URL: "${{db.URL}}" } });
  await call("service.deploy", { service: "e2e/client", upload: await upload(app("c")) });
  const url = (await call("service.exec", { service: "e2e/client", command: "echo $DATABASE_URL" })).text;
  expect(url).toMatch(/postgres(ql)?:\/\//);
  const host = url.match(/@([^:/]+)/)![1];
  expect((await call("service.exec", { service: "e2e/client", command: `node -e "require('net').connect(5432,'${host}',()=>{console.log('reached');process.exit()}).on('error',e=>{console.log(e.message);process.exit(1)})"` })).text).toContain("reached");

  const sql = (q: string) => call("service.exec", { service: "e2e/db", command: `psql -U $POSTGRES_USER -d $POSTGRES_DB -tAc "${q}"` });
  await sql("create table t(v text); insert into t values('precious')");
  const b = await call("backup.run", { service: "e2e/db" });
  expect(b.text.toLowerCase()).toContain("back");
  await sql("drop table t");
  await call("backup.restore", { service: "e2e/db" });
  expect((await sql("select v from t")).text).toContain("precious");
}, T);

test("an idle service sleeps, and the next request wakes it", async () => {
  await call("service.create", { name: "sleepy", project: P, image: "traefik/whoami:latest", domain: "sleepy.e2e.localhost", sleepAfterMinutes: 0.05 });
  await until("sleep", async () => (await call("service.get", { service: "e2e/sleepy" })).data.state === "asleep", 40);
  const t = performance.now();
  const answers = await Promise.all(Array.from({ length: 10 }, () => edge("sleepy.e2e.localhost")));
  const ms = performance.now() - t;
  expect(answers.map((a) => a.status)).toEqual(Array(10).fill(200));
  console.log(`      10 requests to a sleeping service answered in ${ms.toFixed(0)} ms`);
  expect(ms).toBeLessThan(3000);
}, T);

test("running out of memory becomes an incident that says so", async () => {
  await call("service.create", { name: "hog", project: P, upload: true, deploy: false, domain: "hog.e2e.localhost", memoryMb: 96 });
  await call("service.deploy", { service: "e2e/hog", upload: await upload(app("hog")) });
  await edge("hog.e2e.localhost", "/hog").catch(() => {});
  const i = await until("incident", async () => (await call("incident.list")).data.find((x: any) => x.kind === "oom"), 30);
  expect(i.title).toContain("hog");
  await until("recovery", async () => (await edge("hog.e2e.localhost")).status === 200, 30);
}, T);

test("a crashing app is reported with its last words", async () => {
  await call("service.create", { name: "crashy", project: P, upload: true, deploy: false, domain: "crashy.e2e.localhost" });
  await call("service.deploy", { service: "e2e/crashy", upload: await upload(app("crashy")) });
  const end = Date.now() + 25_000; let found: any;
  while (!found && Date.now() < end) { await edge("crashy.e2e.localhost", "/crash").catch(() => {}); await Bun.sleep(400); found = (await call("incident.list")).data.find((x: any) => x.kind === "crash" && x.title.includes("crashy")); }
  expect(found?.evidence).toContain("crashed on purpose");
}, T);

test("a compose stack with generated secrets", async () => {
  const yaml = `
services:
  web:
    image: traefik/whoami:latest
    environment:
      - SERVICE_FQDN_WEB_80
      - WHOAMI_NAME=\${SERVICE_PASSWORD_ADMIN}
  cache:
    image: redis:7-alpine
    command: redis-server --requirepass \${SERVICE_PASSWORD_ADMIN}
    volumes: [data:/data]
volumes: { data: {} }
`;
  await call("compose.deploy", { name: "stack", project: P, yaml, domain: "stack.e2e.localhost" });
  const body = await until("stack", async () => { const r = await edge("stack.e2e.localhost"); return r.status === 200 && (await r.text()); });
  expect(body).toMatch(/Name: \w{12,}/);
}, T);

test("scheduled commands, volumes and basic auth", async () => {
  await call("service.create", { name: "jobs", project: P, image: "nginx:alpine", domain: "jobs.e2e.localhost", volumes: { data: "/data" } });
  await call("job.set", { service: "e2e/jobs", name: "mark", schedule: "*/5 * * * *", command: "echo ran >> /data/log && cat /data/log" });
  expect((await call("job.run", { service: "e2e/jobs", name: "mark" })).text).toContain("ran");
  await call("service.restart", { service: "e2e/jobs" });
  expect((await call("service.exec", { service: "e2e/jobs", command: "cat /data/log" })).text).toContain("ran");
  await call("domain.add", { service: "e2e/jobs", host: "locked.e2e.localhost", basicAuth: "me:pass" });
  await until("route", async () => (await edge("locked.e2e.localhost")).status === 401);
  expect((await edge("locked.e2e.localhost", "/", { headers: { authorization: "Basic " + btoa("me:pass") } })).status).toBe(200);
  expect((await edge("locked.e2e.localhost", "/", { headers: { authorization: "Basic " + btoa("me:nope") } })).status).toBe(401);
  expect((await fails(call("service.scale", { service: "e2e/jobs", replicas: 3 }))).message).toContain("one node");
}, T);
