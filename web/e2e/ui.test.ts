// Drives the real interface against a real control plane, the way a person would on day one.
//   ADJ_UI=http://host:7700 ADJ_SETUP=code ADJ_EDGE=http://host:80 bun test web/e2e
import { afterAll, beforeAll, expect, test } from "bun:test";
import { mkdirSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createHmac } from "node:crypto";

const { chromium } = require(process.env.PLAYWRIGHT ?? "playwright");
const ui = process.env.ADJ_UI!, edge = process.env.ADJ_EDGE!, shots = process.env.SHOTS;
let browser: any, p: any;
const errors: string[] = [];
const go = async (to: string) => { await p.evaluate((h: string) => { location.hash = "#/" + h; }, to); };
const shot = async (name: string) => { if (shots) await p.screenshot({ path: join(shots, `real-${name}.png`) }); };
const visit = async (host: string) => { const r = await fetch(edge + "/", { headers: { host } }); return { status: r.status, text: await r.text() }; };
const live = () => p.locator("h2", { hasText: /^Release \d+ is live$/ }).waitFor({ timeout: 60_000 });

beforeAll(async () => {
  browser = await chromium.launch({ args: ["--no-proxy-server"] });
  p = await (await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: "light" })).newPage();
  p.setDefaultTimeout(12_000);
  p.on("pageerror", (e: Error) => errors.push(e.message)); p.on("console", (m: any) => { if (m.type() === "error") errors.push(m.text()); });
});
afterAll(() => browser.close());

test("the setup link creates the owner and lands on the bridge", async () => {
  await p.goto(`${ui}/#setup=${process.env.ADJ_SETUP}`);
  await p.getByLabel("Name").fill("tester"); await p.getByLabel("Password").fill("a long enough password"); await shot("setup");
  await p.getByRole("button", { name: "Create account" }).click();
  await p.locator(".voice", { hasText: "Nothing is deployed yet" }).waitFor(); await shot("empty");
}, 30_000);

test("it is dark, also on a light device, until somebody says otherwise", async () => {
  const ground = () => p.evaluate(() => getComputedStyle(document.body).backgroundColor), dark = "rgb(18, 48, 58)", light = "rgb(230, 239, 240)";
  expect(await ground()).toBe(dark);
  await go("settings/account"); const colours = p.getByLabel("Colours in this browser");
  await colours.selectOption("light"); expect(await ground()).toBe(light);
  await p.reload(); await colours.waitFor(); expect([await ground(), await colours.inputValue()]).toEqual([light, "light"]);
  await colours.selectOption("device"); expect(await ground()).toBe(light);
  await colours.selectOption("dark"); expect(await ground()).toBe(dark);
  await go("");
}, 30_000);

test("an image goes live from the form", async () => {
  await p.getByRole("link", { name: "Deploy something" }).click(); await p.getByRole("button", { name: /^Docker image/ }).click();
  await p.getByLabel("Image").fill("traefik/whoami:latest"); await p.getByLabel("Image").blur();
  expect(await p.getByLabel("Name", { exact: true }).inputValue()).toBe("whoami");
  await p.getByLabel("Address").fill("whoami.test"); await p.getByRole("button", { name: "Create and release" }).click();
  await live(); await shot("released");
  expect((await visit("whoami.test")).text).toContain("Hostname:");
}, 90_000);

test("a database is created and its address revealed", async () => {
  await go("new/database"); await p.getByRole("button", { name: "Create database" }).click(); await live();
  await p.getByRole("tab", { name: "Connect" }).click(); await p.getByRole("button", { name: /Reveal/ }).click();
  await p.locator(".snippet pre", { hasText: /postgres(ql)?:\/\/\w+:.+@/ }).waitFor();
}, 90_000);

test("variables are saved and secrets hidden", async () => {
  await go("services"); await p.getByRole("link", { name: "whoami", exact: true }).first().click(); await p.getByRole("tab", { name: "Variables" }).click();
  await p.getByLabel("Variables", { exact: true }).fill("GREETING=hello\nDATABASE_URL=${{db.URL}}\nAPI_TOKEN=s3cr3t"); await p.getByRole("button", { name: "Save and restart" }).click();
  await p.locator("td", { hasText: "API_TOKEN" }).waitFor(); expect(await p.content()).not.toContain("s3cr3t"); await shot("variables");
}, 60_000);

test("logs and a terminal stream from the container", async () => {
  await go("services"); await p.getByRole("link", { name: "db", exact: true }).first().click(); await p.getByRole("tab", { name: "Logs" }).click();
  await p.locator(".log", { hasText: "ready to accept connections" }).waitFor(); await shot("logs");
  await p.getByRole("tab", { name: "Terminal" }).click(); await p.locator(".xterm").waitFor(); await p.waitForTimeout(900);
  await p.keyboard.type("echo $((6*7))-ok\n"); await p.locator(".xterm-rows", { hasText: "42-ok" }).waitFor(); await shot("terminal");
}, 60_000);

