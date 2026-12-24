export type State = "pending" | "starting" | "running" | "asleep" | "degraded" | "failed" | "stopped";
export type Actor = { kind: "human" | "agent" | "assistant" | "webhook" | "system"; name: string; tokenId?: string };
export type Domain = { host: string; pathPrefix: string; port?: number; composeService?: string; redirectTo?: string; basicAuth?: string; rateLimit?: number; generated?: boolean };
export type Env = { key: string; value: string; secret?: boolean };
export type Job = { name: string; schedule: string; command: string; paused?: boolean; lastRun?: string; lastExit?: number };
/** [cpu milli, memory MB, requests/s, errors %, p50 ms, p95 ms, running] */
export type Load = number[];
export type Service = {
  id: string; project: string; name: string; kind: "app" | "static" | "database" | "compose"; engine?: string;
  source: { type: "image" | "git" | "upload" | "compose"; image?: string; repo?: string; branch?: string; path?: string; template?: string; keeps?: string[] };
  build: { mode: string; dockerfile?: string; buildCommand?: string; startCommand?: string; outputDir?: string };
  port?: number; command?: string; replicas: number; memoryMb: number; cpu: number; env: Env[]; volumes: { name: string; mountPath: string }[]; ports: { host: number; container: number }[];
  health: { path?: string; graceSeconds: number }; domains: Domain[]; jobs: Job[]; backup?: { schedule: string; keep: number; enabled: boolean };
  previews: { enabled: boolean }; previewOf?: string; previewNumber?: number; sleepAfterSeconds: number; autoDeploy: boolean; stopped: boolean; node?: string; placement: string[]; moving?: { to: string }; oldCopy?: { node: string; at: string }; activeDeployment?: string; webhookSecret?: string; createdAt: string;
  state: State; running: number; error?: string; urls: string[]; load?: Load; release?: number;
};
/** [cpu %, memory MB, disk GB, in KB/s, out KB/s, load, memory pressure %, io pressure %] */
export type Node = {
  id: string; name: string; status: "provisioning" | "online" | "offline" | "draining" | "deleting"; provider: string; serverType?: string; region?: string; ip: string; monthlyCost: number; cordoned: boolean; local: boolean;
  facts: { os: string; arch: string; kernel: string; docker: string; version: string; cpus: number; memoryMb: number; diskGb: number }; lastSeen?: string; load?: number[]; committedMb: number; capacityMb: number;
};
export type Release = { id: string; serviceId: string; number: number; status: "queued" | "building" | "shipping" | "rolling" | "live" | "failed" | "superseded" | "cancelled"; by: Actor; reason: string; commit?: string; commitMessage?: string; ref?: string; image?: string; site?: string; error?: string; detected?: string; createdAt: string; builtAt?: string; finishedAt?: string };
export type Incident = { id: string; kind: string; severity: "info" | "warning" | "critical"; subject: string; title: string; detail: string; evidence?: string; openedAt: string; resolvedAt?: string; acknowledged: boolean };
export type Approval = { id: string; action: string; args: string; summary: string; by: Actor; why?: string; status: "pending" | "approved" | "denied" | "expired"; createdAt: string; decidedBy?: string; result?: string };
export type Activity = { id: number; at: string; by: Actor; verb: string; subject?: string; text: string };
export type Backup = { id: string; serviceId: string; at: string; ok: boolean; bytes: number; still?: number; error?: string };
export type Token = { id: string; name: string; scope: "read" | "write" | "destructive"; askAbove: boolean; project?: string; createdAt: string; lastUsed?: string; expiresAt?: string };
export type Advice = { id: string; kind: "cost" | "risk"; title: string; detail: string; savesMonthly: number; freesMb: number; subject?: string; action?: string; args?: Record<string, unknown> };
export type Answer = { speech: string; by: "rules" | "claude"; conversation: string; go?: string; detail?: string; proposal?: { action: string; args: object; summary: string }; did?: string[]; choices?: string[] };
export type Series = { t: number[]; v: (number | null)[][] };
export type Reply<T = any> = { text: string; data: T; status: number };
export type Message = { t: string; [k: string]: any };
