import { createEffect, createMemo, createSignal, For, onCleanup, onMount, Show } from "solid-js";
import { fleet, get, onSample } from "./state";
import type { Series } from "./types";
import { cores, mb, rate } from "./format";

export type Line = { col: number; name: string; fmt: (v: number) => string; tick?: (v: number) => string; binary?: boolean };
const windows: Record<string, number> = { "15m": 900, "1h": 3600, "6h": 21600, "24h": 86400, "7d": 604800, "30d": 2592000 };
const clock = (t: number, span: number) => new Date(t * 1000).toLocaleString("en-GB", span > 172800 ? { day: "numeric", month: "short" } : { hour: "2-digit", minute: "2-digit" });
const nice = (v: number, binary?: boolean) => { if (binary) return [1, 1.5].map((k) => k * 2 ** Math.ceil(Math.log2(Math.max(v, 1) / k))).reduce((a, b) => Math.min(a, b)); if (v <= 0) return 1; const p = 10 ** Math.floor(Math.log10(v)); return ([1, 2, 3, 4, 5, 6, 8, 10].find((m) => m * p >= v) ?? 10) * p; };

/** One measure over time, one axis. A second line is the same measure's other percentile, a step along the same hue. */
function Chart(p: { title: string; s: Series; from: number; to: number; lines: Line[]; max?: number; hover: number | undefined; setHover: (t?: number) => void }) {
  let svg!: SVGSVGElement;
  const [w, setW] = createSignal(300), H = 118, L = 46, B = 18;
  onMount(() => { const o = new ResizeObserver(() => setW(svg.clientWidth || 300)); o.observe(svg); onCleanup(() => o.disconnect()); });
  const top = createMemo(() => { let m = 0; for (const l of p.lines) for (const v of p.s.v[l.col] ?? []) if (v !== null && v > m) m = v; return nice(Math.max(m * 1.02, p.max ?? 0), p.lines[0].binary); });
  const x = (t: number) => L + ((t - p.from) / (p.to - p.from)) * (w() - L), y = (v: number) => (H - B) * (1 - v / top());
  const path = (col: number) => {
    const c = p.s.v[col] ?? [], t = p.s.t, gap = Math.max(90, ((t.at(-1) ?? 0) - (t[0] ?? 0)) / Math.max(1, t.length) * 4); let d = "", open = false, first = 0, area = "", lastX = 0;
    for (let i = 0; i < t.length; i++) {
      const v = c[i]; if (v === null || v === undefined || (i && t[i] - t[i - 1] > gap)) { if (open) area += `L${lastX} ${H - B}L${first} ${H - B}Z`; open = false; if (v === null || v === undefined) continue; }
      const px = +x(t[i]).toFixed(1), seg = `${open ? "L" : "M"}${px} ${y(v).toFixed(1)}`; if (!open) first = px;
      d += seg; area += seg; open = true; lastX = px;
    }
    if (open) area += `L${lastX} ${H - B}L${first} ${H - B}Z`;
    return [d, area];
  };
  const at = createMemo(() => { const h = p.hover, t = p.s.t; if (h === undefined || !t.length) return -1; let lo = 0, hi = t.length - 1; while (lo < hi) { const m = (lo + hi) >> 1; if (t[m] < h) lo = m + 1; else hi = m; } return lo && h - t[lo - 1] < t[lo] - h ? lo - 1 : lo; });
  const val = (i: number, l: Line) => { const v = p.s.v[l.col]?.[i]; return v === null || v === undefined ? "no data" : l.fmt(v); };
  const point = (e: PointerEvent) => { const b = svg.getBoundingClientRect(); p.setHover(p.from + ((e.clientX - b.left - L) / (b.width - L)) * (p.to - p.from)); };
  const key = (e: KeyboardEvent) => { const d = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0; if (!d) return; e.preventDefault(); const i = at() < 0 ? p.s.t.length - 1 : at() + d; p.setHover(p.s.t[Math.max(0, Math.min(p.s.t.length - 1, i))]); };
  return <div class="chart">
    <header><b>{p.title}</b><span><For each={p.lines}>{(l, i) => <><Show when={p.lines.length > 1}><i style={{ background: i() ? "var(--data-2)" : "var(--data)" }} />{l.name} </Show>{val(p.s.t.length - 1, l)}</>}</For></span></header>
    <svg ref={svg} role="img" tabindex="0" aria-label={`${p.title}, now ${p.lines.map((l) => `${l.name} ${val(p.s.t.length - 1, l)}`).join(", ")}`} onPointerMove={point} onPointerLeave={() => p.setHover()} onBlur={() => p.setHover()} onKeyDown={key}>
      <For each={[0.5, 1]}>{(k) => <><line x1={L} x2={w()} y1={y(top() * k)} y2={y(top() * k)} stroke="var(--line)" /><text x={L - 7} y={y(top() * k) + (k === 1 ? 8 : 4)} text-anchor="end">{(p.lines[0].tick ?? p.lines[0].fmt)(top() * k)}</text></>}</For>
      <line x1={L} x2={w()} y1={H - B} y2={H - B} stroke="var(--line)" /><text x={L - 7} y={H - B + 1} text-anchor="end">0</text>
      <text x={L} y={H - 3}>{clock(p.from, p.to - p.from)}</text><text x={w()} y={H - 3} text-anchor="end">now</text>
      <For each={p.lines}>{(l, i) => <><Show when={p.lines.length === 1}><path d={path(l.col)[1]} fill="var(--data)" opacity=".14" /></Show><path d={path(l.col)[0]} fill="none" stroke={i() ? "var(--data-2)" : "var(--data)"} stroke-width="2" stroke-linejoin="round" stroke-linecap="round" /></>}</For>
      <Show when={at() >= 0}><line x1={x(p.s.t[at()])} x2={x(p.s.t[at()])} y1="0" y2={H - B} stroke="var(--soft)" />
        <For each={p.lines}>{(l, i) => <Show when={typeof p.s.v[l.col]?.[at()] === "number"}><circle cx={x(p.s.t[at()])} cy={y(p.s.v[l.col][at()]!)} r="4.5" fill={i() ? "var(--data-2)" : "var(--data)"} stroke="var(--ground)" stroke-width="2" /></Show>}</For></Show>
    </svg>
    <Show when={at() >= 0}><div class="tipbox" style={x(p.s.t[at()]) > w() / 2 ? { right: `${w() - x(p.s.t[at()]) + 10}px` } : { left: `${x(p.s.t[at()]) + 10}px` }}>
      <For each={p.lines}>{(l) => <div><b>{val(at(), l)}</b>{p.lines.length > 1 ? " " + l.name : ""}</div>}</For><div>{new Date(p.s.t[at()] * 1000).toLocaleString("en-GB", { weekday: "short", hour: "2-digit", minute: "2-digit" })}</div></div></Show>
  </div>;
}

