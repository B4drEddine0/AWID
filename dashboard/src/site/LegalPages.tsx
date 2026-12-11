import { useEffect, type ReactNode } from "react";
import { Link, useLocation } from "react-router-dom";
import { isFinal, legalDetails, merchantOfRecordStatement, missingFor, operatorFieldLabels, paragraphs, pendingConfirmations, policyVersion, retention, taxNotice, type LegalDetails, type LegalPageId } from "./legal";
import { legalLinks } from "./LegalLinks";
import { PublicLayout } from "./PublicLayout";
import { legalPaths } from "../routes";
import { usePageMeta } from "../seo";
import "../styles/docs.css";
import "../styles/legal.css";

// Every sentence on these pages is either (a) a fact the repository states and legal.test.tsx checks, or (b) text the operator supplied in legal.ts, shown as written. Where the operator
// has not supplied what a section needs, the section is left out and the notice at the top says so. While the operator's legal wording is not confirmed, every page says it is NOT FINAL
// and each section of operator wording carries a "draft" label.

type Props = { details?: LegalDetails };

function Frame({ page, title, summary, details, children }: { page: LegalPageId; title: string; summary: string; details: LegalDetails; children: ReactNode }) {
  const missing = missingFor(page, details);
  const { hash } = useLocation();
  usePageMeta({ title: `${title} · AWID`, description: summary, path: legalPaths[page] });
  useEffect(() => { if (hash) document.getElementById(hash.slice(1))?.scrollIntoView?.(); }, [hash]);
  return (
    <PublicLayout>
      <div className="legal">
        <article className="docs-article" aria-labelledby="legal-title">
          <header className="docs-header">
            <h1 id="legal-title">{title}</h1>
            <p className="docs-summary">{summary}</p>
            {details.effectiveDate && <p className="small muted">Effective {details.effectiveDate}</p>}
            {(page === "terms" || page === "refunds") && <p className="small muted" data-testid="policy-version">Version {policyVersion}</p>}
          </header>
          {!isFinal(page, details) && (
            <div className="doc-note doc-note-warning" role="note" data-testid="legal-incomplete">
              <div>
                <p><strong>NOT FINAL.</strong> This page is a draft and is not yet the final version.</p>
                {missing.length > 0 && (
                  <>
                    <p>The operator has not published these details yet, so the sections that depend on them are not shown:</p>
                    <ul className="doc-list" data-testid="legal-missing">{missing.map((field) => <li key={field}>{operatorFieldLabels[field]}</li>)}</ul>
                  </>
                )}
                {!details.legalWordingConfirmed && (
                  <>
                    <p>Sections marked as drafts are proposed wording, subject to legal confirmation. Also pending:</p>
                    <ul className="doc-list" data-testid="legal-pending">{pendingConfirmations.map((item) => <li key={item}>{item}</li>)}</ul>
                  </>
                )}
              </div>
            </div>
          )}
          {children}
          <nav aria-label="Other legal pages" className="legal-others">
            {legalLinks.filter((l) => l.label !== title).map((l) => <Link key={l.to} to={l.to}>{l.label}</Link>)}
          </nav>
        </article>
      </div>
    </PublicLayout>
  );
}

function Section({ id, title, children }: { id: string; title: string; children: ReactNode }) {
  return (
    <section id={id} className="docs-section" aria-labelledby={`${id}-title`}>
      <h2 id={`${id}-title`}>{title}</h2>
      {children}
    </section>
  );
}

/** Operator-supplied text, shown as written, one paragraph per blank-line-separated block; labelled as a draft until the legal wording is confirmed. */
function Verbatim({ text, details }: { text: string; details: LegalDetails }) {
  return (
    <>
      {!details.legalWordingConfirmed && <p className="legal-draft" data-testid="legal-draft">Draft, subject to legal confirmation</p>}
      {paragraphs(text).map((p, i) => <p key={i} className="legal-verbatim">{p}</p>)}
    </>
  );
}

