import { renderToStaticMarkup } from "react-dom/server";
import { StaticRouter } from "react-router-dom";
import { docPages } from "./docs/pages";
import { legalPaths } from "./routes";
import { legalPageText } from "./site/legal";

// The public pages the build writes as their own HTML files (scripts/prerender.mjs), so that the first HTML a search
// engine receives already has the page's own title, description and canonical address, and the docs' text, before
// any JavaScript runs. The app replaces the content when it starts. The home page is index.html itself.

export type PrerenderedPage = { path: string; title: string; description: string; body: string };

function docBody(page: (typeof docPages)[number], path: string): string {
  return renderToStaticMarkup(
    <StaticRouter location={path}>
      <main className="docs-article">
        <h1>{page.title}</h1>
        <p className="docs-summary">{page.summary}</p>
        {page.sections.map((section) => (
          <section key={section.id} id={section.id}>
            <h2>{section.title}</h2>
            {section.body}
          </section>
        ))}
      </main>
    </StaticRouter>,
  );
}

export function prerenderedPages(): PrerenderedPage[] {
  const docs = docPages.map((page) => {
    const path = page.slug ? `/docs/${page.slug}` : "/docs";
    return { path, title: `${page.title} · AWID docs`, description: page.summary, body: docBody(page, path) };
  });
  const legal = (Object.keys(legalPageText) as (keyof typeof legalPageText)[]).map((id) => {
    const { title, summary } = legalPageText[id];
    const body = renderToStaticMarkup(<main><h1>{title}</h1><p>{summary}</p></main>);
    return { path: legalPaths[id], title: `${title} · AWID`, description: summary, body };
  });
  return [...docs, ...legal];
}
