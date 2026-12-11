import { useEffect, useMemo, useRef, useState } from "react";
import { Link, NavLink, useLocation, useParams } from "react-router-dom";
import { Icon } from "../components/Icon";
import { PublicLayout } from "../site/PublicLayout";
import { usePageMeta } from "../seo";
import { textOf } from "./blocks";
import { docGroups, docPages, docPath, findDoc, type DocPage } from "./pages";
import "../styles/docs.css";

interface Hit { page: DocPage; sectionId?: string; title: string; text: string }

/** One entry per page and per section, with its plain text. Built once. */
function buildIndex(): Hit[] {
  const hits: Hit[] = [];
  for (const page of docPages) {
    hits.push({ page, title: page.title, text: page.summary });
    for (const s of page.sections) hits.push({ page, sectionId: s.id, title: s.title, text: textOf(s.body) });
  }
  return hits;
}

/** Sections whose title or text contains every word of the query, title matches first. */
export function searchDocs(index: Hit[], query: string): Hit[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length === 0) return [];
  const scored = index
    .map((hit) => {
      const title = `${hit.page.title} ${hit.title}`.toLowerCase();
      const text = hit.text.toLowerCase();
      if (!words.every((w) => title.includes(w) || text.includes(w))) return null;
      return { hit, score: words.filter((w) => title.includes(w)).length };
    })
    .filter((x): x is { hit: Hit; score: number } => x !== null);
  return scored.sort((a, b) => b.score - a.score).slice(0, 8).map((x) => x.hit);
}

function snippet(text: string, query: string): string {
  const first = query.toLowerCase().split(/\s+/).find(Boolean) ?? "";
  const at = Math.max(0, text.toLowerCase().indexOf(first));
  const start = Math.max(0, at - 50);
  return `${start > 0 ? "…" : ""}${text.slice(start, start + 140).trim()}${start + 140 < text.length ? "…" : ""}`;
}