test("a folder dropped in the browser becomes a site", async () => {
  const dir = mkdtempSync(join(tmpdir(), "site-")); mkdirSync(join(dir, "assets")); writeFileSync(join(dir, "index.html"), "<h1>Dropped folder works</h1>"); writeFileSync(join(dir, "assets", `${"long-".repeat(24)}name.css`), "body{color:teal}");
  await go("new/folder"); await p.locator("input[type=file]").setInputFiles(dir);
  await p.getByLabel("Name", { exact: true }).fill("site"); await p.getByLabel("Address").fill("site.test"); await p.getByRole("button", { name: "Upload and release" }).click(); await live(); await shot("folder");
  expect((await visit("site.test")).text).toContain("Dropped folder works");
  expect((await fetch(`${edge}/assets/${"long-".repeat(24)}name.css`, { headers: { host: "site.test" } })).status).toBe(200);
}, 60_000);

test("plain words work in the ask bar", async () => {
  await p.keyboard.press("Escape"); const ask = p.getByLabel("Ask Adjutant").last();
  await ask.fill("logs of db"); await ask.press("Enter"); await p.waitForURL(/service\/.*\/logs/);
  await ask.fill("stop whoami"); await ask.press("Enter"); await p.locator(".tray .voice", { hasText: /stopped/i }).waitFor(); await shot("ask");
  // Anything that cannot be undone is only proposed.
  await ask.fill("delete whoami"); await ask.press("Enter"); await p.locator(".tray .btn.gold").waitFor(); await shot("proposal"); await p.getByRole("button", { name: "Leave it" }).click();
  await ask.fill("start whoami"); await ask.press("Enter"); await p.locator(".state", { hasText: "running" }).first().waitFor();
}, 40_000);

test("measurements, costs, agents and settings open without errors", async () => {
  await go("services"); await p.getByRole("link", { name: "db", exact: true }).first().click(); await p.getByText("Memory", { exact: true }).first().waitFor(); await p.waitForTimeout(5000); await shot("overview");
  await go("nodes"); await p.locator("td a").first().click(); await p.getByText("What runs here").waitFor(); await shot("node");
  await go("costs"); await p.getByText("By server").waitFor(); await shot("costs");
  await go("access/tokens"); await p.getByLabel("Who is it for?").fill("robot"); await p.getByRole("button", { name: "Create token" }).click(); expect(await p.locator(".snippet pre").first().textContent()).toStartWith("adj_"); await shot("token");
  for (const t of ["addresses", "connections", "assistant", "alerts", "backups", "growth", "account"]) { await go(`settings/${t}`); await p.locator(`[role=tab][aria-selected=true]`).waitFor(); await p.waitForTimeout(150); } await shot("settings");
  await go("settings/alerts"); await p.getByLabel("Mail server").waitFor(); // the form asks for what the chosen service needs
  await p.locator("select[name=type]").selectOption("slack"); await p.getByLabel("Address").waitFor(); expect(await p.getByLabel("Mail server").count()).toBe(0);
  await go(""); await p.waitForTimeout(1500); await shot("bridge");
}, 60_000);

test("signing out and in again", async () => {
  await go("settings/account"); await p.getByRole("button", { name: "Sign out" }).click(); await p.getByLabel("Name").fill("tester"); await p.getByLabel("Password").fill("wrong password"); await p.getByRole("button", { name: "Sign in" }).click();
  await p.getByRole("alert").waitFor(); await p.getByLabel("Password").fill("a long enough password"); await p.getByRole("button", { name: "Sign in" }).click(); await p.locator(".voice").waitFor();
}, 30_000);

const base32 = (t: string) => Buffer.from([...t].map((c) => "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".indexOf(c).toString(2).padStart(5, "0")).join("").match(/.{8}/g)!.map((b) => parseInt(b, 2)));
const digits = (secret: string, skew = 0) => { const m = Buffer.alloc(8); m.writeBigInt64BE(BigInt(Math.floor(Date.now() / 30000) + skew)); const h = createHmac("sha1", base32(secret)).update(m).digest(); return String((h.readUInt32BE(h[19] & 15) & 0x7fffffff) % 1e6).padStart(6, "0"); };

test("two-step sign-in is set up with a phone and asked for", async () => {
  await go("settings/account"); await p.getByRole("button", { name: "Set it up" }).click(); await p.getByLabel("Current password").first().fill("a long enough password"); await p.getByRole("button", { name: "Continue" }).click();
  await p.locator("svg.qr path").waitFor(); const secret = (await p.locator("p code").last().textContent())!.replace(/ /g, ""); expect(secret).toMatch(/^[A-Z2-7]{32}$/); await shot("twostep");
  await p.getByLabel("Six digits").fill(digits(secret)); await p.getByRole("button", { name: "Turn on" }).click(); await p.getByText("each of these codes signs you in once").waitFor(); const spare = (await p.locator(".sect pre").first().textContent())!.split("\n"); expect(spare.length).toBe(8);
  await p.getByRole("button", { name: "I saved them" }).click(); await p.getByRole("button", { name: "Sign out" }).click();
  await p.getByLabel("Name").fill("tester"); await p.getByLabel("Password").fill("a long enough password"); await p.getByRole("button", { name: "Sign in" }).click();
  await p.getByLabel("Code from your authenticator app").fill("123456"); await p.getByRole("button", { name: "Sign in" }).click(); await p.getByRole("alert").waitFor(); await shot("code");
  await p.getByLabel("Code from your authenticator app").fill(digits(secret, 1)); await p.getByRole("button", { name: "Sign in" }).click(); await p.locator(".voice").waitFor();
}, 30_000);

test("nothing was logged as an error", () => { expect(errors.filter((e) => !/401|403|WebSocket/.test(e))).toEqual([]); });
