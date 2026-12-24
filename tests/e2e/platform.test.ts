// The edges of the platform: catalogue, CLI, object storage, certificates, providers and alerts.
// Providers are small mock servers; certificates come from Pebble; object storage is a real S3 server.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { app, call, DATA, edge, root, sh, until, URL_ } from "./lib";

const T = 180_000;
const tmp = `${process.env.TMPDIR ?? "/tmp"}/adj-platform-${crypto.randomUUID()}`;
const drop = (service: string) => call("service.delete", { service, deleteData: true }).catch(() => {});
const secure = (host: string, path = "/") => sh("curl", "-skf", "--noproxy", "*", "--resolve", `${host}:8443:127.0.0.1`, `https://${host}:8443${path}`).out;
const stacks = ["memos", "cyberchef", "vaultwarden", "umami"];

beforeAll(async () => { sh("mkdir", "-p", tmp); await Promise.all([...stacks.map(s => drop("tpl/" + s)), drop("cli/site"), drop("cli/web"), drop("s3/db"), drop("tls/web")]); }, T);
afterAll(async () => {
  await Promise.all([...stacks.map(s => drop("tpl/" + s)), drop("cli/site"), drop("cli/web"), drop("s3/db"), drop("tls/web"), call("storage.set", { endpoint: "" })]);
  sh("docker", "rm", "-f", "e2e-s3", "e2e-pebble", "e2e-challtest"); sh("rm", "-rf", tmp);
}, T);

// ── Catalogue ───────────────────────────────────────────────────────────────

test.concurrent.each([["memos", "/", /Memos/i], ["cyberchef", "/", /CyberChef/], ["vaultwarden", "/", /Vaultwarden/i], ["umami", "/api/heartbeat", /ok/i]])("template %s comes up and answers", async (id, path, body) => {
  const r = await call("template.deploy", { template: id, project: "tpl" });
  expect(r.text).toContain("live");
  const s = (await call("service.get", { service: "tpl/" + id })).data;
  const host: string = s.domains[0].host; // with a certificate from an earlier run it answers on HTTPS
  const page = await until(`${id} to answer`, async () => { const q = await edge(host, path); return q.status === 200 ? q.text() : q.status === 308 && secure(host, path); }, 60);
  expect(page).toMatch(body);
}, T);

// ── CLI ─────────────────────────────────────────────────────────────────────

const adj = async (args: string[], opts: { cwd?: string; token?: string } = {}) => {
  const p = Bun.spawn([process.env.ADJ_BIN!, ...args], { cwd: opts.cwd, stdout: "pipe", stderr: "pipe", env: { ...process.env, ADJ_DATA: DATA, HOME: tmp, ...(opts.token ? { ADJ_TOKEN: opts.token, ADJ_URL: URL_ } : {}) } });
  const [out, err, code] = await Promise.all([new Response(p.stdout).text(), new Response(p.stderr).text(), p.exited]);
  return { out, err, code };
};

test("adj up deploys the folder it stands in, twice", async () => {
  const files = { ...app("from the cli"), "node_modules/junk/index.js": "x", ".env": "TOKEN=do-not-upload" };
  for (const [p, c] of Object.entries(files)) await Bun.write(`${tmp}/web/${p}`, c);
  const first = await adj(["up", "--project", "cli", "--domain", "cli.localhost"], { cwd: `${tmp}/web` });
  expect(first.out + first.err).toContain("live");
  expect(first.code).toBe(0);
  expect(await (await edge("cli.localhost")).text()).toBe("from the cli");
  const leaked = await call("service.exec", { service: "cli/web", command: "ls -a; ls node_modules 2>/dev/null; true" });
  expect(leaked.text).not.toContain(".env");
  expect(leaked.text).not.toContain("junk");
  await Bun.write(`${tmp}/web/server.js`, app("again")["server.js"]);
  expect((await adj(["up", "--project", "cli"], { cwd: `${tmp}/web` })).code).toBe(0);
  expect(await (await edge("cli.localhost")).text()).toBe("again");
}, T);

