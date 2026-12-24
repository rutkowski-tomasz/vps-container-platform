import type { Node, Service } from "./types";
import { cores, mb } from "./format";

// The signature instrument. Each ring is a server and each arc a service, as long as the memory it reserves, so the
// empty part of a ring is capacity you pay for and do not use. Brightness is how hard it works. Sparks falling in from
// outside are requests. It draws only when something moves.

const TAU = Math.PI * 2, TOP = -Math.PI / 2;
export type Mode = "idle" | "listening" | "thinking" | "speaking";
type Arc = { key: string; id: string; name: string; state: Service["state"]; busy: number; rps: number; releasing: boolean; ring: number; a0: number; a1: number; open: number };
type Ring = { id: string; name: string; offline: boolean; r0: number; r1: number; start: number; sweep: number; used: number; capMb: number; freeMb: number; notch: number };
type Spark = { a: number; r: number; to: number; v: number };
export type Hit = { kind: "service" | "node"; id: string } | undefined;

export class Reactor {
  private g: CanvasRenderingContext2D;
  private size = 0; private R = 0; private core = 0;
  private rings: Ring[] = []; private arcs = new Map<string, Arc>(); private goal = new Map<string, Arc>();
  private sparks: Spark[] = [];
  /** Everything that only changes with the fleet, drawn once and reused while sparks fall over it. */
  private face = document.createElement("canvas"); private stale = true;
  private raf = 0; private last = 0; private lastDraw = 0; private visible = true;
  private ink = "#fff"; private gold = "#fc6"; private red = "#f43"; private ground = "#000"; private light = false;
  private nodes: Node[] = []; private services: Service[] = []; private releasing = new Set<string>();
  private still = matchMedia("(prefers-reduced-motion: reduce)");
  private stop: (() => void)[] = [];
  private drag?: { id: string; x: number; y: number; far: boolean; ring: number };
  hover: Hit; selected: Hit; mode: Mode = "idle"; level = 0; docked = false;

  constructor(private canvas: HTMLCanvasElement, private onHover: (h: Hit) => void, private onOpen: (h: Hit) => void, private onMove: (service: string, node: string) => void) {
    this.g = canvas.getContext("2d")!;
    const ro = new ResizeObserver(() => this.resize()); ro.observe(canvas);
    const io = new IntersectionObserver((e) => { this.visible = e[0].isIntersecting; if (this.visible) this.wake(); }); io.observe(canvas);
    const scheme = matchMedia("(prefers-color-scheme: light)"), theme = () => { this.theme(); this.draw(); };
    scheme.addEventListener("change", theme);
    const mo = new MutationObserver(theme); mo.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    const back = () => { if (!document.hidden) this.wake(); };
    document.addEventListener("visibilitychange", back);
    // A click opens; dragging a service onto another ring moves it to that server. Touch keeps scrolling the page.
    const down = (e: PointerEvent) => { const h = this.at(e); if (h?.kind === "service" && e.button === 0 && e.pointerType !== "touch") { this.drag = { id: h.id, x: e.clientX, y: e.clientY, far: false, ring: -1 }; canvas.setPointerCapture(e.pointerId); } };
    const move = (e: PointerEvent) => {
      const d = this.drag; if (!d) return this.point(this.at(e));
      if (!d.far && Math.hypot(e.clientX - d.x, e.clientY - d.y) < 7) return;
      const [x, y] = this.xy(e), r = Math.hypot(x, y); d.far = true; d.x = x; d.y = y; canvas.style.cursor = "grabbing";
      const i = this.rings.findIndex((g) => r <= g.r1 + 7 && r >= g.r0 - 7), s = this.services.find((s) => s.id === d.id); d.ring = i >= 0 && s && !s.placement.includes(this.rings[i].id) && !this.rings[i].offline ? i : -1; this.paint(performance.now());
    };
    const up = () => { const d = this.drag; this.drag = undefined; if (!d?.far) return; this.dragged = true; canvas.style.cursor = ""; if (d.ring >= 0) this.onMove(d.id, this.rings[d.ring].id); this.draw(); };
    const click = (e: MouseEvent) => { if (this.dragged) { this.dragged = false; return; } this.onOpen(this.at(e)); };
    const leave = () => { if (!this.drag) this.point(undefined); };
    canvas.addEventListener("pointerdown", down); canvas.addEventListener("pointerup", up); canvas.addEventListener("pointercancel", up); canvas.addEventListener("click", click);
    canvas.addEventListener("pointermove", move); canvas.addEventListener("pointerleave", leave);
    this.stop.push(() => { ro.disconnect(); io.disconnect(); mo.disconnect(); scheme.removeEventListener("change", theme); document.removeEventListener("visibilitychange", back); canvas.removeEventListener("pointermove", move); canvas.removeEventListener("pointerleave", leave); cancelAnimationFrame(this.raf); this.raf = -1; });
    this.theme();
    document.fonts?.ready.then(() => { this.layout(); this.wake(); });
  }
  dispose() { for (const s of this.stop) s(); }

