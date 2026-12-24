import { createSignal, Show } from "solid-js";
import { act, link, place } from "../state";
import { Field } from "../ui";

/** A certificate needs a server that the rest of the internet can reach. */
const open = !/^(localhost|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|\[|.*\.local$)/.test(location.hostname);

/** First visit creates the owner with the one-time link the installer printed; every other visit signs in. */
export function Gate(p: { setup: boolean }) {
  const [error, setError] = createSignal(""), [busy, setBusy] = createSignal(false), [second, setSecond] = createSignal(false);
  const code = () => (place()[0] === "setup" ? place()[1] : "");
  const submit = async (e: SubmitEvent) => {
    e.preventDefault(); setError(""); setBusy(true);
    const v = Object.fromEntries(new FormData(e.currentTarget as HTMLFormElement)) as Record<string, string>;
    try { await link.auth(p.setup ? "setup" : "login", p.setup ? { ...v, token: v.token || code() } : v).then((r) => { if (r.needsCode) { setSecond(true); setBusy(false); throw new Error(v.code === undefined ? "" : r.message); } }); if (v.https) await act("settings.update", { acmeEnabled: true }).catch(() => {}); location.hash = "#/"; location.reload(); }
    catch (x) { setError((x as Error).message); setBusy(false); }
  };
  return <div class="gate"><div class="box">
    <svg viewBox="0 0 64 64" aria-hidden="true"><g fill="none" stroke="var(--ink)" stroke-width="6"><path d="M36 8.4a24 24 0 0 1 17.6 14.4" /><path d="M55.6 28a24 24 0 0 1-25 27.9" opacity=".7" /><path d="M23 54.4A24 24 0 0 1 28 8.4" opacity=".35" /></g><circle cx="32" cy="32" r="8" fill="var(--gold)" /></svg>
    <div><h1>{p.setup ? "Take command of this server" : "Sign in to Adjutant"}</h1><Show when={p.setup}><p class="dim" style={{ "margin-top": "6px" }}>Create the owner's account. The one-time code proves that you control the server.</p></Show></div>
    <form class="form" onSubmit={submit}>
      <Show when={p.setup && !code()}><Field label="One-time code" hint={<>Print a new one on the server with <code>adj setup-link</code></>}><input name="token" required autocomplete="off" /></Field></Show>
      <Field label="Name"><input name="name" required autocomplete="username" autofocus /></Field>
      <Field label="Password" hint={p.setup ? "At least 10 characters" : undefined}><input name="password" type="password" required minlength={p.setup ? 10 : 1} autocomplete={p.setup ? "new-password" : "current-password"} /></Field>
      <Show when={second()}><Field label="Code from your authenticator app" hint="Lost your phone? A recovery code works too"><input name="code" required autocomplete="one-time-code" inputmode="text" autofocus ref={(el) => queueMicrotask(() => el.focus())} /></Field></Show>
      <Show when={p.setup}><label class="check"><input type="checkbox" name="https" checked={open} /><span>Get free HTTPS certificates<br /><small class="dim">From Let's Encrypt, under their terms. The server has to be reachable on port 80.</small></span></label></Show>
      <Show when={error()}><p class="bad" role="alert">{error()}</p></Show>
      <div class="row"><button class="btn main" disabled={busy()}>{p.setup ? "Create account" : "Sign in"}</button></div>
    </form>
  </div></div>;
}