test("CLI exit codes tell scripts what happened", async () => {
  const ok = await adj(["ls", "--json"]);
  expect(ok.code).toBe(0);
  expect(Array.isArray(JSON.parse(ok.out).data)).toBe(true);
  expect((await adj(["service.get", "service=no/such"])).code).toBe(1);
  expect((await adj(["service.create"])).code).not.toBe(0);
  expect((await adj(["frobnicate"])).code).toBe(2);
  // Both ways to write arguments arrive the same, and a stray word is not swallowed.
  expect((await adj(["service.list", "--project", "cli", "--json"])).out).toBe((await adj(["service.list", "project=cli", "--json"])).out);
  expect((await adj(["project.create", "--name=cli-flags", "stray"])).err).toContain("'stray' does not belong to anything");
  expect((await adj(["project.create", "--name"])).err).toContain("--name needs a value");
  expect((await adj(["service.delete", "--delete-data", "no", "--service", "cli/none"])).err).toContain("cli/none"); // "no" is an answer, not a service
  expect((await adj(["service.delete", "--delete-data=maybe", "--service", "cli/none"])).err).toContain("yes or no");
  expect((await adj(["service.delete", "cli/none", "service=cli/other"])).err).toContain("given twice");
  const bad = await adj(["ls"], { token: "adj_wrong" });
  expect(bad.code).toBe(1);
  const t = (await call("token.create", { name: "cli-ci", scope: "read", askAbove: true })).data;
  const wait = await adj(["project.create", "name=cli-pending"], { token: t.token });
  expect(wait.code).toBe(3);
  for (const a of (await call("approval.list")).data) if (a.by.name === "cli-ci") await call("approval.decide", { id: a.id, approve: false });
  await call("token.revoke", { id: t.id });
}, T);

// ── Object storage ──────────────────────────────────────────────────────────

test("backups go to object storage and come back", async () => {
  sh("docker", "rm", "-f", "e2e-s3");
  expect(sh("docker", "run", "-d", "--name", "e2e-s3", "-p", "127.0.0.1:9903:7070", "--entrypoint", "sh", "versity/versitygw", "-c", "mkdir -p /d/backups && exec versitygw --access key --secret verysecret posix /d").code).toBe(0);
  await until("object storage", async () => (await fetch("http://127.0.0.1:9903/")).status > 0);
  await expect(call("storage.set", { endpoint: "http://127.0.0.1:9903", bucket: "backups", accessKey: "key", secretKey: "nope", region: "us-east-1" })).rejects.toThrow(/Storage answered 403/);
  await call("storage.set", { endpoint: "http://127.0.0.1:9903", bucket: "backups", accessKey: "key", secretKey: "verysecret", region: "us-east-1" });
  await call("database.create", { engine: "postgres", name: "db", project: "s3" });
  const sql = async (q: string) => (await call("service.exec", { service: "s3/db", command: `psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atc "${q}"` })).text;
  await sql("create table t(v text); insert into t values('kept')");
  const b = (await call("backup.run", { service: "s3/db" })).data;
  expect(b.location).toStartWith("s3:adjutant/s3/db/");
  const inside = sh("docker", "exec", "e2e-s3", "ls", "-R", "/d/backups").out;
  expect(inside).toContain(b.id);
  await sql("update t set v='lost'");
  expect((await call("backup.restore", { service: "s3/db", backup: b.id })).text).toContain("Restored");
  expect(await sql("select v from t")).toContain("kept");
  // Rotation deletes from the bucket too.
  await call("backup.policy", { service: "s3/db", keep: 1 });
  await call("backup.run", { service: "s3/db" });
  expect(sh("docker", "exec", "e2e-s3", "sh", "-c", "find /d/backups -name '*.gz' | wc -l").out).toBe("1");
  expect(JSON.stringify((await call("settings.get")).data)).not.toContain("verysecret");
  await call("service.delete", { service: "s3/db", deleteData: true });
  await call("storage.set", { endpoint: "" });
}, T);

// ── Certificates ────────────────────────────────────────────────────────────

