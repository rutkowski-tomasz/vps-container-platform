// Credentials must not turn up where people and read-only tokens look: the activity log, approval cards, the live
// socket, other tokens' answers, or the database file.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { call, DATA, root, URL_, until } from "./lib";

const T = 120_000;
const drop = (s: string) => call("service.delete", { service: "hush/" + s, deleteData: true }).catch(() => {});
beforeAll(async () => { await Promise.all(["db", "app", "stack"].map(drop)); }, T);
afterAll(async () => { await Promise.all(["db", "app", "stack"].map(drop)); await call("secret.set", { name: "hush", value: "" }).catch(() => {}); }, T);

const listen = (token: string) => {
  const heard: string[] = [];
  const ws = new WebSocket(URL_.replace("http", "ws") + "/api/live", { headers: { authorization: `Bearer ${token}` } } as any);
  ws.onmessage = (m) => heard.push(String(m.data));
  return { heard, close: () => ws.close(), ready: until("the live socket", async () => heard.length > 0) };
};

test("nothing that reveals or accepts a credential leaves it in plain sight", async () => {
  const began = Date.now() - 1000;
  const reader = (await call("token.create", { name: "hush-reader", scope: "read", askAbove: false })).data;
  const agent = (await call("token.create", { name: "hush-agent", scope: "read", askAbove: true })).data;
  const windows = [listen(root), listen(reader.token), listen(agent.token)];
  await Promise.all(windows.map((w) => w.ready));
  const secrets: Record<string, string> = { readerToken: reader.token, agentToken: agent.token };

  // By a person
  await call("database.create", { engine: "redis", name: "db", project: "hush" });
  const url = (await call("database.url", { service: "hush/db" })).text;
  secrets.dbPassword = url.match(/redis:\/\/:([^@]+)@/)![1];
  await call("secret.set", { name: "hush", value: (secrets.stored = "stored-9f2c1b7a"), host: "git.example.com" });
  await call("node.join", { name: "hush-node" }).then((r) => (secrets.invite = r.text.match(/\/join\/([^ ]+)/)![1]));
  await call("service.create", { name: "app", project: "hush", image: "traefik/whoami", port: 80, domain: "hush.localhost", env: { API_KEY: (secrets.env = "env-51c0a77e"), UPSTREAM: `http://ada:${(secrets.url = "url-77aa01cd")}@example.com/` } });
  await call("service.exec", { service: "hush/db", command: `echo ${(secrets.typed = "typed-04bbd1e2")}` });
  await call("domain.add", { service: "hush/app", host: "hush2.localhost", basicAuth: `ada:${(secrets.basic = "basic-6620fe11")}` });
  await call("compose.deploy", { name: "stack", project: "hush", yaml: `services:\n  web:\n    image: traefik/whoami\n    environment:\n      ADMIN_PASSWORD: ${(secrets.yaml = "yaml-a81b33c9")}\n` });
  // Mistyped, so the value ends up in an error message
  await call("service.update", { service: "hush/app", env: { [`DB_PASSWORD=${(secrets.typo = "typo-c3d4e5f6")}`]: "" } }).catch(() => {});

  // By an agent that has to ask
  const ask = async (action: string, args: object) => (await call(action, args, { token: agent.token })).data.approval as string;
  const wantUrl = await ask("database.url", { service: "hush/db" });
  const wantToken = await ask("token.create", { name: "hush-made-by-agent", scope: "read" });
  const pending = [
    wantUrl, wantToken,
    await ask("secret.set", { name: "hush", value: (secrets.asked = "asked-18e7d2f0") }),
    await ask("storage.set", { endpoint: "https://s3.example.com", bucket: "b", accessKey: (secrets.accessKey = "access-3c3c9e01"), secretKey: (secrets.secretKey = "secret-5b1f0d2e") }),
    await ask("registry.set", { host: "ghcr.io", username: "ada", password: (secrets.registry = "registry-e9812fd4") }),
    await ask("channel.add", { type: "discord", target: "https://discord.example.com/" + (secrets.channel = "channel-0d5e8a13") }),
    await ask("channel.add", { type: "email", target: `smtp://me:${(secrets.mail = "mail-77c1f3aa")}@smtp.example.com?from=a@example.com&to=b@example.com` }),
    await ask("service.update", { service: "hush/app", env: { SESSION_SECRET: (secrets.askedEnv = "askedenv-7e7e1c20"), PLAIN: "fine" } }),
    await ask("compose.deploy", { name: "x", project: "hush", yaml: `services: { web: { image: x, environment: { DB_PASSWORD: "${(secrets.askedYaml = "askedyaml-66d1b0aa")}" } } }` }),
  ];
  expect(pending.every((p) => p.startsWith("apr_"))).toBe(true);
  const cards = await call("approval.list");
  expect(cards.text).toContain("Store the credential hush");
  expect(cards.text).toContain("SESSION_SECRET");

  // The one who asked gets the answer; nobody else does.
  await call("approval.decide", { id: wantUrl, approve: true });
  const made = await call("approval.decide", { id: wantToken, approve: true });
  expect((await call("approval.get", { id: wantUrl }, { token: agent.token })).text).toContain(secrets.dbPassword);
  secrets.made = (await call("approval.get", { id: wantToken }, { token: agent.token })).text.match(/adj_\w+/)![0];
  await expect(call("approval.get", { id: wantUrl }, { token: reader.token })).rejects.toThrow(/another token/);
  for (const id of pending.slice(2)) await call("approval.decide", { id, approve: false });
  await Bun.sleep(500);

  const places: Record<string, string> = {
    "activity.list": JSON.stringify((await call("activity.list", { limit: 200 }))),
    "approval.list": JSON.stringify(cards),
    "approval.decide": JSON.stringify(made),
    "approval.get by a person": JSON.stringify([await call("approval.get", { id: wantUrl }), await call("approval.get", { id: wantToken })]),
    "service.get by a reader": JSON.stringify([await call("service.get", { service: "hush/app" }, { token: reader.token }), await call("service.get", { service: "hush/stack" }, { token: reader.token })]),
    "live, person": windows[0].heard.join("\n"), "live, reader": windows[1].heard.join("\n"), "live, agent": windows[2].heard.join("\n"),
    "the server's log": readFileSync(join(DATA, "adj.log"), "latin1"),
  };
  for (const f of readdirSync(DATA).filter((f) => /\.db(-wal|-shm)?$/.test(f))) places[f] = readFileSync(join(DATA, f), "latin1");
  expect(Object.keys(places).some((p) => p.endsWith(".db"))).toBe(true);
  expect(windows.every((w) => w.heard.length > 3)).toBe(true);

  // Literal passwords inside a compose file are the user's own text, kept in the database as written.
  const found = Object.entries(places).flatMap(([place, text]) => Object.entries(secrets).filter(([name, v]) => text.includes(v) && !(place.includes(".db") && name === "yaml")).map(([name]) => `${name} in ${place}`));
  expect(found).toEqual([]);

  // An approval is between the asker and the people who decide.
  expect(places["live, reader"]).not.toContain('"kind":"approval"');
  expect(JSON.parse(windows[1].heard[0]).approvals).toEqual([]);
  expect(places["live, agent"]).toContain(wantUrl);
  // And the log reads like sentences, not like instructions to a program.
  const lines = (await call("activity.list", { limit: 200 })).data.filter((a: any) => new Date(a.at).getTime() >= began).map((a: any) => a.text) as string[];
  expect(lines).toContain("Created hush/app.");
  expect(lines).toContain("Created a token for hush-reader, for read actions.");
  expect(lines).toContain("Denied hush-agent: Store the credential hush.");
  expect(lines.filter((l) => /deployment\.log|adj up|PUT a|^Ran \w+\.\w+/.test(l))).toEqual([]);
  windows.forEach((w) => w.close());
  for (const t of (await call("token.list")).data) if (t.name.startsWith("hush-")) await call("token.revoke", { id: t.id });
}, T);

