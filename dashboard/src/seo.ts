import { useEffect } from "react";

// Per-page search metadata for a single-page app: the HTML shell (index.html) carries the home page's tags; each public page
// replaces the title, description, canonical URL and social tags with its own, and private pages (dashboard, admin, sign-in)
// ask not to be indexed. Search engines render the app, so these are what they read.

export const siteOrigin = "https://awid.dev";

export const defaultDescription =
  "AWID gives the app on your machine a public HTTPS address with one command, and runs your app on AWID as a container with its own HTTPS address. Tunnels are free during the public preview.";

export type PageMeta = { title: string; description?: string; path?: string; index?: boolean };

function setMeta(attr: "name" | "property", key: string, content: string) {
  let el = document.head.querySelector<HTMLMetaElement>(`meta[${attr}="${key}"]`);
  if (!el) {
    el = document.createElement("meta");
    el.setAttribute(attr, key);
    document.head.appendChild(el);
  }
  el.setAttribute("content", content);
}

function setCanonical(href: string) {
  let el = document.head.querySelector<HTMLLinkElement>('link[rel="canonical"]');
  if (!el) {
    el = document.createElement("link");
    el.rel = "canonical";
    document.head.appendChild(el);
  }
  el.href = href;
}

/** Applies a page's metadata to the document head. */
export function applyPageMeta({ title, description = defaultDescription, path, index = true }: PageMeta) {
  document.title = title;
  setMeta("name", "robots", index ? "index, follow" : "noindex, nofollow");
  if (!index) return;
  const url = `${siteOrigin}${path ?? "/"}`;
  setCanonical(url);
  setMeta("name", "description", description);
  setMeta("property", "og:url", url);
  setMeta("property", "og:title", title);
  setMeta("property", "og:description", description);
  setMeta("name", "twitter:title", title);
  setMeta("name", "twitter:description", description);
}

/** Sets the page's metadata whenever its title, description or path changes. */
export function usePageMeta(meta: PageMeta) {
  const { title, description, path, index } = meta;
  useEffect(() => { applyPageMeta({ title, description, path, index }); }, [title, description, path, index]);
}
