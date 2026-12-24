// Tags move. A release must not.
import { afterAll, beforeAll, expect, test } from "bun:test";
import { call, edge, sh, until } from "./lib";

const T = 120_000, reg = "127.0.0.1:9905", image = `${reg}/shop/app`, svc = "img/app";
const drop = async () => { await call("service.delete", { service: svc, deleteData: true }).catch(() => {}); sh("docker", "rm", "-f", "e2e-registry"); };
beforeAll(drop, T); afterAll(drop, T);
const push = (from: string) => { if (sh("docker", "image", "inspect", from).code) expect(sh("docker", "pull", "-q", from).code).toBe(0); sh("docker", "tag", from, `${image}:latest`); const r = sh("docker", "push", "-q", `${image}:latest`); expect(r.code).toBe(0); sh("docker", "rmi", `${image}:latest`); };
const body = async () => (await edge("img.localhost")).text();

test("deploying a moved tag brings the new image, rolling back the old one, and a dead registry stops neither", async () => {
  expect(sh("docker", "run", "-d", "--name", "e2e-registry", "-p", `${reg}:5000`, "registry:2").code).toBe(0);
  await until("the registry", async () => (await fetch(`http://${reg}/v2/`)).ok);
  push("traefik/whoami");
  await call("service.create", { name: "app", project: "img", image, port: 80, domain: "img.localhost" });
  await until("the first version", async () => (await body()).includes("Hostname:"));
  const first = (await call("service.get", { service: svc })).data;

  push("nginx:alpine");
  await call("service.deploy", { service: svc });
  await until("the second version", async () => (await body()).includes("Welcome to nginx"));
  await call("service.update", { service: svc, env: { MODE: "x" } }); // a new setting is not a reason to change the image
  expect(await body()).toContain("Welcome to nginx");
  await call("service.rollback", { service: svc });
  await until("the first version again", async () => (await body()).includes("Hostname:"));
  expect((await call("service.get", { service: svc })).data.name).toBe(first.name);

  sh("docker", "rm", "-f", "e2e-registry");
  const again = await call("service.deploy", { service: svc });
  await until("the newest copy that is already here", async () => (await body()).includes("Welcome to nginx"));
  expect((await call("deployment.log", { id: again.data.deployment.id })).text).toContain("Using the copy on this server");
  await call("service.rollback", { service: svc });
  await until("the exact older image, without asking anyone", async () => (await body()).includes("Hostname:"));
}, T);
