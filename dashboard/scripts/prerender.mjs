// After `vite build`: writes dist/pages/<path>.html for every public page (docs, legal, contact), each a copy of the
// built index.html with that page's own title, description, canonical address and social tags, and its text in #root.
// The gateway serves these for their paths and index.html for every other path. Run by `npm run build`.
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { createServer } from "vite";

const origin = "https://awid.dev";
const dist = join(process.cwd(), "dist");
const shell = readFileSync(join(dist, "index.html"), "utf-8");

const escape = (text) => text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

/** Replaces exactly one match of `pattern` in `html`; fails the build if the shell no longer has it. */
function replaceOnce(html, pattern, replacement, what) {
  const matches = html.match(new RegExp(pattern.source, "g")) ?? [];
  if (matches.length !== 1) throw new Error(`prerender: expected one ${what} in dist/index.html, found ${matches.length}`);
  return html.replace(pattern, () => replacement);
}

const server = await createServer({ configFile: false, logLevel: "error", appType: "custom", server: { middlewareMode: true, hmr: false } });
try {
  const { prerenderedPages } = await server.ssrLoadModule("/src/prerender.tsx");
  const pages = prerenderedPages();
  for (const page of pages) {
    const url = `${origin}${page.path}`;
    const title = escape(page.title);
    const description = escape(page.description);
    let html = shell;
    html = replaceOnce(html, /<title>[^<]*<\/title>/, `<title>${title}</title>`, "title");
    html = replaceOnce(html, /<meta name="description" content="[^"]*" \/>/, `<meta name="description" content="${description}" />`, "description");
    html = replaceOnce(html, /<link rel="canonical" href="[^"]*" \/>/, `<link rel="canonical" href="${url}" />`, "canonical");
    html = replaceOnce(html, /<meta property="og:url" content="[^"]*" \/>/, `<meta property="og:url" content="${url}" />`, "og:url");
    html = replaceOnce(html, /<meta property="og:title" content="[^"]*" \/>/, `<meta property="og:title" content="${title}" />`, "og:title");
    html = replaceOnce(html, /<meta property="og:description" content="[^"]*" \/>/, `<meta property="og:description" content="${description}" />`, "og:description");
    html = replaceOnce(html, /<meta name="twitter:title" content="[^"]*" \/>/, `<meta name="twitter:title" content="${title}" />`, "twitter:title");
    html = replaceOnce(html, /<meta name="twitter:description" content="[^"]*" \/>/, `<meta name="twitter:description" content="${description}" />`, "twitter:description");
    html = replaceOnce(html, /<div id="root"><\/div>/, `<div id="root">${page.body}</div>`, "root element");
    const file = join(dist, "pages", `${page.path.replace(/^\//, "")}.html`);
    mkdirSync(dirname(file), { recursive: true });
    writeFileSync(file, html);
  }
  console.log(`prerender: wrote ${pages.length} pages to dist/pages`);
} finally {
  await server.close();
}