  private theme() {
    const s = getComputedStyle(this.canvas), v = (n: string) => { this.g.fillStyle = "#000"; this.g.fillStyle = s.getPropertyValue(n).trim(); return this.g.fillStyle as string; };
    // light-dark() only resolves on real properties, so read them from one.
    this.ink = s.color; this.gold = s.outlineColor; this.red = s.borderTopColor; this.ground = s.backgroundColor || v("--ground");
    const [r, gr, b] = this.ground.match(/[\d.]+/g)!.map(Number); this.light = r + gr + b > (this.ground.startsWith("color") ? 1.5 : 380);
  }

  private resize() {
    const s = Math.min(this.canvas.clientWidth, this.canvas.clientHeight);
    if (!s || s === this.size) return;
    this.size = s;
    const d = Math.min(2, devicePixelRatio || 1);
    this.canvas.width = this.canvas.height = Math.round(s * d);
    this.g.setTransform(d, 0, 0, d, 0, 0);
    this.layout(true); this.draw(); this.wake();
  }

  update(nodes: Node[], services: Service[], releasing: Set<string>) { this.nodes = nodes; this.services = services; this.releasing = releasing; this.layout(); this.stale = true; this.wake(); }

  private font(px: number, bold = false) { return `${bold ? 700 : 400} ${px}px B612, system-ui, sans-serif`; }

  private layout(jump = false) {
    const S = this.size; if (!S || !this.nodes.length) return;
    this.R = S / 2 - (S > 420 ? 30 : 10); this.core = Math.max(26, this.R * 0.21);
    const n = this.nodes.length, gap = Math.max(4, Math.min(12, S / 60));
    const band = Math.max(7, Math.min(n === 1 ? 62 : 50, (this.R - this.core - (S > 420 ? 74 : 22) - gap * (n - 1)) / n));
    const label = S > 420;
    this.g.font = this.font(12);
    this.rings = this.nodes.map((node, i) => {
      const r1 = this.R - i * (band + gap), r0 = r1 - band, mid = (r0 + r1) / 2;
      const notch = label ? (this.g.measureText(node.name).width + 26) / mid : 10 / mid;
      return { id: node.id, name: node.name, offline: node.status === "offline", r0, r1, start: TOP + 4 / mid, sweep: TAU - notch, notch, used: 0, capMb: node.capacityMb || 1, freeMb: 0 };
    });
    const goal = new Map<string, Arc>();
    this.rings.forEach((ring, i) => {
      const here = this.services.flatMap((s) => { const k = s.placement.filter((p) => p === ring.id).length; return k ? [{ s, mb: (s.kind === "static" ? 48 : s.memoryMb) * k }] : []; });
      const sum = here.reduce((a, x) => a + x.mb, 0), scale = ring.sweep / Math.max(ring.capMb, sum);
      let a = ring.start; const pad = 2 / ((ring.r0 + ring.r1) / 2);
      for (const { s, mb: m } of here) {
        const w = Math.max(m * scale, pad * 3), l = s.load;
        goal.set(ring.id + s.id, { key: ring.id + s.id, id: s.id, name: s.name, state: s.state, ring: i, a0: a, a1: a + w - pad, open: 1, rps: l?.[2] ?? 0, releasing: this.releasing.has(s.id),
          busy: Math.min(1, Math.max((l?.[1] ?? 0) / Math.max(1, s.memoryMb * s.replicas), (l?.[0] ?? 0) / 1000 / Math.max(0.1, s.cpu * s.replicas))) });
        a += w;
      }
      ring.used = a; ring.freeMb = Math.max(0, ring.capMb - sum);
    });
    const first = this.arcs.size === 0;
    for (const [k, g] of goal) {
      const cur = this.arcs.get(k);
      if (!cur) this.arcs.set(k, jump || this.still.matches ? { ...g } : { ...g, a0: first ? this.rings[g.ring].start : g.a0, a1: first ? this.rings[g.ring].start : g.a0, open: 0 });
      else Object.assign(cur, jump || this.still.matches ? g : { ...g, a0: cur.a0, a1: cur.a1, busy: cur.busy, open: cur.open });
    }
    for (const k of [...this.arcs.keys()]) if (!goal.has(k)) this.arcs.delete(k);
    this.goal = goal;
  }