const ms = (v: number) => (v >= 1000 ? `${(v / 1000).toFixed(1)} s` : `${Math.round(v)} ms`), pct = (v: number) => `${+v.toFixed(v < 10 ? 1 : 0)}%`, kbs = (v: number) => (v >= 1024 ? `${(v / 1024).toFixed(1)} MB/s` : `${Math.round(v)} KB/s`);
export const serviceCharts = (http: boolean): [string, Line[], number?][] => [
  ...(http ? [["Requests", [{ col: 2, name: "requests", fmt: (v: number) => `${rate(v)}/s`, tick: rate as (v: number) => string }], 1], ["Response time", [{ col: 4, name: "typical", fmt: ms }, { col: 5, name: "slow", fmt: ms }], 20], ["Failed requests", [{ col: 3, name: "failed", fmt: pct }], 1]] as [string, Line[], number][] : []),
  ["Processor", [{ col: 0, name: "processor", fmt: cores, tick: (v) => `${Math.round(v / 10)}%` }], 100], ["Memory", [{ col: 1, name: "memory", fmt: mb, tick: (v) => mb(v).replace(" ", "\u2009"), binary: true }], 16],
];
export const nodeCharts: [string, Line[], number?][] = [
  ["Processor", [{ col: 0, name: "processor", fmt: pct }], 100], ["Memory", [{ col: 1, name: "memory", fmt: mb, tick: (v) => mb(v).replace(" ", "\u2009"), binary: true }]], ["Network out", [{ col: 4, name: "out", fmt: kbs }], 10], ["Disk", [{ col: 2, name: "disk", fmt: (v) => `${v.toFixed(1)} GB`, tick: (v) => `${Math.round(v)}\u2009GB` }]], ["Waiting for memory", [{ col: 6, name: "waiting", fmt: pct }], 1], ["Waiting for disk", [{ col: 7, name: "waiting", fmt: pct }], 1],
];