/** "Name, address", or "Name (city, country)" while only the location is published. */
function Operator({ details }: { details: LegalDetails }) {
  return (
    <>
      <strong>{details.operatorName}</strong>
      {details.registeredAddress ? <>, {details.registeredAddress}</> : details.operatorLocation ? <> ({details.operatorLocation})</> : null}
    </>
  );
}

export function TermsPage({ details = legalDetails }: Props) {
  return (
    <Frame page="terms" title="Terms and Conditions" summary="How the AWID hosted service is offered." details={details}>
      <Section id="who" title="Who provides the service">
        <p>
          AWID is an open-source project owned and maintained by {details.projectOwner}; its source code is at <a href={details.repositoryUrl}>{details.repositoryUrl.replace("https://", "")}</a> under
          the {details.codeLicence}. These terms are about the hosted service, not the licence of the code.
        </p>
        {details.operatorName && (
          <p>
            The hosted service, and the paid plans, are provided by <Operator details={details} />.
          </p>
        )}
      </Section>

      <Section id="service" title="The service">
        <p>
          AWID has two parts that share one account and one dashboard: <strong>AWID Tunnel</strong>, which gives an application running on your computer a public HTTPS address, and
          <strong> AWID Deploy</strong>, which runs a container image as a deployment with its own address. The command-line tool is <code>awid</code>.
        </p>
        <p>
          The service is at an early stage and is run by its maintainer: it is offered without a promise of availability. What it supports today, and its limits, are listed in the{" "}
          <Link to="/docs/limits">documentation</Link>. Temporary tunnels without an account exist only where the operator has switched them on.
        </p>
      </Section>

      <Section id="accounts" title="Accounts">
        <p>
          An account uses an email address and a password. Some actions, such as creating access tokens and reserving subdomains, need a verified email address. Sessions and access tokens can
          be revoked in the dashboard.
        </p>
      </Section>

      <Section id="plans" title="Plans and limits">
        <p>
          There are four plans: Free, Starter, Pro and Business. Each has limits on running deployments, saved projects and the resources of each deployment; they are enforced by the
          platform and shown on the <a href="/#pricing">pricing page</a>. The Free plan is fair use too, and abusive traffic is suspended. Accounts and deployments that abuse the service can be
          suspended or banned.
        </p>
      </Section>

      <Section id="payment" title="Prices, payment and taxes">
        <p>Paid plans are billed monthly in US dollars, and are offered only while the platform says they are available.</p>
        <p className="legal-mor" data-testid="merchant-of-record">{merchantOfRecordStatement}</p>
        <p>Card details are typed into Paddle's checkout and are never seen by AWID. {taxNotice}</p>
        <p>
          Before a paid plan is bought, you are asked to accept these Terms and the <Link to="/refund-policy">Refund and cancellation policy</Link>; payment cannot start until you do.
          AWID records the version you accepted and the time. How to cancel, how plan changes are charged and how refunds work are in the Refund and cancellation policy.
        </p>
      </Section>

      {details.liabilityTerms && (
        <Section id="liability" title="Liability and warranties">
          <Verbatim text={details.liabilityTerms} details={details} />
        </Section>
      )}

      {details.governingLaw && (
        <Section id="law" title="Governing law">
          <Verbatim text={details.governingLaw} details={details} />
        </Section>
      )}

      <Section id="contact" title="Contact">
        <p>How to reach us, and how to report a security problem: <Link to="/contact">Contact</Link>.</p>
      </Section>
    </Frame>
  );
}

