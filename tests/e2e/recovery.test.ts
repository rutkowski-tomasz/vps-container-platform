// The first server burns down. A new one takes over from the nightly copy and the recovery key.
// Run alone: it wipes the control plane under test and every volume it made.
import { afterAll, expect, test } from "bun:test";
import { readFileSync, rmSync } from "node:fs";
import { call, DATA, edge, sh, until, upload, URL_ } from "./lib";

const T = 240_000, bin = process.env.ADJ_BIN!, s3 = "http://127.0.0.1:9904";
const ctl = (cmd: string, env: object = {}) => { const r = Bun.spawnSync([process.env.ADJ_RESTART!, cmd], { env: { ...process.env, ...env } }); if (r.exitCode) throw new Error(r.stdout.toString()); };
afterAll(async () => { sh("docker", "rm", "-f", "e2e-s3r"); });

test("a new server becomes the old one", async () => {
  sh("docker", "rm", "-f", "e2e-s3r");
  expect(sh("docker", "run", "-d", "--name", "e2e-s3r", "-p", "127.0.0.1:9904:7070", "--entrypoint", "sh", "versity/versitygw", "-c", "mkdir -p /d/backups && exec versitygw --access key --secret verysecret posix /d").code).toBe(0);
  await until("object storage", async () => (await fetch(s3)).status > 0);
  await call("storage.set", { endpoint: s3, bucket: "backups", accessKey: "key", secretKey: "verysecret", region: "us-east-1" });
  await call("database.create", { engine: "postgres", name: "db", project: "rec" });
  await call("service.create", { name: "site", project: "rec", upload: true, deploy: false });
  await call("service.deploy", { service: "rec/site", upload: await upload({ "index.html": "still here" }) });
  await call("service.create", { name: "web", project: "rec", image: "traefik/whoami", port: 80, env: { TOKEN: "s3cret-value" } });
  await call("service.create", { name: "files", project: "rec", image: "traefik/whoami", port: 80, volumes: { data: "/data" } });
  const sql = async (q: string, token?: string) => (await call("service.exec", { service: "rec/db", command: `psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atc "${q}"` }, { token })).text;
  await sql("create table t(x int); insert into t values (42)");
  await call("backup.run", { service: "rec/db" });
  await call("backup.platform");
  const site = (await call("service.get", { service: "rec/site" })).data.domains[0].host as string;
  expect(site).toContain("127-0-0-1");
  const ids = (await call("service.list", { project: "rec" })).data.map((x: any) => x.id as string);
  const key = sh(bin, "recovery-key").out, identity = readFileSync(`${DATA}/panel.pfx`);

  ctl("kill");
  const mine = sh("docker", "ps", "-aq", "--filter", "label=adj.svc").out.split("\n").filter(Boolean);
  const volumes = sh("docker", "volume", "ls", "-q", "--filter", "name=svc-").out.split("\n").filter(v => ids.some((i: string) => v.startsWith(i.replace("_", "-") + "-")));
  expect(mine.length).toBeGreaterThan(2); expect(volumes.length).toBeGreaterThan(1);
  sh("docker", "rm", "-f", ...mine); sh("docker", "volume", "rm", ...volumes);
  for (const f of ["state.db", "state.db-wal", "state.db-shm", "master.key", "panel.pfx", "local-token", "node", "blobs", "logs"]) rmSync(`${DATA}/${f}`, { recursive: true, force: true });

  // A fresh installation is already running on the new server when somebody remembers the backup.
  ctl("start", { ADJ_IP: "127.0.0.2" }); ctl("stop");
  const recover = (k: string) => { const r = Bun.spawnSync([bin, "recover", "--data", DATA, "--endpoint", s3, "--bucket", "backups", "--region", "us-east-1", "--access-key", "key"], { env: { ...process.env, ADJ_S3_SECRET: "verysecret", ADJ_RECOVERY_KEY: k } }); return { code: r.exitCode, out: r.stdout.toString() + r.stderr.toString() }; };
  expect(recover(Buffer.alloc(32, 7).toString("base64")).out).toContain("different control plane");
  const done = recover(key);
  expect(done.out).toContain("The control plane is back"); expect(done.code).toBe(0);
  expect(readFileSync(`${DATA}/panel.pfx`).equals(identity)).toBe(true); // other servers keep trusting it
  ctl("start", { ADJ_IP: "127.0.0.2" });

  const token = readFileSync(`${DATA}/local-token`, "utf8").trim();
  const moved = site.replace("127-0-0-1", "127-0-0-2");
  await until("the uploaded site under its new address", async () => (await (await edge(moved)).text()) === "still here", 60);
  await until("the data", async () => (await sql("select x from t", token)).endsWith("42"), 60);
  await until("everything", async () => (await call("service.list", { project: "rec" }, { token })).data.every((s: any) => s.state === "running"), 60);
  const web = (await call("service.get", { service: "rec/web" }, { token })).data;
  expect(sh("docker", "inspect", "-f", "{{.Config.Env}}", sh("docker", "ps", "-q", "--filter", `label=adj.svc=${web.id}`).out).out).toContain("TOKEN=s3cret-value"); // opened with the recovered key
  const open = await until("the warning", async () => { const l = (await call("incident.list", {}, { token })).text; return /had no backup elsewhere/.test(l) && l; }, 30);
  expect(open).toContain("rec/files");
  for (const s of ["db", "site", "web", "files"]) await call("service.delete", { service: "rec/" + s, deleteData: true }, { token });
  await call("storage.set", { endpoint: "", bucket: "", accessKey: "", secretKey: "" }, { token }); // it ends with this test
}, T);
