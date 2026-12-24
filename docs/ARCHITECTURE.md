# How Adjutant works

One program, `adj`, is everything: control plane, node agent, reverse proxy, command line and MCP server. The first
server runs `adj server`; every other one runs `adj agent`. There is no separate database, queue, proxy or cache
to install, monitor or pay memory for.

```
 people ── browser ─┐                       ┌─ edge :80 :443   route → wake → forward
 agents ── MCP ─────┤   control plane       │
 scripts ─ adj ─────┼─► one action registry ─► desired state ──► node agent ──► Docker
 github ── webhook ─┘   SQLite, in memory   │      (local or over one outbound WebSocket per server)
                                            └─ gate :7443      pinned mutual TLS between servers
```

## Desired state, not commands

The control plane never tells a server to "start a container". It sends each node the full list of what should run
there (`NodeSpec` in `Contracts/Wire.cs`), and the node works towards it (`Node/Reconciler.cs`). The node wakes up on
Docker events and on new specs, with a slow sweep every minute as a safety net.

What follows from that:

- The control plane can restart, upgrade or be gone for a day. Apps keep serving, sleeping, waking and restarting.
- A crashed container, a deleted container and a rebooted server are the same case: the state differs, so fix it.
- A message lost on the way does not matter, because the next one says everything again.

## A release

`queued → building → rolling → live`, each step written to the database before the work starts (`Server/Deployer.cs`).

1. **Build.** On the node that will run it, one at a time and at low priority. A Dockerfile is used if there is one;
   otherwise `Node/Detect.cs` recognises the project and writes one. Static output needs no container at all.
   For a ready-made image this step only asks the registry which exact image the tag means today. The release is
   pinned to that digest, so `latest` really updates and a rollback really goes back.
2. **Roll.** The node starts the new container beside the old one, checks its health over the network (nothing has to be
   installed in the image), switches traffic, lets open requests finish, then stops the old one. A service with volumes
   or a fixed host port cannot run twice, so there the old one stops first.
3. **Fail safely.** If the new one never becomes healthy the old one simply stays, and the last output of the failed one
   is attached to the release.

## The edge

Every node answers on 80 and 443 for every service, so DNS can point at any of them or all of them
(`Edge/Edge.cs`, built on YARP). Requests for a service on another node go through the gate. Order of work for one
request: ACME challenge, route, HTTPS redirect, visitor limit, password, redirect, then static file, local container or
other node.

- **Sleep.** A service that nobody visits is stopped after a while and costs no memory. The first request is held, the
  container is started, and the request goes through. The same works between services: a neighbour that calls a sleeping
  one wakes it. Databases are never put to sleep.
- **Static sites** are unpacked files, sent with `sendfile` and precompressed variants.
- **Retries** happen only when no connection was made, so a request is never sent twice.
- **Certificates** come from Let's Encrypt over HTTP-01 (`Server/Acme.cs`) and are handed to every node.

## Between servers

`Edge/Gate.cs`. Each server has one self-signed certificate. The control plane tells every server the fingerprints of
the others, and both ends check them, so there is no VPN, no shared secret and no certificate authority to run. Agents
dial out to the control plane, which means a server behind NAT works and no SSH port has to be open.

### Moving

A service without data starts on the new server first, and the old copy stops once the new one answers. A database, an app
with volumes or a stack cannot run twice, so `Server/Mover.cs` does it in this order:

1. The new server pulls the images and creates networks, folders and volumes. The service works on meanwhile.
2. It stops. Its files are packed, travel through the control plane, and are unpacked in the new place.
3. It starts there, and the apps that use it learn the new address.

It stands still only during the second and third step: a few seconds plus the time its files take. The old server keeps
its copy. If anything fails before the third step, or the control plane is restarted, the service goes on where it was.

In the third step the new place becomes the right one, because somebody may have written there. The service goes back only
if it plainly failed to start without ever answering. If it is half up, or its server was out of sight meanwhile, it
stays, and an incident says so and when the old copy was made.

Going back then is your decision, because it can cost what was written since. `service.move` with `oldCopy=true` starts it
on the old copy and keeps the newer data where it is. The old server is asked first whether every volume and folder is
still there. This also works while the new server is dead. If that one is only cut off, it goes on with its own copy until
it hears of the change. A lost server cannot be removed while another one holds an old copy of something that was on it,
and neither end of a move can be removed before it is over, not even with `force`.

Folders of the server itself (`/srv/photos:/photos`) are not part of the copy, so a stack that uses one is refused before
anything stops. Volumes without a name travel too, but there is no going back to them. What an earlier version of the
stack used and the current one does not is left behind, and the answer names it. The old copy is removed when the service
is deleted with its data. Database files are tied to one kind of processor, so x64 and arm64 do not mix.
`node.drain withData=true` empties a whole server like this, one service after another.

## State

A fleet's whole state is a few hundred small documents. They live in memory and are written through to SQLite
(`Core/Store.cs`), so reads cost a dictionary lookup. Measurements are packed into binary blobs and rolled up from
raw to one minute to fifteen minutes; a year of one service takes under a megabyte.

Secrets are sealed with AES-256-GCM. The key is a file next to the database, never inside it.

## Doing little

