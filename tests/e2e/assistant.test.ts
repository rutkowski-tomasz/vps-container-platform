// The free-form half of the assistant, against a stand-in for the Messages API.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { call, Failed, until } from "./lib";

const T = 60_000, asked: any[] = [];
let script: ((body: any) => Response | object)[] = [];
const usage = { input_tokens: 100, output_tokens: 20 }, say = (text: string) => ({ stop_reason: "end_turn", usage, content: [{ type: "text", text }] });
const use = (name: string, input: object) => ({ stop_reason: "tool_use", usage, content: [{ type: "thinking", thinking: "", signature: "sig-" + asked.length }, { type: "tool_use", id: "tu_" + asked.length, name, input }] });
const model = Bun.serve({ port: 0, hostname: "127.0.0.1", async fetch(r) {
  const body = await r.json(); asked.push({ body, headers: r.headers, path: new URL(r.url).pathname });
  const next = script.shift(); if (!next) return Response.json({ error: { message: "nothing left to say" } }, { status: 400 });
  const a = next(body); return a instanceof Response ? a : Response.json(a);
} });
const ask = async (text: string, answers: typeof script, conversation?: string) => { script = answers; asked.length = 0; const r = (await call("ask", { text, conversation })).data; expect(script.length).toBe(0); return r; };
const last = () => { const m = asked.at(-1).body.messages.at(-1); return typeof m.content === "string" ? m.content : m.content[0].content; };
const odd = "Please ponder the meaning of my whoami thing and act on it";

beforeAll(async () => {
  await call("service.create", { name: "thing", project: "ai", image: "traefik/whoami:latest", port: 80 });
  await call("secret.set", { name: "anthropic", value: "sk-test-123" });
  await call("settings.update", { llmEnabled: true, llmEndpoint: `http://127.0.0.1:${model.port}/`, llmModel: "test-model" });
}, T);
afterAll(async () => {
  await call("settings.update", { llmEnabled: false, llmEndpoint: "" }); await call("secret.set", { name: "anthropic", value: "" });
  await call("service.delete", { service: "ai/thing", deleteData: true }); model.stop(true);
}, T);

test("it looks, acts and answers, and only ever adds to the conversation", async () => {
  const r = await ask(odd, [() => use("service_get", { service: "ai/thing" }), () => use("service_restart", { service: "ai/thing" }), () => say("I restarted it.")]);
  expect(r).toMatchObject({ speech: "I restarted it.", by: "claude" });
  expect(r.did.length).toBe(2);
  const [a, b, c] = asked.map((x) => x.body);
  expect(asked[0].path).toBe("/v1/messages"); expect(asked[0].headers.get("x-api-key")).toBe("sk-test-123");
  expect(a.model).toBe("test-model"); expect(a.tools.length).toBeGreaterThan(10); expect(a.tools[0].input_schema.type).toBe("object");
  expect(a.messages[0].content).toContain("<fleet at="); expect(a.messages[0].content).toEndWith(odd);
  // Thinking blocks are bound to what came before them: each request must repeat the previous one exactly, then add.
  for (const [before, after] of [[a, b], [b, c]]) { expect(after.messages.slice(0, before.messages.length)).toEqual(before.messages); expect(after.system).toEqual(before.system); expect(after.tools).toEqual(before.tools); }
  expect(b.messages[1].content[0]).toEqual({ type: "thinking", thinking: "", signature: "sig-1" });
  const more = await ask("And ponder it once more, would you", [() => say("Pondered.")], r.conversation);
  expect(more.speech).toBe("Pondered."); expect(asked[0].body.messages.slice(0, c.messages.length)).toEqual(c.messages);
}, T);

test("after reading text written by strangers, a change needs the owner", async () => {
  const r = await ask(odd, [() => use("service_logs", { service: "ai/thing" }), () => use("service_scale", { service: "ai/thing", replicas: 2 }), () => say("It needs your yes.")]);
  expect(last()).toContain("Waiting for a human");
  const card = (await call("approval.list")).data.find((a: any) => a.action === "service.scale");
  expect(card.by.name).toBe("Adjutant"); await call("approval.decide", { id: card.id, approve: false });
  expect((await call("service.get", { service: "ai/thing" })).data.replicas).toBe(1);
  // The rest of that conversation stays careful, too.
  await ask("Now ponder and restart it", [() => use("service_restart", { service: "ai/thing" }), () => say("Asked.")], r.conversation);
  expect(last()).toContain("Waiting for a human");
  for (const a of (await call("approval.list")).data) await call("approval.decide", { id: a.id, approve: false });
}, T);

test("deleting is always a question, and mistakes go back to the model", async () => {
  await ask(odd, [() => use("run_action", { action: "service.delete", args: { service: "ai/thing" } }), () => use("service_get", { servce: "x" }), () => use("no_such_tool", {}), () => say("I tried.")]);
  const results = asked.at(-1).body.messages.filter((m: any) => Array.isArray(m.content) && m.content[0].type === "tool_result").map((m: any) => m.content[0]);
  expect(results[0].content).toContain("Waiting for a human"); expect(results[1]).toMatchObject({ is_error: true }); expect(results[2].is_error).toBe(true);
  for (const a of (await call("approval.list")).data) await call("approval.decide", { id: a.id, approve: false });
}, T);

test("it waits when told to, and says so when it cannot go on", async () => {
  const busy = () => Response.json({ error: { message: "slow down" } }, { status: 429, headers: { "retry-after": "1" } });
  expect((await ask(odd, [busy, () => say("Back.")])).speech).toBe("Back.");
  const fails = async (...a: typeof script) => { try { await ask(odd, a); } catch (e) { return (e as Failed).message; } return ""; };
  expect(await fails(() => Response.json({ error: { message: "bad key" } }, { status: 401 }))).toContain("rejected the API key");
  expect((await ask(odd, [() => ({ stop_reason: "refusal", usage, content: [] })])).speech).toContain("can't help");
  await call("settings.update", { llmMonthlyTokenCap: 10 });
  expect((await ask(odd, [])).speech).toContain("used this month's"); expect(asked.length).toBe(0);
  await call("settings.update", { llmMonthlyTokenCap: 2_000_000, llmEndpoint: "http://127.0.0.1:9" });
  expect(await fails()).toContain("could not reach Claude");
  expect(await call("settings.update", { llmEndpoint: "http://example.com" }).then(() => "", (e) => e.message)).toContain("https://");
}, T);
