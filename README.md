# Adjutant

Your own small cloud on cheap servers. One 24 MB program turns a €5 VPS into a place where you and your agents deploy
apps, sites and databases, add and remove servers, watch everything, and just say what you want.

![The bridge: every ring is a server, every arc a service](docs/images/bridge.png)

Each ring is a server and each arc a service, as long as the memory it reserves and as bright as it is busy. The
sparks are requests. Click an arc to open it, or drag it to another ring to move it there.

## Start

You need a Linux server with systemd (x64 or arm64) and 1 GB of memory. There is no published release yet, so
[build adj](#work-on-it) or take `adj-linux-x64` or `adj-linux-arm64` from the latest green run under *Actions*, and copy it over:

```sh
scp artifacts/adj scripts/install.sh root@your-server:
ssh root@your-server ADJ_BINARY=./adj sh install.sh      # installs Docker if needed, then adj; prints a setup link
```

Once a `v*` tag has produced a release, this does the same: `curl -fsSL https://github.com/rutkowski-tomasz/vps-container-platform/releases/latest/download/install.sh | sudo sh`.
Run it again to update; visitors do not notice.

Open the link, create your account and leave *Get free HTTPS certificates* on. Then deploy something, from the browser
or from a project folder:

```sh
adj login https://adjutant.1-2-3-4.sslip.io              # your server's address with dashes, or a domain you set
adj up                                                   # builds the folder and gives it an address
```

More servers: *Servers → Add a server* gives you one command to paste, or orders one at Hetzner for you.

## What it does

| | |
|---|---|
| **Deploy** | git push, a folder, an image, a compose file, or one of 340 ready-made services. Languages are recognised, a Dockerfile is optional. Preview per pull request |
| **Release** | the new version takes over once it is healthy, without a dropped request. A failed one never replaces the old one. One click back |
| **Serve** | HTTPS on its own, static sites without a container, password and visitor limits per address, requests go to whichever server runs the app |
| **Sleep** | apps nobody visits are stopped and cost nothing; the next visitor waits about a second |
| **Data** | Postgres, MySQL, MariaDB, Redis and MongoDB, with daily backups to any S3 storage and restore. Apps and compose stacks too: all volumes at one moment, without a failed request |
| **Fleet** | servers join with one command and no open SSH port. Services move by themselves when one dies, and on command with all their data. Servers can be ordered and cancelled as needed, within a budget |
| **Watch** | charts, logs, terminal, and problems explained in a sentence, sent by email or to Discord, Slack, Telegram, ntfy or a webhook |
| **Save** | tells you what costs too much: oversized limits, sleepy apps, a server you could do without |

## Talk to it

![Asking why a release failed](docs/images/ask.png)

Press `/` and type, or use the microphone. "restart api", "logs of db", "what needs me?", "why did the last release fail?".
Everyday sentences are understood on your server, instantly and without a model. If you add a Claude API key, the
rest goes to Claude, up to a monthly limit you set. It uses Claude Opus 5.6, which needs an Anthropic organization with 30-day data
retention; *Settings → Assistant* takes any other model. Whatever cannot be undone is proposed, never just done.

Away from your desk, the same assistant answers in a Telegram chat: *Settings → Assistant → On your phone*. Problems and
your agents' requests arrive there with buttons, and it obeys only the person who paired the chat.

## For agents

```sh
claude mcp add --transport http adjutant https://adjutant.1-2-3-4.sslip.io/mcp --header "Authorization: Bearer adj_…"
claude mcp add adjutant -- adj mcp                       # without HTTPS certificates: through adj, after adj login
```

Create the token under *Agents*. It has a ceiling (look, change, or anything) and can be tied to one project. What goes beyond it
becomes a question for you, with the exact request, instead of an error for the agent. Everything is recorded by name.

There is also `adj mcp` over stdio, `adj <action> --json`, `POST /api/{action}`, `/openapi.json`, `/llms.txt`, and
`adj manifest.plan` / `manifest.apply` for keeping a project in a file.

## How little it needs

Control plane, agent and proxy together, at rest with ten running services:

| Memory | Processor | Start to first answer | Size |
|---|---|---|---|
| 43 MB, 17 MB of it private | 0.03 % of one core | about half a second | one file of 24 MB |

The proxy with one processor core, 64 connections and answers of 1 KB over plain HTTP:

| | Requests per second | 99 % answered within |
|---|---|---|
| nginx | 43,277 | 2.2 ms |
| **Adjutant** | **23,011** | **4.3 ms** |
| Traefik 3 | 14,301 | 14.9 ms |
| Caddy 2 | 11,062 | 13.0 ms |

Freshly installed on the same machine, with nothing deployed yet:

| | Processes | Memory | Processor, share of one core |
|---|---|---|---|
| **Adjutant** | 1 | 34 MB | 0.03 % |
| Dokploy 0.31 | 12 | 340 MB | 0.3 % |
| Coolify 4.7 | 34 | 498 MB | 6 %, part of it for failed attempts to reach its own server in the test setup; its proxy was not running |

All on the same machine with four 2.1 GHz cores, so compare the rows with each other and not with numbers from elsewhere.
HTTPS and HTTP/2 were not measured. Memory is counted
with shared pages divided among processes in the last table, and in full in the first. The method, the scripts and every round are in [tests/bench](tests/bench/RESULTS.md).

## More

- [How it works](docs/ARCHITECTURE.md), including what happens when things break and how to rebuild a lost control plane
- [What we learned from Dokploy and Coolify](docs/REFERENCE.md)
- [Licences of what is included](NOTICE)

## Work on it

.NET 10 SDK and Bun. The interface is compiled into the program.

```sh
cd web && bun install && bun run build && cd ..          # `bun run demo` makes a page with a simulated fleet instead
scripts/build-sqlite.sh                                   # once: SQLite as a static library
dotnet publish src/Adjutant -c Release -o artifacts       # → artifacts/adj
tests/e2e/run.sh test                                     # against real Docker; do not run it next to a real installation
```

---

# 🎼 The Terraform setup this grew from

Compute on cloud is a bit overpriced for side-projects. So here is a simple terraform setup for a <ins>**docker swarm on Hetzner VPS**</ins> (4.66€/mo for 4GB + 2vCPU 👌🏻). It uses cloud-init to automate creation:
- server, with public IPv4
- access and deploy users
- firewall
- docker swarm

## 🪴 Provision

Create a Hetzner token in **Security > API Tokens** and put `hcloud_token = YOUR_TOKEN` into `terraform.tfvars` file.

```sh
terraform init
terraform apply -auto-approve
```

## 🔐 SSH into

```sh
terraform output -raw access_key | ssh-add - <<< "access@$(terraform output -raw ip)"
ssh access@$(terraform output -raw ip)
```

## 🐳 Deploy docker stack

```sh
terraform output -raw deploy_key | ssh-add - <<< "deploy@$(terraform output -raw ip)"
docker context create vps --docker "host=ssh://deploy@$(terraform output -raw ip)"
docker context use vps
docker stack deploy -c compose.yaml example
```

# 🛣️ Roadmap

Infra:
- Stack monitoring
- Domain name setup
- platform arm64 integration

Gateway:
- Load balancing
- Reverse proxy
- Rate limiting
- Auth
- Https setup
- traefik vs YARP

Frontend:
- FE hosting
- CloudFront + s3 (terraform)

Services (lightweight example with opentelemetry)
- At least 2 downstreams
- Dotnet 9
- Express
- database hosting, S3 backups, monitoring.