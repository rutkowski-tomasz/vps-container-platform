// Orders from a phone, against a stand-in for the Telegram Bot API.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { call, Failed, until } from "./lib";

const T = 60_000, bot = "123456789:" + "A".repeat(35), me = 4242, sent: any[] = [], calls: any[] = [];
let queue: any[] = [], id = 100, wake = () => {}, held = 0;
const api = Bun.serve({ port: 9903, hostname: "127.0.0.1", idleTimeout: 0, async fetch(r) {
  const [, who, method] = new URL(r.url).pathname.split("/"), b = await r.json().catch(() => ({})), ok = (result: any) => Response.json({ ok: true, result });
  if (who === "botbusy") return Response.json({ ok: false }, { status: 409 });
  if (who !== "bot" + bot) return Response.json({ ok: false, error_code: 401, description: "Unauthorized" }, { status: 401 });
  calls.push({ method, ...b });
  if (method === "getMe") return ok({ id: 1, username: "adj_test_bot" });
  if (method === "getUpdates") {
    queue = queue.filter((u) => u.update_id >= b.offset);
    if (!queue.length && b.timeout) { held++; await Promise.race([new Promise<void>((f) => (wake = f)), Bun.sleep(b.timeout * 1000)]); held--; }
    return ok(queue.filter((u) => u.update_id >= b.offset));
  }
  if (method === "sendMessage") { sent.push(b); return ok({ message_id: ++id }); }
  return ok(true);
} });
const push = (u: object) => { queue.push({ update_id: ++id, ...u }); wake(); };
const write = (text: string, from = me, o: object = {}) => push({ message: { message_id: ++id, date: Math.floor(Date.now() / 1000), text, from: { id: from }, chat: { id: from, type: "private" }, ...o } });
const tap = (data: string, from = me) => push({ callback_query: { id: String(++id), from: { id: from }, data, message: { message_id: 7, chat: { id: from, type: "private" } } } });
const next = async (what: string, has: string) => { const m = await until(what, async () => sent.find((m) => (m.text ?? "").includes(has))); sent.length = 0; return m; };
const data = (m: any, label: string) => m.reply_markup.inline_keyboard.flat().find((b: any) => b.text.includes(label))?.callback_data;
const said = async (text: string, has: string) => { write(text); return next(text, has); };

beforeAll(async () => {
  for (const a of (await call("approval.list")).data) await call("approval.decide", { id: a.id, approve: false }); // left by other suites; a "yes" in the chat would mean them
  await call("service.create", { name: "bell", project: "tg", image: "traefik/whoami:latest", port: 80 });
}, T);
afterAll(async () => { for (const c of (await call("settings.get")).data.channels) await call("channel.remove", { id: c.id }); await call("service.delete", { service: "tg/bell", deleteData: true }); api.stop(true); }, T);

test("a chat is connected by the person who was shown the code, and by nobody else", async () => {
  const agent = (await call("token.create", { name: "sly", scope: "destructive" })).data.token;
  for (const [args, opts, why] of [[{ target: "987654321:" + "B".repeat(35) }, {}, "does not know"], [{ target: bot }, { token: agent }, "signed-in person"]] as const)
    expect(await call("channel.add", { type: "telegram", ...args }, opts).then(() => "", (e: Failed) => e.message)).toContain(why);
  const { link } = (await call("channel.add", { type: "telegram", target: bot })).data, code = new URL(link).searchParams.get("start");
  expect(link).toStartWith("https://t.me/adj_test_bot?start=");
  write("/start wrong", 666); write("/start " + code, 666, { chat: { id: -5, type: "group" } }); write("/start " + code);
  await next("the welcome", "I'm listening");
  const [ch] = (await call("settings.get")).data.channels;
  expect(ch).toMatchObject({ type: "telegram", listen: true, target: "" });
  write("/start " + code, 666); write("restart bell", 666); tap("allow:apr_x", 666);
  expect((await said("/status", "")).chat_id).toBe(me);
  await Bun.sleep(300); expect(sent.length).toBe(0); // strangers get silence
}, T);

test("it answers, proposes, and does what the button says once", async () => {
  await said("stop bell", "stopped"); // what can be undone just happens
  expect((await call("service.get", { service: "tg/bell" })).data.stopped).toBe(true);
  await said("start bell", "starting");
  await call("service.create", { name: "gone", project: "tg", image: "traefik/whoami:latest", port: 80 });
  tap(data(await said("delete gone", "Shall I delete gone"), "Leave it")); await next("the retreat", "left it as it is");
  const old = data(await said("delete gone", "Shall I"), "Delete gone"); await said("status", "");
  tap(old); await next("an old button", "a while ago");
  expect((await call("service.list", { project: "tg" })).text).toContain("tg/gone");
  const yes = data(await said("delete gone", "Shall I"), "Delete gone");
  tap(yes); await next("the result", "eleted");
  tap(yes); await next("the second tap", "a while ago");
  await said("yes", "nothing waiting"); // the button already answered the question
  expect((await call("service.list", { project: "tg" })).text).not.toContain("tg/gone");
  expect((await call("activity.list", { subject: "gone" })).data.some((a: any) => a.verb === "service.delete" && a.by.tokenId === "telegram")).toBe(true);
}, T);

test("an agent's request can be allowed or refused from the chat", async () => {
  const agent = (await call("token.create", { name: "helper", scope: "read" })).data.token;
  const restart = () => call("service.restart", { service: "tg/bell" }, { token: agent });
  await restart(); const card = await next("the request", "helper asks for permission");
  expect(card.text).toContain('service.restart {\n  "service": "tg/bell"\n}'); // exactly what would run
  tap(data(card, "Allow")); await next("the outcome", "estart");
  await restart(); tap(data(await next("the request", "helper asks"), "Refuse")); await next("the refusal", "Denied");
  expect((await call("approval.list")).data.filter((a: any) => a.by.name === "helper").length).toBe(0);
  const long = "echo " + "x".repeat(4000) + "; echo hidden";
  await call("service.exec", { service: "tg/bell", command: long }, { token: agent });
  const big = await next("the long request", "helper asks"); expect(data(big, "Allow")).toBeUndefined();
  await said("leave it", "Nothing to cancel"); await said("yes", "too long to read out");
  tap(data(big, "Refuse")); await next("the refusal", "Denied");
  await restart(); await next("the request", "helper asks");
  expect(data(await said("yes", "Shall I allow it?"), "Allow helper")).toStartWith("do:"); // told first, allowed second
  await said("yes", "Allowed");
}, T);

test("secrets stay out of the chat, and orders that waited too long are not carried out", async () => {
  await said("add a server", "chat is not the place");
  write("restart bell", me, { date: Math.floor(Date.now() / 1000) - 3600 });
  expect((await next("the stale order", "I was away")).text).toContain("restart bell");
  await (write("delete bell", me, { forward_origin: { type: "user" } }), next("a forwarded message", "Somebody else wrote that"));
  write("", me, { text: undefined, voice: {} }); await next("a voice message", "only read text");
  const logs = await said("/logs bell", "<pre>"); expect(logs.parse_mode).toBe("HTML");
  await said("logs of <b>bell", ""); // markup in a message cannot break the answer
}, T);

test("it waits with one open request, and stops when the chat is removed", async () => {
  const polls = () => calls.filter((c) => c.method === "getUpdates").length, before = polls();
  await Bun.sleep(1500); expect(polls()).toBe(before); expect(held).toBe(1);
  const [ch] = (await call("settings.get")).data.channels; await call("channel.remove", { id: ch.id });
  write("status"); await Bun.sleep(800); expect(sent.length).toBe(0);
}, T);