  private dragged = false;
  private xy(e: MouseEvent) { const b = this.canvas.getBoundingClientRect(); return [e.clientX - b.left - b.width / 2, e.clientY - b.top - b.height / 2] as const; }
  private at(e: MouseEvent): Hit {
    const [x, y] = this.xy(e), r = Math.hypot(x, y);
    const i = this.rings.findIndex((g) => r <= g.r1 + 4 && r >= g.r0 - 4); if (i < 0) return;
    let a = Math.atan2(y, x); if (a < TOP) a += TAU;
    for (const c of this.arcs.values()) if (c.ring === i && a >= c.a0 - 0.01 && a <= c.a1 + 0.01) return { kind: "service", id: c.id };
    return { kind: "node", id: this.rings[i].id };
  }
  point(h: Hit) { if (h?.id === this.hover?.id) return; this.hover = h; this.canvas.style.cursor = h ? "pointer" : ""; this.onHover(h); this.draw(); }
  set(o: Partial<Pick<Reactor, "mode" | "selected" | "docked">>) { Object.assign(this, o); if (this.docked) this.sparks = []; this.wake(); this.draw(); }

  // ── Motion ──────────────────────────────────────────────────────────────

  private moving() {
    if (this.mode !== "idle") return true;
    if (this.sparks.length) return true;
    for (const [k, a] of this.arcs) { const g = this.goal.get(k)!; if (a.open < 0.995 || Math.abs(a.a0 - g.a0) + Math.abs(a.a1 - g.a1) > 0.0008 || Math.abs(a.busy - g.busy) > 0.01) return true; if (!this.still.matches && (a.releasing || a.rps > 0)) return true; }
    return false;
  }
  wake() { if (this.raf === 0) { this.last = performance.now(); this.raf = requestAnimationFrame(this.tick); } }

  private tick = (t: number) => {
    this.raf = 0;
    if (document.hidden || !this.visible) return;
    const dt = Math.min(60, t - this.last) / 1000; this.last = t;
    const k = this.still.matches ? 1 : 1 - Math.exp(-dt * 6);
    let settling = false;
    for (const [key, a] of this.arcs) {
      const g = this.goal.get(key)!; if (Math.abs(a.a1 - g.a1) > 0.002 || Math.abs(a.a0 - g.a0) > 0.002 || a.open < 0.99) settling = true; if (settling || Math.abs(a.busy - g.busy) > 0.01) this.stale = true;
      a.a0 += (g.a0 - a.a0) * k; a.a1 += (g.a1 - a.a1) * k; a.busy += (g.busy - a.busy) * k; a.open += (1 - a.open) * k;
      if (!this.still.matches && !this.docked && a.rps > 0 && this.sparks.length < 90 && Math.random() < Math.min(9, 0.4 + a.rps * 0.5) * dt) this.sparks.push({ a: a.a0 + Math.random() * (a.a1 - a.a0), r: this.R + 26, to: this.rings[a.ring].r1, v: 70 + Math.random() * 50 });
    }
    for (const s of this.sparks) s.r -= s.v * dt * (1 + (this.R + 26 - s.r) / 60);
    this.sparks = this.sparks.filter((s) => s.r > s.to);
    // Sparks do not need more than 30 frames a second; layout changes and the voice do.
    if (settling || this.mode !== "idle" || t - this.lastDraw > 32) { this.lastDraw = t; this.paint(t); }
    if (this.moving()) this.raf = requestAnimationFrame(this.tick);
  };