test("a public hostname gets a certificate from an ACME CA by itself", async () => {
  sh("docker", "rm", "-f", "e2e-pebble", "e2e-challtest");
  await Bun.write(`${tmp}/pebble.json`, JSON.stringify({ pebble: { listenAddress: "0.0.0.0:14000", managementListenAddress: "0.0.0.0:15000", certificate: "test/certs/localhost/cert.pem", privateKey: "test/certs/localhost/key.pem", httpPort: 8080, tlsPort: 8443, ocspResponderURL: "", externalAccountBindingRequired: false } }));
  expect(sh("docker", "run", "-d", "--name", "e2e-challtest", "--network", "host", "ghcr.io/letsencrypt/pebble-challtestsrv", "-defaultIPv4", "127.0.0.1", "-defaultIPv6", "", "-http01", "", "-https01", "", "-tlsalpn01", "", "-doh", "").code).toBe(0);
  expect(sh("docker", "run", "-d", "--name", "e2e-pebble", "--network", "host", "-e", "PEBBLE_VA_NOSLEEP=1", "-v", `${tmp}/pebble.json:/c.json:ro`, "ghcr.io/letsencrypt/pebble", "-config", "/c.json", "-dnsserver", "127.0.0.1:8053").code).toBe(0);
  // Pebble's directory has a private root. $ADJ_ACME_CA points here; without the right file nothing below works.
  sh("docker", "cp", "e2e-pebble:/test/certs/pebble.minica.pem", process.env.ADJ_ACME_CA!);
  await until("pebble", async () => sh("curl", "-sk", "https://127.0.0.1:14000/dir").out.includes("newOrder"));
  await call("settings.update", { acmeDirectory: "https://localhost:14000/dir", acmeEnabled: true });
  await call("service.create", { name: "web", project: "tls", image: "traefik/whoami", port: 80, domain: "tls.example.test" });
  const cert = await until("the certificate", async () => {
    const o = sh("sh", "-c", "echo | openssl s_client -connect 127.0.0.1:8443 -servername tls.example.test 2>/dev/null | openssl x509 -noout -issuer -ext subjectAltName").out;
    return o.includes("Pebble") && o;
  }, 60);
  expect(cert).toContain("tls.example.test");
  const chain = sh("sh", "-c", "echo | openssl s_client -connect 127.0.0.1:8443 -servername tls.example.test -showcerts 2>/dev/null | grep -c 'BEGIN CERT'").out;
  expect(parseInt(chain)).toBeGreaterThan(1);
  // Once HTTPS works, plain HTTP leads there.
  const plain = await until("the redirect", async () => { const r = await edge("tls.example.test", "/a?b=1"); return r.status >= 300 && r.status < 400 && r; });
  expect(plain.headers.get("location")).toContain("https://tls.example.test");
  expect(plain.headers.get("location")).toEndWith("/a?b=1");
  expect(secure("tls.example.test")).toContain("X-Forwarded-Proto: https");
}, T);
afterAll(() => call("settings.update", { acmeEnabled: false }));

// ── Providers ───────────────────────────────────────────────────────────────