export function PrivacyPage({ details = legalDetails }: Props) {
  return (
    <Frame page="privacy" title="Privacy Policy" summary="What AWID stores about you, why, for how long, and who else is involved." details={details}>
      {(details.operatorName || details.dataProtectionStatement) && (
        <Section id="responsible" title="Who is responsible, and your rights">
          {details.operatorName && (
            <p>The hosted service is provided by <Operator details={details} />.</p>
          )}
          {details.dataProtectionStatement && <Verbatim text={details.dataProtectionStatement} details={details} />}
        </Section>
      )}

      <Section id="data" title="What AWID stores">
        <ul className="doc-list">
          <li><strong>Your account:</strong> your email address, display name and a hash of your password (the password itself is never stored), and when the account was created.</li>
          <li><strong>Sessions and sign-in:</strong> your signed-in sessions, checked on the server on every request, and the short-lived codes used when the command-line tool signs in through the browser.</li>
          <li><strong>Access tokens:</strong> only a hash of each token, with its name and dates. The token itself is shown once, when you create it.</li>
          <li><strong>Projects and subdomains:</strong> the projects you create and the subdomains you reserve.</li>
          <li><strong>Usage:</strong> per day and per subdomain, the number of requests and errors and the bytes in and out. Request and response bodies, query strings and tokens are not stored or logged.</li>
          <li><strong>Security activity:</strong> events such as sign-ins and token changes, with the time, the IP address the request came from and a short label (for example a token name or subdomain).</li>
          <li><strong>Deployments:</strong> the settings you give AWID Deploy. Environment variable values are stored encrypted, and values marked secret are never shown again.</li>
          <li><strong>Container images:</strong> the images you push with <code>awid deploy push</code> are stored in AWID's private container registry, in a space only your account can push to. Deleting a deployment does not yet delete its images: ask through the <Link to="/contact">contact page</Link> to have them removed.</li>
          <li><strong>Application output:</strong> what a deployment writes to its standard output and error is kept on the server in a rotating buffer (at most three files of 10 MB for each container) so that you can read it with <code>awid deploy logs</code>, and is removed with the container.</li>
          <li><strong>Billing:</strong> your plan, the state of your subscription, your invoices and payments (amount, currency, status and dates) and the identifiers Paddle gives your customer record and subscription. Card numbers are never seen by AWID.</li>
          <li><strong>Acceptance of the Terms:</strong> each time you accept the Terms and the Refund and cancellation policy before a purchase, the version you accepted, the plan and the time.</li>
          <li><strong>Email:</strong> when email delivery is switched on, the messages AWID sends you (email verification and password reset) are sent through Azure Communication Services.</li>
        </ul>
      </Section>

      <Section id="retention" title="How long it is kept">
        <ul className="doc-list">
          <li>Usage counters: {retention.usageDays} days.</li>
          <li>Security activity: {retention.auditDays} days. When an account is deleted, the events stay without the link to the account.</li>
          <li>Sessions last {retention.sessionLifetimeDays} days, and an expired session is removed {retention.sessionKeptAfterExpiryDays} days after it expires.</li>
          <li>Browser sign-in codes are removed {retention.loginCodeKeptAfterExpiryDays} day after they expire.</li>
          <li>Database backups (encrypted): each server keeps its 14 most recent daily backups, and the off-site copies are deleted 45 days after they are made (the operator can still recover a deleted copy for 14 days). Data removed from the service can therefore remain in a backup for up to 59 days.</li>
        </ul>
        <p>Other data is kept while your account exists. The dashboard does not yet offer self-service account deletion or a data export: ask through the <Link to="/contact">contact page</Link>.</p>
      </Section>

      <Section id="providers" title="Other parties">
        <ul className="doc-list">
          <li><strong>Paddle</strong> takes payments for paid plans and acts as the Merchant of Record. Its checkout opens from the payment page only.</li>
          <li><strong>Cloudflare</strong> provides DNS for AWID's domains and, when it is switched on, the human check on the sign-in and registration pages. Traffic to AWID does not pass through Cloudflare's proxy.</li>
          <li><strong>Microsoft Azure</strong> hosts the service and its container registry in its Denmark East region and the encrypted database backups in its Germany West Central region and, when email delivery is on, sends its email.</li>
        </ul>
      </Section>

      <Section id="cookies" title="Cookies and browser storage">
        <ul className="doc-list">
          <li>One session cookie keeps you signed in. It is needed for the service to work and is not used for tracking.</li>
          <li>Your browser stores your light or dark theme choice and which notifications you have seen, and, during a payment, a flag that the payment page was reloaded.</li>
          <li>AWID uses no analytics, advertising or tracking scripts or cookies. The fonts are served by AWID itself.</li>
          <li>Paddle's checkout, on the payment page only, is loaded from Paddle and may use its own storage.</li>
        </ul>
      </Section>

      <Section id="contact" title="Questions">
        <p>
          Questions about your data: {details.supportEmail ? <><a href={`mailto:${details.supportEmail}`}>{details.supportEmail}</a>, or </> : null}the <Link to="/contact">contact page</Link>.
        </p>
      </Section>
    </Frame>
  );
}