test("what is reserved on a node follows its services on the live socket", async () => {
  await drop("app");
  const w = listen(root); await w.ready;
  const seen = () => w.heard.map((m) => JSON.parse(m)).map((m) => (m.t === "hello" ? m.nodes[0] : m.t === "put" && m.kind === "node" ? m.item : undefined)?.committedMb as number | undefined).filter((x) => x !== undefined);
  const right = async (what: string) => {
    const from = seen().length;
    await until(what, async () => { const now = (await call("node.list")).data[0].committedMb; return seen().length > from && Math.abs(seen().at(-1)! - now) <= Math.max(1, now * 0.03) + 1; }, 10);
  };
  await call("service.create", { name: "app", project: "hush", image: "nginx:alpine", port: 80, domain: "none", memoryMb: 640 });
  await right("the new reservation");
  await drop("app");
  await right("it to be released again");
  w.close();
}, T);

test("a proposal is a question, and its button a short label", async () => {
  await call("database.create", { engine: "redis", name: "db", project: "hush" }).catch(() => {});
  const a = (await call("ask", { text: "delete hush/db" })).data;
  expect(a.speech).toBe("Shall I delete db? What it has stored is kept.");
  expect(a.proposal).toMatchObject({ action: "service.delete", summary: "Delete db" });
}, T);
