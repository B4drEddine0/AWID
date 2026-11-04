// Light/dark preference. "system" (the default) follows prefers-color-scheme; an explicit choice is
// stored per browser and applied as <html data-theme>. Storage can be unavailable (private windows,
// blocked site data), so every access is guarded and the page still renders with the system theme.

export type ThemeChoice = "system" | "light" | "dark";

const key = "awid-theme";

export function readTheme(): ThemeChoice {
  try {
    const value = localStorage.getItem(key);
    return value === "light" || value === "dark" ? value : "system";
  } catch {
    return "system";
  }
}

export function applyTheme(choice: ThemeChoice) {
  const root = document.documentElement;
  if (choice === "system") root.removeAttribute("data-theme");
  else root.setAttribute("data-theme", choice);
}

export function saveTheme(choice: ThemeChoice) {
  applyTheme(choice);
  try {
    if (choice === "system") localStorage.removeItem(key);
    else localStorage.setItem(key, choice);
  } catch {
    // Not persisted; the choice still applies to this page.
  }
}
