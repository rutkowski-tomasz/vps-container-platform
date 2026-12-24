// What the edge does to people who ask too often, and the second step of signing in.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { createHmac } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { call, DATA, edge, sh, until, upload, URL_ } from "./lib";

const T = 120_000, host = "limited.gw.localhost";
beforeAll(() => call("service.delete", { service: "gw/site", deleteData: true }).then(() => {}, () => {}), T);
afterAll(() => call("service.delete", { service: "gw/site", deleteData: true }).then(() => {}, () => {}), T);

test("one client may ask so many times a minute, and other addresses are not affected", async () => {
  await call("service.create", { name: "site", project: "gw", upload: true, deploy: false, domain: "free.gw.localhost" });
  await call("service.deploy", { service: "gw/site", upload: await upload({ "index.html": "hello" }) });
  await call("domain.add", { service: "gw/site", host, rateLimit: 30, basicAuth: "me:secret" });
  const status = async (h: string, password = "secret") => (await edge(h, "/", { headers: { authorization: "Basic " + btoa("me:" + password) } })).status;
  await until("the address", async () => (await status(host, "guess")) === 401);
  const seen = []; for (let i = 0; i < 40; i++) seen.push(await status(host, "guess"));
  expect(seen.filter(s => s === 401).length).toBeWithin(28, 31); // password guesses count too
  const refused = await edge(host);
  expect(refused.status).toBe(429);
  expect(Number(refused.headers.get("retry-after"))).toBeWithin(1, 4);
  expect(await status("free.gw.localhost")).toBe(200);
  await Bun.sleep(Number(refused.headers.get("retry-after")) * 1000 + 100);
  expect(await status(host)).toBe(200);
  expect((await call("service.traffic", { service: "gw/site", errorsOnly: true })).text).toContain("429");
  // Changing one thing keeps the rest.
  expect((await call("domain.add", { service: "gw/site", host, rateLimit: 0 })).text).toContain("Changed");
  await until("the change", async () => { for (let i = 0; i < 40; i++) if ((await status(host)) !== 200) return false; return true; });
  for (let i = 0; i < 60; i++) expect(await status(host)).toBe(200);
  expect(await status(host, "wrong")).toBe(401);
}, T);

test("the control room answers under its own name, for people, agents and live updates", async () => {
  const name = "control.gw.localhost", token = readFileSync(`${DATA}/local-token`, "utf8").trim();
  await call("settings.update", { panelHost: name });
  const state = await until("the name", async () => { const r = await edge(name, "/api/auth/state"); return r.status === 200 && r; });
  expect(await (state as Response).json()).toHaveProperty("needsSetup");
  const ask = (auth: string) => edge(name, "/mcp", { method: "POST", headers: { "content-type": "application/json", accept: "application/json, text/event-stream", authorization: auth }, body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" }) });
  expect((await ask("Bearer adj_wrong")).status).toBe(401);
  expect(await (await ask(`Bearer ${token}`)).text()).toContain("service_deploy");
  const base = new URL(process.env.ADJ_EDGE ?? "http://127.0.0.1:8080"), live = new WebSocket(`ws://${base.host}/api/live`, { headers: { host: name, authorization: `Bearer ${token}`, origin: `http://${name}` } } as any);
  expect(await new Promise((ok, no) => { live.onmessage = (m) => ok(String(m.data).length > 2); live.onerror = () => no(new Error("no live updates")); })).toBe(true);
  live.close(); await call("settings.update", { panelHost: "" });
}, T);

// ── Two-step sign-in ────────────────────────────────────────────────────────

const base32 = (s: string) => { let bits = ""; for (const c of s) bits += "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".indexOf(c).toString(2).padStart(5, "0"); return Buffer.from(bits.match(/.{8}/g)!.map(b => parseInt(b, 2))); };
const code = (secret: string, skew = 0) => { const m = Buffer.alloc(8); m.writeBigInt64BE(BigInt(Math.floor(Date.now() / 30000) + skew)); const h = createHmac("sha1", base32(secret)).update(m).digest(), o = h[19] & 15; return String((h.readUInt32BE(o) & 0x7fffffff) % 1e6).padStart(6, "0"); };
let cookie = "";
const auth = async (what: string, body: object) => {
  const r = await fetch(`${URL_}/api/auth/${what}`, { method: "POST", headers: { "content-type": "application/json", origin: URL_, cookie }, body: JSON.stringify(body) }), set = r.headers.get("set-cookie");
  if (set) cookie = set.split(";")[0];
  return { status: r.status, ...((await r.json()) as any) };
};

test("two-step sign-in: codes work once, recovery codes too, and root can switch it off", async () => {
  const setup = `${DATA}/setup-token`, password = "correct horse battery";
  if (existsSync(setup)) expect((await auth("setup", { token: readFileSync(setup, "utf8").trim(), name: "Robin", password })).status).toBe(200);
  else expect(sh("bash", "-c", `echo '${password}' | "$ADJ_BIN" reset-password`).code).toBe(0);
  const name = "Robin"; await auth("login", { name, password });
  expect((await auth("two-step", { current: "nope" })).status).toBe(403);
  const { secret, uri } = await auth("two-step", { current: password });
  expect(uri).toStartWith("otpauth://totp/Adjutant%3ARobin?secret=" + secret);
  expect((await auth("two-step", { code: "000000" })).status).toBe(403);
  const first = code(secret), on = await auth("two-step", { code: first });
  expect(on.recoveryCodes.length).toBe(8);

  cookie = "";
  const half = await auth("login", { name, password });
  expect(half.needsCode).toBe(true); expect(cookie).toBe("");
  expect((await auth("login", { name, password, code: first })).status).toBe(401); // already used to switch it on
  expect((await auth("login", { name, password: "wrong wrong wrong", code: code(secret, 1) })).status).toBe(401);
  expect((await auth("login", { name, password, code: code(secret, 1) })).user).toBe(name);
  expect((await auth("login", { name, password, code: on.recoveryCodes[0].toUpperCase() })).user).toBe(name);
  expect((await auth("login", { name, password, code: on.recoveryCodes[0] })).status).toBe(401);
  const state = (await (await fetch(`${URL_}/api/auth/state`, { headers: { cookie } })).json()) as any;
  expect(state.twoStep).toBe(true);
  expect(sh("grep", "-c", secret, `${DATA}/state.db`, `${DATA}/state.db-wal`).out).not.toMatch(/:[1-9]/); // only encrypted on disk

  expect(sh("bash", "-c", `echo '${password}' | "$ADJ_BIN" reset-password`).out).toContain("two-step sign-in is off");
  cookie = "";
  expect((await auth("login", { name, password })).user).toBe(name);
}, T);
