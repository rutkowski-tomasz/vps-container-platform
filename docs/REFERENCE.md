# Reference study: Dokploy and Coolify

Read before building Adjutant. Findings come from reading source, not from running either product:
Dokploy v0.31.13 (`13b2c14`) and Coolify (`28de2d2`). Paths are relative to each repository.

## What each one runs on a single server

| | Dokploy | Coolify | Adjutant |
|---|---|---|---|
| Processes | Node app, Postgres 16, Traefik, optional Go agent, optional Vector + cAdvisor | nginx, php-fpm, Horizon, Reverb, scheduler, Node terminal server, Postgres 15, Redis 7, Traefik/Caddy, Sentinel | one native binary |
| Reaching other servers | pooled SSH, generated bash (`utils/process/sshPool.ts`, `execAsync.ts`) | `ssh` with ControlMaster (`SshMultiplexingHelper.php`) | nodes dial out, one WebSocket each |
| Idle work | 15 s tunnel sync, 60 s metrics rollup, 30 s healthcheck | full PHP boot every minute (`Kernel.php:135`), 10 s healthcheck, about 12 hourly jobs | event-driven; 15 s sampling, 2 s only while someone is watching |

## What we kept

| Idea | Seen in | Here |
|---|---|---|
| Health-gated rolling release that keeps the old container on failure | Coolify `ApplicationDeploymentJob.php:3563` | every service, on the node itself |
| Skip the build when commit and build config are unchanged | Coolify `:1924` | same |
| Streaming dumps to S3, count-based retention | Dokploy `utils/backups/utils.ts` | dump to temp file, SigV4 upload, retention |
| Per-server build partitions, FIFO per service | Dokploy `queues/concurrency.ts` | one build per node; a newer push replaces a queued one |
| Compose templates with generated secrets | Coolify `templates/` | compatible importer, catalog bundled (Apache-2.0) |
| Token abilities, MCP | both | one action registry behind UI, HTTP, CLI and MCP |

## Weaknesses we designed against

| Weakness | Evidence | Answer |
|---|---|---|
| No reconciliation: status is only written by deploy code, a crash goes unnoticed | Dokploy `services/application.ts:252` | nodes reconcile towards a desired spec, driven by Docker events |
| Waiting deployments are lost on restart | Dokploy `queues/queueSetup.ts:92` | the row exists before the work does; the queue resumes at boot |
| Threshold alerts exist but nothing calls them | Dokploy `notifications/server-threshold.ts:29` | evaluated on ingest, no polling |
| Long jobs block every other job | Coolify `config/horizon.php:16` | builds run on nodes; the control plane never blocks on them |
| Each log line rewrites the whole log, O(n²) | Coolify `ApplicationDeploymentQueue.php:388` | append-only file per deployment |
| Health checks need curl inside the image | Coolify `:6425` | the node probes the container's address itself |
| Every stack container receives every stack secret | Coolify `parsers.php:3872` | Compose interpolation only; no blanket `env_file` |
| No SSH host key verification | Dokploy `sshPool.ts:33` | no SSH; nodes pin the control plane, peers pin each other |
| Webhooks trusted by URL alone for most providers | Dokploy `deploy/refresh-token.ts:51` | HMAC over the raw body for every provider |
| Charts need a live SSH round trip | Coolify `HasMetrics.php:49` | central rollups in compact SQLite blobs |
| Build cache pruned every night, then rebuilt | Dokploy `utils/docker/utils.ts:197` | cache kept under a size cap, pruned on disk pressure |

## What they have and Adjutant does not

| | Dokploy | Coolify | Adjutant |
|---|---|---|---|
| Several people | organizations, permissions, SSO, SCIM | teams, invitations, OAuth sign-in | one owner; agents and CI get tokens with limits |
| Git hosts | GitHub App, GitLab, Gitea, Bitbucket, Azure DevOps | GitHub App, GitLab | any host over https with a token, plus signed webhooks |
| Docker Swarm | yes | yes | no, it schedules by itself |
| More managed databases | libSQL | ClickHouse, KeyDB, Dragonfly, SQLite | the five common ones; others come from the catalogue, and are backed up as files |
| Alerts by email | yes | yes | no: Discord, Slack, Telegram, ntfy, webhook |
| Years in production | yes | yes | no |

## Coolify template format, as implemented by our importer

`compose` is base64 YAML. Values are generated once per name and shared across the stack.

| Variable | Value |
|---|---|
| `SERVICE_PASSWORD_X`, `_64` | 32 / 64 of `[A-Za-z0-9]` |
| `SERVICE_PASSWORDWITHSYMBOLS_X` | as above plus symbols |
| `SERVICE_USER_X`, `SERVICE_LOWERCASEUSER_X` | 16 of `[A-Za-z0-9]`, optionally lowercased |
| `SERVICE_BASE64_X`, `_64_`, `_128_` | 32 / 64 / 128 random alphanumerics (not base64, despite the name) |
| `SERVICE_REALBASE64_X`, `_64_`, `_128_` | base64 of 32 / 64 / 128 bytes |
| `SERVICE_HEX_32_X`, `_64_`, `_128_` | that many hex characters |
| `SERVICE_SUPABASEANON_X`, `SERVICE_SUPABASESERVICE_X` | HS256 JWT signed with `SERVICE_PASSWORD_JWT` |
| `SERVICE_URL_X[_PORT]`, `SERVICE_FQDN_X[_PORT]` | generated hostname, with or without scheme; an all-digit suffix is the port |
| `SERVICE_NAME_X` | the compose service name |

Extensions handled: `content:` on volumes, `is_directory` / `isDirectory`, `exclude_from_hc`.

One deliberate difference. Coolify derives the command by counting underscores, so
`SERVICE_PASSWORD_INFLUXDB_TOKEN` resolves to nothing. We match the longest known prefix, which
generates a value there.
