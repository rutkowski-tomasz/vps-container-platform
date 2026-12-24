import type { Message, Reply } from "./types";

/** What the interface needs from a control plane. The demo implements the same three things in the browser. */
export interface Link {
  call(action: string, args?: object): Promise<Reply>;
  auth(step: string, body?: object): Promise<any>;
  connect(on: (m: Message) => void, online: (yes: boolean) => void): (m: object) => void;
}

export class Refused extends Error { constructor(public status: number, message: string, public data?: any) { super(message); } }

const post = async (path: string, body: object = {}) => {
  let r: Response;
  try { r = await fetch(path, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) }); }
  catch { throw new Refused(0, "The control plane does not answer. Check your connection, then try again."); }
  const j = await r.json().catch(() => ({ error: `The server answered ${r.status}.` }));
  if (!r.ok) throw new Refused(r.status, j.error, j.data);
  return { ...j, status: r.status };
};

export const http: Link = {
  call: (action, args) => post(`/api/${action}`, args) as Promise<Reply>,
  auth: async (step, body) => (step === "state" ? (await fetch("/api/auth/state")).json() : post(`/api/auth/${step}`, body)),
  connect(on, online) {
    let ws: WebSocket, wait = 400, closed = false;
    const queue: string[] = [];
    const open = () => {
      ws = new WebSocket(location.origin.replace("http", "ws") + "/api/live");
      ws.onopen = () => { wait = 400; online(true); for (const m of queue.splice(0)) ws.send(m); };
      ws.onmessage = (e) => on(JSON.parse(e.data));
      ws.onclose = () => { online(false); if (closed) return; setTimeout(open, wait); wait = Math.min(8000, wait * 1.8); };
    };
    open();
    addEventListener("pagehide", () => { closed = true; ws.close(); });
    addEventListener("pageshow", (e) => { if (e.persisted) { closed = false; open(); } });
    return (m) => { const s = JSON.stringify(m); if (ws.readyState === WebSocket.OPEN) ws.send(s); else queue.push(s); };
  },
};
