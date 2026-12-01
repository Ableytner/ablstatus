/* theme.js — dark/light color theme.
 *
 * The initial theme follows the user's OS/browser preference
 * (prefers-color-scheme). Once the user toggles, the choice is stored in
 * localStorage and remembered across pages and visits.
 *
 * Loaded in <head> so the theme is set before first paint (no flash).
 */
(function () {
  "use strict";

  const root = document.documentElement;
  const KEY = "ablstatus-theme";

  function readStored() {
    try {
      const v = localStorage.getItem(KEY);
      return v === "dark" || v === "light" ? v : null;
    } catch {
      return null; // storage unavailable (e.g. blocked) — fall back to system
    }
  }
  function store(t) {
    try {
      localStorage.setItem(KEY, t);
    } catch {
      // ignore — the theme still applies for this page
    }
  }

  function current() {
    return root.dataset.theme === "dark" ? "dark" : "light";
  }
  function setTheme(t) {
    root.dataset.theme = t;
    store(t);
    syncToggle();
  }

  // Initial: stored choice, else system preference.
  if (!root.dataset.theme) {
    root.dataset.theme =
      readStored() ||
      (window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches
        ? "dark"
        : "light");
  }

  const MOON = '<svg viewBox="0 0 24 24" width="17" height="17" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 12.8A9 9 0 1 1 11.2 3a7 7 0 0 0 9.8 9.8z"/></svg>';
  const SUN = '<svg viewBox="0 0 24 24" width="17" height="17" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M4.9 4.9l1.4 1.4m11.4 11.4 1.4 1.4M2 12h2m16 0h2M4.9 19.1l1.4-1.4m11.4-11.4 1.4-1.4"/></svg>';

  let btn = null;
  function syncToggle() {
    if (!btn) return;
    // Show the icon of the mode the click will switch TO.
    const toDark = current() === "light";
    btn.innerHTML = toDark ? MOON : SUN;
    btn.title = toDark ? "Switch to dark mode" : "Switch to light mode";
    btn.setAttribute("aria-label", btn.title);
  }

  function init() {
    btn = document.getElementById("theme-toggle");
    if (!btn) return;
    btn.addEventListener("click", () => setTheme(current() === "dark" ? "light" : "dark"));
    syncToggle();
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", init);
  } else {
    init();
  }
})();
