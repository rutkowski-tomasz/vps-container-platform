import { createEffect, createRoot, createSignal } from "solid-js";

/** Dark, unless this browser was told otherwise. */
export type Look = "dark" | "light" | "device";
const recall = (): Look => { try { const l = localStorage.getItem("look"); return l === "light" || l === "device" ? l : "dark"; } catch { return "dark"; } };
const [look, setLook] = createSignal(recall()), device = matchMedia("(prefers-color-scheme: light)");
export { look };
export const keepLook = (l: Look) => { setLook(l); try { localStorage.setItem("look", l); } catch { /* only for this visit */ } };

// The colours follow from the attribute. The bar around a phone's browser has to be told separately.
const paint = () => {
  document.documentElement.dataset.look = look();
  document.querySelector("meta[name=theme-color]")?.setAttribute("content", look() === "light" || (look() === "device" && device.matches) ? "#e6eff0" : "#12303a");
};
device.addEventListener("change", paint);
createRoot(() => createEffect(paint));
paint();