| Instead of | Adjutant |
|---|---|
| polling Docker | listens to its events |
| sampling everything every few seconds | samples every 15 s, and every 2 s only while someone is looking |
| running `docker stats` or cAdvisor | reads cgroup files directly |
| one container per static site | serves files from the edge |
| keeping idle apps in memory | stops them and wakes them on demand |
| a JIT and reflection | compiled ahead of time to one native binary |
| animating the interface all the time | draws a frame only when something moved, and none in a hidden tab |

## One registry for people and agents

`Server/Actions*.cs` holds every action once: name, risk, description and argument types. The interface, `POST /api/{action}`,
`adj <action>`, the MCP tools, `/openapi.json` and the assistant are all generated from it, so an agent can do exactly
what a person can, within its limits.

- **Risk** is `read`, `write` or `destructive`. A token has a ceiling, and may be tied to one project.
- **Above the ceiling** a call is not refused but becomes a question. A person sees the exact arguments (secrets masked) and
  allows or refuses. Agents cannot decide approvals, not even with a full token.
- **A compose file can ask for the whole server**: privileged mode, the Docker socket, host folders, another project's
  volumes. `Server/Reach.cs` names every such wish, and only a person, or a token trusted with the entire fleet, can grant
  it. 300 of the 340 catalogue apps ask for nothing of the kind.
- **A Telegram chat can give orders** once a signed-in person has paired it with a code shown on their screen. It obeys one
  account in one private chat, buttons work once and for thirty minutes, an order that waited more than five minutes is not
  carried out, and answers that are secrets are not sent. Only a person can connect one, never an agent.
- **Wrong arguments are refused.** An unknown, misspelt or repeated name is an error and never ignored, so an agent cannot
  report a change that did not happen, and an approval cannot show less than what will run.
- **A yes means what was just said.** The assistant asks about one thing at a time and the next message answers it. A
  request that is too long for a chat can only be allowed in the control room.
- **Everything is recorded** with who did it. Credentials never enter that record.
- **MCP** offers the dozen tools an agent needs every day plus two that find and run everything else, so connecting
  costs about 3,000 tokens instead of one schema for each of the 60 actions.

## The assistant

Most of what people say to a control room is one of a few dozen sentences. Those are understood on the server by plain
rules (`Assist/Assistant.cs`), in milliseconds and for free. Only what the rules do not understand goes to Claude, if a
key was added, with the same action registry as tools and a monthly token limit. Log output and other text written by
apps is marked as untrusted; after reading any, the model may still look around, but whatever it wants to change becomes a
proposal for you to confirm.

## When things break

| What | Happens |
|---|---|
| A container crashes or runs out of memory | Restarted with growing pauses. An incident says why, with its last output |
| The control plane stops | Everything keeps running and serving. No releases or alerts until it is back |
| A server falls silent | After 90 seconds its services start elsewhere. Those with data wait for it, because their data is there |
| Every server falls silent at once | Probably the control plane's own network, so it waits ten minutes before moving anything |
| A registry is down | Images already on the server are used |
| The first server is lost | `adj recover` rebuilds it from object storage, see below |

### Rebuilding a lost control plane

Connect object storage, then run `sudo adj recovery-key` once and keep what it prints in a password manager. Every night
the state, the uploaded sources and the database backups are copied away. On a new server:

```sh
sudo adj recover --endpoint https://… --bucket … --access-key …   # asks for the secret key and the recovery key
sudo adj rehome https://NEW-ADDRESS:7700                           # on each other server, if there is no domain name
```

It takes over the identity the other servers trust, builds again what was built on the lost machine, and restores each
database from its latest backup. Services whose only copy of data was on the lost machine are listed, not hidden.

## Security model

- The control plane has root on every server, through Docker. Treat its password and `master.key` accordingly.
- Apps are kept apart by one network per project, fewer capabilities than Docker's default, and memory and process limits. That is container
  isolation, not virtual machines: do not host strangers' code.
- Volumes and stacks are copied with their processes frozen (`docker pause`), so all files are from one moment, as after a
  power cut, and are compressed after the service goes on. What a program holds only in memory, such as a cache that has
  not been written out, is not part of the copy. A copy that could fill the disk is refused, and says so.
- Backups in object storage are compressed, not encrypted. Secrets inside the state are. Use a private bucket.
- A token that may change things can point a service at any Git address, also one inside your network. What answers there
  has to be a Git repository, so it cannot be read this way, but it can be asked.
- A webhook has a signature but no expiry, so whoever recorded one can cause the same release again.
- Visitor limits and logs see the address that connects, or the visitor's own behind Cloudflare. Behind any other CDN it is
  the CDN's.

## Finding your way around

| Path | What |
|---|---|
| `src/Adjutant/Contracts` | documents and messages, the vocabulary of everything else |
| `src/Adjutant/Core` | store, encryption, S3, JSON |
| `src/Adjutant/Node` | what runs on every server: reconciler, builder, Docker client, sampler |
| `src/Adjutant/Edge` | proxy, static sites, certificates, limits, gate |
| `src/Adjutant/Server` | what runs on the first server: actions, releases, scheduling, clouds, recovery |
| `src/Adjutant/Assist` | assistant, advisor, briefing, MCP |
| `src/Adjutant/Http` | panel, sign-in, live updates, webhooks |
| `web` | the control room (SolidJS); `web/src/simulator.ts` is a whole fake fleet for the demo |
| `tests/e2e` | tests against a real control plane and a real Docker |
| `docs/REFERENCE.md` | what we learned from reading Dokploy and Coolify |
