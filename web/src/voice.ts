import { createEffect, createRoot, createSignal, on } from "solid-js";
import { act, alarm, demo, fleet, get, go, link, place, say } from "./state";
import type { Answer } from "./types";
import type { Mode } from "./reactor";

/** The conversation with the assistant: typed or spoken in, written and (when you spoke first) spoken out. */
export const [mode, setMode] = createSignal<Mode>("idle");
export const [level, setLevel] = createSignal(0);
export const [heard, setHeard] = createSignal("");
const [answer, putAnswer] = createSignal<Answer>();
let fade: ReturnType<typeof setTimeout>, settled = true;
/** A spoken remark leaves by itself; anything to read or decide stays until it is dealt with or you go elsewhere. */
export function setAnswer(a?: Answer) {
  clearTimeout(fade); putAnswer(a); settled = !a?.go;
  if (a && !a.proposal && !a.detail && !a.choices?.length) fade = setTimeout(() => putAnswer(undefined), Math.max(7000, a.speech.length * 75));
}
createRoot(() => createEffect(on(place, () => { if (settled) dismiss(); settled = true; }, { defer: true })));
export { answer };
export const [briefing, setBriefing] = createSignal("");
const recall = () => { try { return localStorage.getItem("aloud"); } catch { return null; } };
export const [aloud, setAloud] = createSignal(recall() === "yes");
export const keepAloud = (yes: boolean) => { setAloud(yes); try { localStorage.setItem("aloud", yes ? "yes" : "no"); } catch { /* only for this visit */ } if (!yes) speechSynthesis?.cancel(); };

const Recognition = (globalThis as any).SpeechRecognition ?? (globalThis as any).webkitSpeechRecognition;
export const canListen = !!Recognition && !demo;
let talk: string | undefined, session: any, meter: (() => void) | undefined;

export const greeting = () => { const h = new Date().getHours(); return h < 5 ? "Still up?" : h < 12 ? "Good morning." : h < 18 ? "Good afternoon." : "Good evening."; };
export async function brief() {
  try { setBriefing(`${greeting()} ${(await link.call("briefing")).text}`); }
  catch { setBriefing(""); }
}

export function speak(text: string) {
  if (!("speechSynthesis" in globalThis)) return;
  speechSynthesis.cancel();
  const u = new SpeechSynthesisUtterance(text.replace(/https?:\/\/\S+/g, "the address on screen"));
  const voices = speechSynthesis.getVoices();
  u.voice = voices.find((v) => /en-GB/i.test(v.lang) && /male|daniel|george|ryan/i.test(v.name)) ?? voices.find((v) => /en-GB/i.test(v.lang)) ?? voices.find((v) => /^en/i.test(v.lang)) ?? null;
  u.lang = "en-GB"; u.rate = 1.04;
  u.onstart = () => setMode("speaking"); u.onend = u.onerror = () => setMode("idle");
  speechSynthesis.speak(u);
}

export async function ask(text: string, spoken = false) {
  if (!text.trim()) return;
  setMode("thinking"); setHeard(text);
  try {
    const a = await get<Answer>("ask", { text, conversation: talk });
    talk = a.conversation; setAnswer(a); setMode("idle");
    if (a.go) go(a.go);
    if (spoken || aloud()) speak(a.speech);
  } catch (e) { setMode("idle"); setAnswer({ speech: (e as Error).message, by: "rules", conversation: talk ?? "" }); }
}

/** What was proposed has been answered with a button or waved away, so a later "yes" must not mean it. */
export function dismiss() { const a = answer(); if (a?.proposal) forget(a); setAnswer(undefined); }
const forget = (a: Answer) => void act("ask", { text: "never mind", conversation: a.conversation }, true);

export async function confirm(a: Answer) {
  if (!a.proposal) return;
  setMode("thinking"); forget(a);
  const r = await act(a.proposal.action, a.proposal.args, true); setMode("idle");
  if (r) { const text = r.text.split("\n")[0]; setAnswer({ speech: text, by: a.by, conversation: a.conversation }); if (aloud()) speak(text); } else setAnswer(undefined);
}

/** Listens until the person stops talking. The level drives the reactor, so it is measured rather than faked. */
export async function listen() {
  if (session) { session.stop(); return; }
  speechSynthesis?.cancel();
  session = new Recognition(); session.lang = navigator.language?.startsWith("en") ? navigator.language : "en-GB"; session.interimResults = true;
  let final = "";
  session.onresult = (e: any) => { const all = [...e.results].map((r: any) => r[0].transcript).join(" "); setHeard(all); if (e.results[e.results.length - 1].isFinal) final = all; };
  session.onerror = (e: any) => { if (e.error === "not-allowed") say("The microphone is blocked for this page. Allow it in the browser's address bar.", true); else if (e.error !== "no-speech" && e.error !== "aborted") say("Speech recognition stopped working. Type instead.", true); };
  session.onend = () => { session = undefined; meter?.(); meter = undefined; setLevel(0); if (final) void ask(final, true); else { setMode("idle"); setHeard(""); } };
  setHeard(""); setMode("listening"); session.start();
  try {
    const mic = await navigator.mediaDevices.getUserMedia({ audio: true }), ctx = new AudioContext(), an = ctx.createAnalyser(), buf = new Uint8Array(256); an.fftSize = 256; ctx.createMediaStreamSource(mic).connect(an);
    const t = setInterval(() => { an.getByteTimeDomainData(buf); let s = 0; for (const b of buf) s += (b - 128) ** 2; setLevel(Math.min(1, Math.sqrt(s / buf.length) / 26)); }, 50);
    meter = () => { clearInterval(t); mic.getTracks().forEach((x) => x.stop()); void ctx.close(); }; if (!session) { meter(); meter = undefined; }
  } catch { /* the words still arrive without a level */ }
}

export const suggestions = () => (Object.keys(fleet.services).length ? ["what needs attention", "show me the costs", "why is it slow", "logs of api"] : ["deploy traefik/whoami", "add a postgres database"]);

// It speaks up on its own only about trouble, and only when it was asked to talk.
createRoot(() => createEffect(() => { const i = alarm(); if (i && aloud()) speak(`${i.title}. ${i.detail}`); }));