test("ordering a server: price check, budget, cloud-init, and deletion on removal", async () => {
  const seen: { method: string; path: string; auth: string | null; body: any }[] = [];
  const type = (name: string, arch: string, gross: string) => ({ name, architecture: arch, cores: 2, memory: 4, disk: 40, cpu_type: "shared", prices: [{ location: "nbg1", price_monthly: { gross } }, { location: "fsn1", price_monthly: { gross } }] });
  const mock = Bun.serve({ port: 9901, async fetch(q) {
    const u = new URL(q.url), body = q.method === "POST" ? await q.json() : null;
    seen.push({ method: q.method, path: u.pathname, auth: q.headers.get("authorization"), body });
    if (q.headers.get("authorization") !== "Bearer hz-token") return Response.json({ error: { code: "unauthorized", message: "unable to authenticate" } }, { status: 401 });
    if (u.pathname === "/v1/server_types") return Response.json({ server_types: [type("cx22", "x86", "4.5100"), type("cax11", "arm", "3.9200")] });
    if (u.pathname === "/v1/servers" && q.method === "POST") return Response.json({ server: { id: 42, name: (body as any).name, status: "initializing", public_net: { ipv4: { ip: "203.0.113.9" } }, server_type: { name: "cax11" }, datacenter: { location: { name: "nbg1" } } } }, { status: 201 });
    if (u.pathname === "/v1/servers/42" && q.method === "DELETE") return Response.json({ action: { id: 1 } });
    return Response.json({ error: { message: "not found" } }, { status: 404 });
  } });
  await call("node.remove", { node: "e2e-hz", force: true }).catch(() => {});
  try {
    await call("secret.set", { name: "hetzner", value: "wrong" });
    await expect(call("node.offers")).rejects.toThrow(/unable to authenticate/);
    await call("secret.set", { name: "hetzner", value: "hz-token" });
    expect((await call("node.offers")).data[0].type).toBe("cax11");
    await call("settings.update", { monthlyBudget: 1 });
    await expect(call("node.provision", { type: "cax11", name: "e2e-hz" })).rejects.toThrow(/above your budget/);
    await call("settings.update", { monthlyBudget: 50 });
    await expect(call("node.provision", { type: "cax11", region: "mars" })).rejects.toThrow(/not sold in mars/);
    expect(seen.some(s => s.method === "POST")).toBe(false);
    await call("node.provision", { type: "cax11", name: "e2e-hz" });
    const order = seen.find(s => s.method === "POST")!.body;
    expect(order).toMatchObject({ name: "e2e-hz", server_type: "cax11", location: "nbg1", labels: { managed_by: "adjutant" } });
    expect(order.user_data).toStartWith("#cloud-config\n");
    expect(order.user_data).toMatch(/\/join\/[A-Za-z0-9_-]{20,}/);
    const node = (await call("node.list")).data.find((n: any) => n.name === "e2e-hz");
    expect([node.status, node.ip, node.monthlyCost]).toEqual(["provisioning", "203.0.113.9", 3.92]);
    expect((await call("cost.report")).text).toContain("€3.92 a month for 2 nodes");
    await call("node.remove", { node: "e2e-hz" });
    expect(seen.at(-1)).toMatchObject({ method: "DELETE", path: "/v1/servers/42" });
    expect((await call("node.list")).data.some((n: any) => n.name === "e2e-hz")).toBe(false);
  } finally { await call("node.remove", { node: "e2e-hz", force: true }).catch(() => {}); mock.stop(true); await call("secret.set", { name: "hetzner", value: "" }); await call("settings.update", { monthlyBudget: 0 }); }
}, T);

test("DNS records follow services, and foreign records are left alone", async () => {
  let n = 0;
  const records = [{ id: "theirs", type: "A", name: "www.dns.test", content: "198.51.100.1", comment: null as string | null }];
  const mock = Bun.serve({ port: 9902, async fetch(q) {
    const u = new URL(q.url);
    if (q.headers.get("authorization") !== "Bearer cf-token") return Response.json({ success: false, errors: [{ message: "Authentication error" }] }, { status: 403 });
    if (u.pathname === "/zones/zone1") return Response.json({ success: true, result: { id: "zone1", name: "dns.test" } });
    if (q.method === "POST") { const r = { id: `r${++n}`, ...(await q.json() as any) }; records.push(r); return Response.json({ success: true, result: r }); }
    if (q.method === "DELETE") { const i = records.findIndex(r => r.id === u.pathname.split("/").at(-1)); records.splice(i, 1); return Response.json({ success: true, result: {} }); }
    // Hand back everything, as if the comment filter were ignored: the client must not trust it blindly.
    return Response.json({ success: true, result: records });
  } });
  try {
    await call("secret.set", { name: "cloudflare", value: "cf-token" });
    await call("settings.update", { dnsZoneId: "zone1" });
    await call("service.create", { name: "dns", project: "cli", image: "traefik/whoami", port: 80, domain: "app.dns.test" });
    await until("the record", async () => records.some(r => r.name === "app.dns.test" && r.content === "127.0.0.1"));
    await call("domain.add", { service: "cli/dns", host: "elsewhere.example.org" });
    await call("service.delete", { service: "cli/dns" });
    await until("the record to go", async () => !records.some(r => r.name === "app.dns.test"));
    expect(records).toEqual([expect.objectContaining({ id: "theirs" })]);
  } finally { mock.stop(true); await call("settings.update", { dnsZoneId: "" }); await call("secret.set", { name: "cloudflare", value: "" }); await drop("cli/dns"); }
}, T);

// ── Alerts ──────────────────────────────────────────────────────────────────