/** Charts that share a window, a crosshair and a table of the same numbers. */
export function Charts(p: { subject: string; charts: [string, Line[], number?][]; caps?: Record<string, number> }) {
  const [win, setWin] = createSignal("1h"), [s, setS] = createSignal<Series>({ t: [], v: [] }), [hover, setHover] = createSignal<number>(), [old, setOld] = createSignal(true), [err, setErr] = createSignal("");
  const [to, setTo] = createSignal(Date.now() / 1000);
  let ask = 0;
  const load = async () => { const me = ++ask, id = p.subject; setOld(true); try { const r = await get<Series>("metrics.get", { subject: id, window: win() }); if (me !== ask) return; setS(r); setTo(Date.now() / 1000); setErr(""); } catch (e) { if (me === ask) setErr((e as Error).message); } setOld(false); };
  createEffect(() => { win(); p.subject; fleet.online; void load(); });
  // Short windows extend themselves from the live samples; long ones are fetched again now and then.
  const off = onSample((at, v) => { const now = v[p.subject]; if (!now || windows[win()] > 3600) return; setS((o) => { if (at <= (o.t.at(-1) ?? 0)) return o; const from = at - windows[win()]; const cut = Math.max(0, o.t.findIndex((t) => t >= from)); return { t: [...o.t.slice(cut), at], v: now.map((x, i) => [...(o.v[i] ?? []).slice(cut), x]) }; }); setTo(Date.now() / 1000); });
  const again = setInterval(() => { if (!document.hidden && windows[win()] > 3600) void load(); }, 120_000);
  onCleanup(() => { off(); clearInterval(again); });
  // A young service does not fill the window yet, so its axis starts where its measurements do.
  const from = () => { const wide = to() - windows[win()], first = s().t[0] ?? wide; return first - wide > windows[win()] * 0.2 ? Math.min(first, to() - 60) : wide; };
  const rows = createMemo(() => { const t = s().t, step = Math.max(1, Math.ceil(t.length / 24)); return t.flatMap((_, i) => (i % step === 0 || i === t.length - 1 ? [i] : [])).reverse(); });
  return <section class="sect">
    <div class="head"><h2>Over time</h2><div class="seg" role="group" aria-label="Time window"><For each={Object.keys(windows)}>{(k) => <button type="button" aria-pressed={win() === k} onClick={() => setWin(k)}>{k}</button>}</For></div></div>
    <Show when={!err()} fallback={<p class="bad">{err()}</p>}><Show when={s().t.length > 1} fallback={<p class="empty">{old() ? "Reading measurements…" : "No measurements in this window yet."}</p>}>
      <div classList={{ charts: true, old: old() }}><For each={p.charts}>{([title, lines, min]) => <Chart title={title} lines={lines} s={s()} max={Math.max(min ?? 0, p.caps?.[title] ?? 0)} from={from()} to={to()} hover={hover()} setHover={setHover} />}</For></div>
      <details><summary>Show the numbers as a table</summary><div class="wide"><table class="table"><thead><tr><th>Time</th><For each={p.charts}>{([t, l]) => <For each={l}>{(x) => <th class="r">{t}{l.length > 1 ? `, ${x.name}` : ""}</th>}</For>}</For></tr></thead><tbody><For each={rows()}>{(i) => <tr><td>{new Date(s().t[i] * 1000).toLocaleString("en-GB", { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" })}</td><For each={p.charts}>{([, l]) => <For each={l}>{(x) => <td class="r">{typeof s().v[x.col]?.[i] === "number" ? x.fmt(s().v[x.col][i]!) : ""}</td>}</For>}</For></tr>}</For></tbody></table></div></details>
    </Show></Show>
  </section>;
}