  // ── Drawing ─────────────────────────────────────────────────────────────

  private band(r0: number, r1: number, a0: number, a1: number) { const g = this.g; g.beginPath(); g.arc(0, 0, r1, a0, a1); g.arc(0, 0, r0, a1, a0, true); g.closePath(); }

  /** Text that follows the ring, turned over in the lower half so that it is never upside down. */
  private curve(text: string, r: number, a: number, align: "start" | "center" | "end") {
    const g = this.g, w = [...text].map((c) => g.measureText(c).width), total = w.reduce((x, y) => x + y, 0) / r;
    const from = align === "start" ? a : align === "end" ? a - total : a - total / 2, mid = from + total / 2, under = Math.sin(mid) > 0.12;
    let at = under ? from + total : from;
    g.textAlign = "center"; g.textBaseline = "middle";
    [...text].forEach((c, i) => {
      const step = w[i] / r, p = under ? at - step / 2 : at + step / 2; at += under ? -step : step;
      g.save(); g.rotate(p); g.translate(r, 0); g.rotate(under ? -Math.PI / 2 : Math.PI / 2); g.fillText(c, 0, 0.5); g.restore();
    });
    return total;
  }

  draw() { this.stale = true; this.paint(performance.now()); }

  private paint(t: number) {
    const S = this.size; if (!S) return;
    if (this.stale) { this.stale = false; this.drawFace(); }
    const g = this.g; g.save(); g.clearRect(0, 0, S, S); g.drawImage(this.face, 0, 0, S, S); g.translate(S / 2, S / 2);
    if (!this.still.matches) for (const a of this.arcs.values()) {
      const ring = this.rings[a.ring]; if (!a.releasing || !ring) continue;
      const p = ((t / 1400) % 1) * (a.a1 - a.a0 + 0.3) - 0.15;
      g.save(); this.band(ring.r0, ring.r1, a.a0, a.a1); g.clip(); g.fillStyle = this.ink; g.globalAlpha = 0.75; this.band(ring.r0, ring.r1, a.a0 + p, a.a0 + p + 0.1); g.fill(); g.restore();
    }
    g.strokeStyle = this.ink; g.lineCap = "round"; g.lineWidth = 1.5;
    for (const s of this.sparks) { const c = Math.cos(s.a), n = Math.sin(s.a), far = this.R + 26; g.globalAlpha = Math.min(0.85, (far - s.r) / 14); g.beginPath(); g.moveTo(c * s.r, n * s.r); g.lineTo(c * Math.min(far, s.r + 9), n * Math.min(far, s.r + 9)); g.stroke(); }
    this.drawCore(t);
    if (this.drag?.far) this.drawDrag(this.drag);
    g.restore();
  }

  private drawDrag(d: { id: string; x: number; y: number; ring: number }) {
    const g = this.g, s = this.services.find((x) => x.id === d.id), to = this.rings[d.ring]; if (!s) return;
    g.fillStyle = g.strokeStyle = this.ink; g.lineWidth = 2;
    if (to) {
      const a = Math.atan2(d.y, d.x), half = ((s.kind === "static" ? 48 : s.memoryMb) / to.capMb) * to.sweep / 2; g.globalAlpha = 0.9; this.band(to.r0 - 2, to.r1 + 2, to.start, to.start + to.sweep); g.stroke();
      g.globalAlpha = 0.8; this.band(to.r0, to.r1, a - half, a + half); g.fill();
    }
    const text = to ? `${s.name} to ${to.name}` : s.name; g.font = this.font(13); const w = g.measureText(text).width + 22;
    g.globalAlpha = 1; g.beginPath(); g.roundRect(d.x + 14, d.y + 10, w, 28, 7); g.fill(); g.fillStyle = this.light ? "#fff" : this.ground; g.textAlign = "left"; g.textBaseline = "middle"; g.fillText(text, d.x + 25, d.y + 24.5);
  }