function DocsSearch({ onNavigate }: { onNavigate: () => void }) {
  const index = useMemo(buildIndex, []);
  const [query, setQuery] = useState("");
  const results = useMemo(() => searchDocs(index, query), [index, query]);
  const trimmed = query.trim();

  return (
    <div className="docs-search" role="search">
      <label htmlFor="docs-search-input" className="visually-hidden">Search the documentation</label>
      <input
        id="docs-search-input"
        type="search"
        placeholder="Search the docs"
        autoComplete="off"
        value={query}
        onChange={(e) => setQuery(e.target.value)}
        onKeyDown={(e) => { if (e.key === "Escape") setQuery(""); }}
        aria-describedby="docs-search-status"
      />
      <p id="docs-search-status" className="visually-hidden" aria-live="polite">
        {trimmed ? `${results.length} result${results.length === 1 ? "" : "s"}` : ""}
      </p>
      {trimmed && (
        <div className="docs-results">
          {results.length === 0 ? (
            <p className="docs-results-empty">Nothing matches "{trimmed}".</p>
          ) : (
            <ul>
              {results.map((hit) => (
                <li key={`${hit.page.slug}#${hit.sectionId ?? ""}`}>
                  <Link to={docPath(hit.page, hit.sectionId)} onClick={() => { setQuery(""); onNavigate(); }}>
                    <span className="docs-result-title">{hit.sectionId ? `${hit.page.title}: ${hit.title}` : hit.title}</span>
                    <span className="docs-result-text">{snippet(hit.text, trimmed)}</span>
                  </Link>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}

function DocsNav({ current, onNavigate }: { current?: DocPage; onNavigate: () => void }) {
  return (
    <nav aria-label="Documentation" className="docs-nav">
      {docGroups.map((group) => (
        <div key={group} className="docs-nav-group">
          <p className="docs-nav-group-title" id={`docs-group-${group.replace(/\s+/g, "-").toLowerCase()}`}>{group}</p>
          <ul aria-labelledby={`docs-group-${group.replace(/\s+/g, "-").toLowerCase()}`}>
        {docPages.filter((p) => p.group === group).map((page) => (
          <li key={page.slug}>
            <NavLink to={docPath(page)} end onClick={onNavigate} className={({ isActive }) => (isActive ? "docs-nav-link active" : "docs-nav-link")}>
              {page.title}
            </NavLink>
            {current === page && (
              <ul className="docs-nav-sections">
                {page.sections.map((s) => (
                  <li key={s.id}><Link to={docPath(page, s.id)} onClick={onNavigate}>{s.title}</Link></li>
                ))}
              </ul>
            )}
          </li>
        ))}
          </ul>
        </div>
      ))}
    </nav>
  );
}

/** The first page of a page's group: where its breadcrumb's middle link goes. */
const groupHome = (page: DocPage) => docPages.find((p) => p.group === page.group);

export function DocsPage() {
  const slug = useParams()["*"]?.replace(/\/+$/, "") ?? "";
  const page = findDoc(slug);
  const { hash } = useLocation();
  const [menuOpen, setMenuOpen] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const firstRender = useRef(true);

  const position = page ? docPages.indexOf(page) : -1;
  const previous = position > 0 ? docPages[position - 1] : undefined;
  const next = position >= 0 && position < docPages.length - 1 ? docPages[position + 1] : undefined;

  usePageMeta(page
    ? { title: `${page.title} · AWID docs`, description: page.summary, path: page.slug ? `/docs/${page.slug}` : "/docs" }
    : { title: "Page not found · AWID docs", index: false });

  // A new page starts at its heading (focus for keyboard and screen-reader users); a #section link scrolls to it.
  useEffect(() => {
    setMenuOpen(false);
    const id = decodeURIComponent(hash.slice(1));
    const target = id ? document.getElementById(id) : null;
    if (target) {
      target.scrollIntoView?.();
      if (!firstRender.current) {
        target.querySelector<HTMLElement>("h2")?.focus({ preventScroll: true });
      }
    } else {
      window.scrollTo(0, 0);
      if (!firstRender.current) heading.current?.focus({ preventScroll: true });
    }
    firstRender.current = false;
  }, [slug, hash]);

  return (
    <PublicLayout>
      <div className="docs">
        <aside className="docs-sidebar">
          <DocsSearch onNavigate={() => setMenuOpen(false)} />
          <button type="button" className="button docs-menu-button" aria-expanded={menuOpen} aria-controls="docs-nav-panel" onClick={() => setMenuOpen((o) => !o)}>
            <Icon name={menuOpen ? "close" : "book"} />
            {menuOpen ? "Close contents" : "All documentation pages"}
          </button>
          <div id="docs-nav-panel" className={menuOpen ? "docs-nav-panel is-open" : "docs-nav-panel"}>
            <DocsNav current={page} onNavigate={() => setMenuOpen(false)} />
          </div>
        </aside>

        <article className="docs-article" aria-labelledby="doc-title">
          {page ? (
            <>
              <header className="docs-header">
                <nav aria-label="Breadcrumb" className="docs-breadcrumb">
                  <ol>
                    <li><Link to="/docs">Docs</Link></li>
                    <li>{groupHome(page) && groupHome(page) !== page ? <Link to={docPath(groupHome(page)!)}>{page.group}</Link> : page.group}</li>
                    <li aria-current="page">{page.title}</li>
                  </ol>
                </nav>
                <h1 id="doc-title" ref={heading} tabIndex={-1}>{page.title}</h1>
                <p className="docs-summary">{page.summary}</p>
              </header>
              {page.sections.length > 2 && (
                <nav aria-label="On this page" className="docs-toc">
                  <p className="docs-toc-title">On this page</p>
                  <ul>
                    {page.sections.map((s) => <li key={s.id}><Link to={docPath(page, s.id)}>{s.title}</Link></li>)}
                  </ul>
                </nav>
              )}
              {page.sections.map((s) => (
                <section key={s.id} id={s.id} className="docs-section" aria-labelledby={`${s.id}-title`}>
                  <h2 id={`${s.id}-title`} tabIndex={-1}>
                    {s.title}
                    <Link to={docPath(page, s.id)} className="docs-anchor" aria-label={`Link to ${s.title}`}>#</Link>
                  </h2>
                  {s.body}
                </section>
              ))}
              <nav aria-label="Previous and next page" className="docs-pager">
                {previous ? <Link to={docPath(previous)} className="docs-pager-link"><span className="small muted">Previous</span>{previous.title}</Link> : <span />}
                {next && <Link to={docPath(next)} className="docs-pager-link docs-pager-next"><span className="small muted">Next</span>{next.title}</Link>}
              </nav>
            </>
          ) : (
            <header className="docs-header">
              <h1 id="doc-title" ref={heading} tabIndex={-1}>Page not found</h1>
              <p className="docs-summary">There is no documentation page at this address. Search above, or start from the <Link to="/docs">introduction</Link>.</p>
            </header>
          )}
        </article>
      </div>
    </PublicLayout>
  );
}