export function RefundPolicyPage({ details = legalDetails }: Props) {
  return (
    <Frame page="refunds" title="Refund and cancellation policy" summary="How to cancel, how plan changes are charged, and how refunds work." details={details}>
      <Section id="cancel" title="Cancelling">
        <p>
          You can cancel at any time in <strong>Plans and billing</strong> by choosing the Free plan. Cancelling stops the renewal; you keep your paid plan until the end of the period you
          already paid for. Choosing your current plan again withdraws a scheduled cancellation or downgrade.
        </p>
      </Section>

      <Section id="changes" title="Changing plan">
        <ul className="doc-list">
          <li><strong>Upgrading</strong> takes effect immediately and is charged on a prorated basis. It is applied only if the payment succeeds; if it does not, nothing changes and nothing is charged.</li>
          <li><strong>Downgrading</strong> takes effect at the end of the period you paid for, and the next renewal is at the new price.</li>
          <li>
            If a renewal payment fails, Paddle retries it. Until it succeeds, AWID Tunnel keeps your plan until the end of the period you paid for, but AWID Deploy treats the plan as unpaid:
            nothing can be created, started, updated or restarted, and running deployments are stopped (never deleted) 72 hours later. Everything comes back by itself once the payment
            is confirmed. You can always stop the renewal.
          </li>
        </ul>
      </Section>

      <Section id="tax" title="Prices and taxes">
        <p>{taxNotice}</p>
      </Section>

      <Section id="refunds" title="Refunds">
        <p>
          Payments are taken by Paddle, which acts as the Merchant of Record. When a full refund or a chargeback is approved, the paid plan ends. A partial refund or a credit does not change
          your access.
        </p>
        {details.refundTerms && <Verbatim text={details.refundTerms} details={details} />}
      </Section>

      <Section id="contact" title="Asking about a payment">
        <p>
          Billing questions and refund requests: {details.supportEmail ? <><a href={`mailto:${details.supportEmail}`}>{details.supportEmail}</a>, or </> : null}the <Link to="/contact">contact page</Link>.
        </p>
      </Section>
    </Frame>
  );
}

export function ContactPage({ details = legalDetails }: Props) {
  return (
    <Frame page="contact" title="Contact" summary="How to reach AWID, and how to report a security problem." details={details}>
      {(details.supportEmail || details.operatorName) && (
        <Section id="support" title="Support and billing">
          {details.supportEmail && <p>Account, billing and refund questions: <a href={`mailto:${details.supportEmail}`}>{details.supportEmail}</a></p>}
          {details.operatorName && (
            <p>The hosted service is provided by <Operator details={details} />.</p>
          )}
        </Section>
      )}

      <Section id="questions" title="Bugs, questions and ideas">
        <p>
          The software is developed in the open. Report a bug or ask a question in the <a href={details.issuesUrl}>issue tracker</a>. Issues are public: never put a password, a token or
          personal data in one.
        </p>
      </Section>

      <Section id="security" title="Report a security problem">
        <p>
          Report a vulnerability privately through <a href={details.securityReportUrl}>GitHub's private vulnerability reporting</a>, and never in a public issue. What to include and what is in
          scope is in the <a href={details.securityPolicyUrl}>security policy</a>.
        </p>
      </Section>

      <Section id="project" title="The project">
        <p>
          AWID is owned and maintained by {details.projectOwner}. Source code: <a href={details.repositoryUrl}>{details.repositoryUrl.replace("https://", "")}</a>, under the {details.codeLicence}.
        </p>
      </Section>
    </Frame>
  );
}