  private drawFace() {
    const S = this.size, screen = this.g;
    if (this.face.width !== this.canvas.width) this.face.width = this.face.height = this.canvas.width;
    const g = (this.g = this.face.getContext("2d")!), d = this.face.width / S;
    g.setTransform(d, 0, 0, d, 0, 0); g.clearRect(0, 0, S, S); g.save(); g.translate(S / 2, S / 2);
    const label = S > 420, focus = this.hover ?? this.selected;
    for (const ring of this.rings) {
      const on = focus?.kind === "node" && focus.id === ring.id, mid = (ring.r0 + ring.r1) / 2;
      g.fillStyle = ring.offline ? this.red : this.ink; g.globalAlpha = ring.offline ? 0.12 : on ? 0.13 : 0.055;
      this.band(ring.r0, ring.r1, ring.start, ring.start + ring.sweep); g.fill();
      if (!label) continue;
      // One tick per GB (or a round multiple), so the empty part of the ring can be read off.
      const gb = ring.capMb / 1024, unit = [1, 2, 4, 8, 16, 32, 64].find((u) => gb / u <= 16) ?? 128;
      g.globalAlpha = 0.35; g.strokeStyle = this.ink; g.lineWidth = 1;
      for (let x = unit; x < gb; x += unit) { const a = ring.start + (ring.sweep * x) / gb; if (a < ring.used + 0.02) continue; g.beginPath(); g.moveTo(Math.cos(a) * ring.r0, Math.sin(a) * ring.r0); g.lineTo(Math.cos(a) * (ring.r0 + 5), Math.sin(a) * (ring.r0 + 5)); g.stroke(); }
      g.fillStyle = ring.offline ? this.red : this.ink; g.globalAlpha = on ? 1 : 0.92; g.font = this.font(12);
      if (ring.r1 - ring.r0 >= 14) this.curve(ring.name, mid, TOP - 9 / mid, "end");
      const free = ring.start + ring.sweep - ring.used;
      if (free * mid > 150 && ring.r1 - ring.r0 >= 18) { g.globalAlpha = 0.5; g.font = this.font(11); this.curve(`${mb(ring.freeMb)} free`, mid, ring.used + free / 2, "center"); }
    }
    for (const a of this.arcs.values()) {
      const ring = this.rings[a.ring]; if (!ring) continue;
      const mine = focus?.kind === "service" && focus.id === a.id, dim = focus?.kind === "service" && !mine ? 0.45 : 1;
      const lift = mine ? 3 : 0, r0 = ring.r0 - lift, r1 = ring.r1 + lift, bad = a.state === "failed" || a.state === "degraded", quiet = a.state === "asleep" || a.state === "stopped";
      const strength = bad ? (a.state === "failed" ? 0.95 : 0.55) : quiet ? 0 : ring.offline ? 0.12 : 0.2 + 0.72 * a.busy;
      this.band(r0, r1, a.a0, Math.max(a.a0 + 0.001, a.a1));
      if (strength) { g.fillStyle = bad ? this.red : this.ink; g.globalAlpha = strength * dim * a.open; g.fill(); }
      else { g.strokeStyle = this.ink; g.lineWidth = 1; g.globalAlpha = (a.state === "asleep" ? 0.5 : 0.25) * dim; g.stroke(); }
      const mid = (r0 + r1) / 2; g.font = this.font(r1 - r0 > 34 ? 13 : 11.5, mine);
      if (label && r1 - r0 >= 15 && a.open > 0.6) {
        const room = (a.a1 - a.a0) * mid - 14, w = g.measureText(a.name).width;
        if (w <= room) { const over = strength * dim > (this.light ? 0.58 : 0.38); g.fillStyle = over ? (this.light || bad ? "#fff" : this.ground) : this.ink; g.globalAlpha = (quiet ? 0.7 : 1) * (dim < 1 ? 0.7 : 1); this.curve(a.name, mid, (a.a0 + a.a1) / 2, "center"); }
      }
    }
    if (label) this.gauges(focus);
    g.restore(); this.g = screen;
  }

