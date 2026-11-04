import { useState, type FormEvent } from "react";
import { api, ApiError, type Project } from "../api";
import { Card, ConfirmButton, CopyButton, Empty, ErrorBanner, Field, Loading, PageHeader, StatusBadge, useAsync } from "../components/ui";
import { formatDate } from "../format";

const subdomainPattern = /^[a-z0-9](?:[a-z0-9-]{1,61}[a-z0-9])$/;

export function subdomainError(value: string): string | null {
  return subdomainPattern.test(value) ? null : "Use 3-63 lowercase letters, digits or hyphens, not starting or ending with a hyphen.";
}

function deleteMessage(project: Project): string {
  const count = project.subdomains.length;
  if (count === 0) return "The project is deleted.";
  return `The project is deleted and its ${count === 1 ? "subdomain is" : `${count} subdomains are`} released. Anyone could then claim ${count === 1 ? "it" : "them"}.`;
}

function ProjectCard({ project, onChanged }: { project: Project; onChanged: () => Promise<void> }) {
  const [subdomain, setSubdomain] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const inputId = `reserve-${project.id}`;

  async function reserve(event: FormEvent) {
    event.preventDefault();
    const value = subdomain.trim().toLowerCase();
    const invalid = subdomainError(value);
    if (invalid) {
      setError(invalid);
      return;
    }
    setBusy(true);
    try {
      await api.reserveSubdomain(project.id, value);
      setSubdomain("");
      setError(null);
      await onChanged();
    } catch (e) {
      setError(e instanceof ApiError ? e.message : "Could not reserve the subdomain.");
    } finally {
      setBusy(false);
    }
  }

  async function act(action: () => Promise<void>) {
    setActionError(null);
    try {
      await action();
      await onChanged();
    } catch (e) {
      setActionError(e instanceof Error ? e.message : "The action failed.");
    }
  }

  return (
    <section className="card" aria-labelledby={`project-${project.id}`}>
      <div className="card-header project-header">
        <div>
          <h2 id={`project-${project.id}`}>{project.name}</h2>
          <span className="cell-sub">Created {formatDate(project.createdAt)}</span>
        </div>
        <div className="row-actions">
          <ConfirmButton label="Delete project" confirmLabel="Delete project" message={deleteMessage(project)} onConfirm={() => act(() => api.deleteProject(project.id))} />
        </div>
      </div>

      {actionError && <ErrorBanner message={actionError} />}

      {project.subdomains.length === 0 ? (
        <p className="section-note">No reserved subdomains yet. Reserve one so your address stays the same and nobody else can use it, even while you are offline.</p>
      ) : (
        <ul className="list">
          {project.subdomains.map((s) => {
            const command = `awid http 3000 --subdomain ${s.subdomain}`;
            return (
              <li key={s.id} className="list-row subdomain-row">
                <div className="subdomain-main">
                  <span className="link-row">
                    <a href={s.publicUrl} target="_blank" rel="noopener noreferrer">{s.publicUrl}</a>
                    <StatusBadge online={s.online} />
                  </span>
                  <span className="cell-sub">Start it with <code>{command}</code> (use your app's port)</span>
                </div>
                <div className="panel-actions">
                  <CopyButton value={command} label="Copy command" />
                </div>
                <div className="row-actions">
                  <ConfirmButton
                    label="Release"
                    confirmLabel={`Release ${s.subdomain}`}
                    message={`Anyone could then claim ${s.subdomain}.${s.online ? " The tunnel using it stays connected until it disconnects." : ""}`}
                    onConfirm={() => act(() => api.releaseSubdomain(project.id, s.id))}
                  />
                </div>
              </li>
            );
          })}
        </ul>
      )}

      <form onSubmit={reserve} className="inline-form" noValidate>
        <Field label="Reserve a subdomain" error={error ?? undefined} hint="3-63 lowercase letters, digits or hyphens.">
          <input
            id={inputId}
            value={subdomain}
            maxLength={63}
            placeholder="e.g. my-app"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={error ? true : undefined}
            onChange={(e) => { setSubdomain(e.target.value); setError(null); }}
          />
        </Field>
        <button className="button" disabled={busy || !subdomain.trim()}>{busy ? "Reserving…" : "Reserve"}</button>
      </form>
    </section>
  );
}

export function ProjectsPage() {
  const { data, error, loading, reload } = useAsync(api.projects);
  const [name, setName] = useState("");
  const [formError, setFormError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function create(event: FormEvent) {
    event.preventDefault();
    setBusy(true);
    try {
      await api.createProject(name.trim());
      setName("");
      setFormError(null);
      await reload();
    } catch (e) {
      setFormError(e instanceof ApiError ? e.message : "Could not create the project.");
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <PageHeader title="Projects" description="Group the subdomains you reserve. A reserved subdomain is yours alone: only your account can start a tunnel on it." />
      <Card title="New project">
        <form onSubmit={create} className="inline-form">
          <Field label="Name" error={formError ?? undefined}>
            <input required maxLength={100} placeholder="e.g. Storefront" value={name} aria-invalid={formError ? true : undefined} onChange={(e) => setName(e.target.value)} />
          </Field>
          <button className="button button-primary" disabled={busy || !name.trim()}>{busy ? "Creating…" : "Create project"}</button>
        </form>
      </Card>
      {error ? <ErrorBanner message={error} onRetry={reload} /> : !data && loading ? <Card><Loading lines={4} /></Card> : data!.length === 0 ? (
        <Card><Empty title="No projects yet">Create a project above, then reserve the subdomains you want to keep.</Empty></Card>
      ) : (
        data!.map((p) => <ProjectCard key={p.id} project={p} onChanged={reload} />)
      )}
    </>
  );
}
