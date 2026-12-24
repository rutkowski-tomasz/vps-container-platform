import { FitAddon } from "@xterm/addon-fit";
import { Terminal } from "@xterm/xterm";
import "@xterm/xterm/css/xterm.css";
import { createSignal, onCleanup, onMount, Show } from "solid-js";
import { stream } from "../state";
import { Btn } from "../ui";

export default function Shell(p: { service: string }) {
  let el!: HTMLDivElement;
  const [ended, setEnded] = createSignal(""), [round, setRound] = createSignal(0);
  const term = new Terminal({ fontFamily: '"B612 Mono", monospace', fontSize: 13, cursorBlink: false, theme: { background: "#0d252d", foreground: "#e9fbff", cursor: "#e9fbff", selectionBackground: "#e9fbff44" } }), fit = new FitAddon();
  let send: (m: object) => void = () => {}, close = () => {};
  const open = () => {
    setEnded(""); term.reset(); fit.fit();
    [send, close] = stream({ op: "shell", service: p.service, cols: term.cols, rows: term.rows }, (m) => { if (m.t === "data") term.write(m.binary ? Uint8Array.from(atob(m.data), (c) => c.charCodeAt(0)) : m.data); else if (m.t === "end") setEnded(m.error ?? "The shell ended."); });
    term.focus(); setRound(round() + 1);
  };
  onMount(() => { term.loadAddon(fit); term.open(el); term.onData((data) => send({ op: "input", data })); const o = new ResizeObserver(() => { fit.fit(); send({ op: "resize", cols: term.cols, rows: term.rows }); }); open(); o.observe(el); onCleanup(() => { o.disconnect(); close(); term.dispose(); }); });
  return <div class="sect"><div class="term" ref={el} /><Show when={ended()} fallback={<p class="dim">A shell inside the running container. Changes here are lost with the next release, except in volumes.</p>}><div class="row"><span>{ended()}</span><Btn do={open}>Open again</Btn></div></Show></div>;
}