  /** Processor, memory and disk of the server in focus, or of the whole fleet. */
  private gauges(focus: Hit) {
    const g = this.g, inner = this.rings.at(-1)?.r0 ?? this.R, space = inner - this.core, step = Math.min(24, (space - 12) / 3.4); if (step < 12) return;
    const s = focus?.kind === "service" ? this.services.find((x) => x.id === focus.id) : undefined;
    let rows: [string, number, string][];
    if (s) { const l = s.load ?? []; if (s.kind === "static") return; rows = [["processor", (l[0] ?? 0) / 1000 / (s.cpu * s.replicas), cores(l[0] ?? 0).replace(" of a core", "")], ["memory", (l[1] ?? 0) / (s.memoryMb * s.replicas), mb(l[1] ?? 0)]]; }
    else {
      const set = focus ? this.nodes.filter((n) => n.id === focus.id) : this.nodes.filter((n) => n.load), sum = (f: (n: Node) => number) => set.reduce((a, n) => a + f(n), 0), cpus = sum((n) => n.facts.cpus) || 1;
      const p = (v: number) => `${Math.round(v * 100)}%`, c = sum((n) => ((n.load?.[0] ?? 0) / 100) * n.facts.cpus) / cpus, m = sum((n) => n.load?.[1] ?? 0) / (sum((n) => n.facts.memoryMb) || 1), d = sum((n) => n.load?.[2] ?? 0) / (sum((n) => n.facts.diskGb) || 1);
      rows = [["processor", c, p(c)], ["memory", m, p(m)], ["disk", d, p(d)]];
    }
    const wide = 7 / 6; // the last quarter belongs to the labels
    rows.forEach(([name, v, text], i) => {
      const r = inner - 14 - step * (i + 0.4), hot = v > 0.9;
      g.lineWidth = 4; g.lineCap = "round";
      g.strokeStyle = this.ink; g.globalAlpha = 0.12; g.beginPath(); g.arc(0, 0, r, TOP, TOP + Math.PI * wide * 1.25); g.stroke();
      g.strokeStyle = hot ? this.red : this.ink; g.globalAlpha = 0.85; g.beginPath(); g.arc(0, 0, r, TOP, TOP + Math.max(0.02, Math.min(1, v)) * Math.PI * wide * 1.25); g.stroke();
      g.font = this.font(11); g.fillStyle = this.ink; g.textAlign = "right"; g.textBaseline = "middle"; g.globalAlpha = 0.85; g.fillText(`${name} ${text}`, -10, -r);
    });
  }

  /** The assistant lives in the middle and is the only thing in gold. */
  private drawCore(t: number) {
    const g = this.g, r = this.core, beat = this.mode === "listening" ? this.level : this.mode === "speaking" ? 0.35 + 0.35 * Math.abs(Math.sin(t / 170) * Math.sin(t / 410)) : 0;
    // Ten coils inside a ring: they chase while it thinks, stretch with your voice, and pulse with its own.
    const coils = 10, lit = (i: number) => (this.mode === "idle" ? 0.5 : this.mode === "thinking" && !this.still.matches ? 0.2 + 0.8 * Math.max(0, Math.cos(((t / 900) % 1) * TAU - (i / coils) * TAU)) ** 3 : 0.4 + 0.6 * beat);
    g.fillStyle = g.strokeStyle = this.gold;
    for (let i = 0; i < coils; i++) {
      const a = TOP + (i * TAU) / coils, stretch = this.mode === "listening" ? this.level * (0.6 + 0.4 * Math.sin(t / 90 + i * 2.1)) * 0.3 : beat * 0.08;
      g.globalAlpha = lit(i); this.band(r * (0.62 - stretch), r * 0.84, a + 0.07, a + TAU / coils - 0.07); g.fill();
    }
    g.globalAlpha = 1; g.lineWidth = Math.max(1.5, r / 32); g.beginPath(); g.arc(0, 0, r + beat * 4, 0, TAU); g.stroke();
    g.beginPath(); g.arc(0, 0, r * (0.2 + beat * 0.1), 0, TAU); g.fill();
  }
}