test("alerts reach every kind of channel, once when it breaks and once when it heals", async () => {
  const got: { path: string; body: any; title: string | null }[] = [];
  const sink = Bun.serve({ port: 0, async fetch(q) { const text = await q.text(); let body: any = text; try { body = JSON.parse(text); } catch {} got.push({ path: new URL(q.url).pathname, body, title: q.headers.get("title") }); return new Response(new URL(q.url).pathname === "/broken" ? "no" : "ok", { status: new URL(q.url).pathname === "/broken" ? 500 : 200 }); } });
  const at = (p: string) => got.filter(g => g.path === p);
  // The least a mail server can say. Without encryption it is only talked to on this machine.
  const letters: string[] = [], smtp = Bun.listen<{ text: string; mail: boolean }>({ hostname: "127.0.0.1", port: 0, socket: {
    open(s) { s.data = { text: "", mail: false }; s.write("220 hello\r\n"); },
    data(s, d) {
      s.data.text += d.toString();
      for (;;) {
        const end = s.data.mail ? "\r\n.\r\n" : "\r\n", i = s.data.text.indexOf(end); if (i < 0) return;
        const said = s.data.text.slice(0, i); s.data.text = s.data.text.slice(i + end.length);
        if (s.data.mail) { letters.push(said); s.data.mail = false; s.write("250 queued\r\n"); }
        else if (said === "DATA") { s.data.mail = true; s.write("354 go on\r\n"); }
        else s.write(said === "QUIT" ? "221 bye\r\n" : "250 ok\r\n");
      }
    } } });
  const words = (b64: string) => Buffer.from(b64, "base64").toString();
  const letter = (i: number) => { const [head, body] = letters.at(i)!.split("\r\n\r\n"); return { title: [...head.matchAll(/=\?utf-8\?B\?(.*?)\?=/g)].map(m => words(m[1])).join(""), body: words(body) }; };
  try {
    await expect(call("channel.add", { type: "webhook", target: `http://127.0.0.1:${sink.port}/broken` })).rejects.toThrow(/answered 500/);
    for (const type of ["discord", "slack", "ntfy", "webhook"]) await call("channel.add", { type, target: `http://127.0.0.1:${sink.port}/${type}` });
    expect(at("/webhook")[0].body.title).toBe("Adjutant is connected");
    await call("channel.add", { type: "email", target: `smtp://127.0.0.1:${smtp.port}?from=alerts@example.com&to=me@example.com` });
    expect(letter(0).body).toStartWith("Alerts will arrive here.");
    await expect(call("channel.add", { type: "email", target: "smtp://127.0.0.1:1?from=alerts@example.com&to=me@example.com" })).rejects.toThrow(/cannot be reached/);
    got.length = 0;
    await call("service.create", { name: "alarm", project: "cli", image: "traefik/whoami", port: 80, domain: "none" });
    await call("service.deploy", { service: "cli/alarm", image: "traefik/whoami:no-such-tag" }).catch(() => {});
    await until("the alert", async () => at("/webhook").length > 0);
    expect(at("/webhook")[0].body).toMatchObject({ severity: "warning", resolved: false });
    expect(at("/webhook")[0].body.title).toMatch(/cli\/alarm failed/);
    await until("the email", async () => letters.length > 1);
    expect(letter(1).title).toMatch(/cli\/alarm failed/);
    expect(at("/slack")[0].body.text).toContain("cli/alarm failed");
    expect(at("/discord")[0].body.embeds[0].title).toContain("cli/alarm failed");
    expect(at("/ntfy")[0].title).toContain("cli/alarm failed");
    await call("service.deploy", { service: "cli/alarm", image: "traefik/whoami:latest" });
    await until("the all-clear", async () => at("/webhook").some(g => g.body.resolved && /^Resolved: .*cli\/alarm/.test(g.body.title)));
    expect(at("/webhook").filter(g => !g.body.resolved && g.body.title.includes("cli/alarm")).length).toBe(1);
    expect(JSON.stringify((await call("settings.get")).data)).not.toContain(`:${sink.port}/slack`);
  } finally {
    sink.stop(true);
    smtp.stop(true);
    for (const c of (await call("settings.get")).data.channels) await call("channel.remove", { id: c.id });
    await drop("cli/alarm");
  }
}, T);
