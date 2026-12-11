// The single source of the facts on the public legal and contact pages (Terms and Conditions, Privacy Policy, Refund and cancellation policy, Contact).
//
// RULES, so that nothing legal is ever invented:
//  * The VERIFIED section holds only what the repository itself states (NOTICE, README, SECURITY.md, the ControlPlane code). legal.test.tsx checks it against those files.
//  * The OPERATOR section is what only the operator can say: the legal party behind the hosted service, its address, its support address, the governing law and the legal wording of
//    liability, refunds and data protection. It is `null` until the operator supplies it. The pages show a section only when its text is supplied, and show a visible notice, listing
//    exactly what is missing, until then. Nothing here is a placeholder to be guessed at: `null` means "not published".
//  * Plain, erasable TypeScript with no imports, so that `npm run check:legal` (a Node script) can read it.

export interface LegalDetails {
  // ---- VERIFIED in the repository ----
  /** The project owner and copyright holder (NOTICE, README, CONTRIBUTING, SECURITY). Not necessarily the party that contracts with customers: see operatorName. */
  projectOwner: string;
  repositoryUrl: string;
  issuesUrl: string;
  /** GitHub's private vulnerability reporting for the repository (SECURITY.md). */
  securityReportUrl: string;
  securityPolicyUrl: string;
  codeLicence: string;

  // ---- To be supplied by the operator (null: not published) ----
  /** The legal name of the party that provides the hosted service and sells the paid plans (a person's or a company's full legal name). */
  operatorName: string | null;
  /** That party's registered or postal address, exactly as it should be published. */
  registeredAddress: string | null;
  /** The address customers write to for account, billing and refund questions. */
  supportEmail: string | null;
  /** The law and courts that govern the Terms, written as the operator wants it published. */
  governingLaw: string | null;
  /** The operator's refund terms (the refund window and how to ask), in the operator's own words. Paragraphs are separated by a blank line. */
  refundTerms: string | null;
  /** The operator's limitation of liability and warranty wording, in the operator's own words. */
  liabilityTerms: string | null;
  /** The data-protection statement: who is responsible for the data, the legal bases, the rights people have and how to use them, transfers, complaints. */
  dataProtectionStatement: string | null;
  /** When these pages took effect, as the operator wants it shown (for example 2026-12-15). */
  effectiveDate: string | null;
}

export const legalDetails: LegalDetails = {
  projectOwner: "Badr Eddine Massaalkhayr",
  repositoryUrl: "https://github.com/B4drEddine0/AWID",
  issuesUrl: "https://github.com/B4drEddine0/AWID/issues",
  securityReportUrl: "https://github.com/B4drEddine0/AWID/security/advisories/new",
  securityPolicyUrl: "https://github.com/B4drEddine0/AWID/blob/main/SECURITY.md",
  codeLicence: "Apache License 2.0",

  operatorName: null,
  registeredAddress: null,
  supportEmail: null,
  governingLaw: null,
  refundTerms: null,
  liabilityTerms: null,
  dataProtectionStatement: null,
  effectiveDate: null,
};

/**
 * The version of the Terms and Conditions and the Refund and cancellation policy that a purchase is accepted under. The billing page sends it with every purchase and the server
 * (BillingPolicy.Version in Awid.Gateway/Billing/BillingPolicy.cs) refuses a purchase unless it is exactly the server's current version, then records it with the time.
 * BUMP BOTH whenever the Terms or the Refund policy change in substance (wording, or the operator details and legal text published in them): customers then accept again.
 * legal-sources.node.test.ts keeps the two values identical.
 */
export const policyVersion = "2026-12-11";

/**
 * Paddle's Merchant of Record statement, word for word as Paddle's seller handbook tells sellers to add to their website Terms and Conditions ("Add this text on their website T&Cs",
 * https://www.paddle.com/seller-guides/seller-handbook, section "Our policies"; the handbook gives no date or version, read 2026-12-05). Do NOT reword it: Paddle reviews the site for this
 * exact wording. If Paddle changes the handbook text, change this constant and bump policyVersion.
 */
export const merchantOfRecordStatement =
  "Our order process is conducted by our online reseller Paddle.com. Paddle.com is the Merchant of Record for all our orders. Paddle provides all customer service inquiries and handles returns.";

/** The pricing and tax disclosure, shown wherever a price or a payment is: the pricing section, the billing and checkout pages and the legal pages. */
export const taxNotice = "Prices are in US dollars. Applicable taxes may be calculated at checkout, based on your location.";

/** How long the platform keeps what it stores about an account. Each value is the one the code applies (legal.test.tsx compares them with the C# defaults). */
export const retention = {
  usageDays: 400,                 // ControlPlaneOptions.UsageRetentionDays
  auditDays: 365,                 // ControlPlaneOptions.AuditRetentionDays
  sessionLifetimeDays: 14,        // ControlPlaneOptions.SessionLifetime
  sessionKeptAfterExpiryDays: 30, // RetentionService: user_sessions
  loginCodeKeptAfterExpiryDays: 1,// RetentionService: device_authorizations
} as const;

export type OperatorField =
  | "operatorName" | "registeredAddress" | "supportEmail" | "governingLaw" | "refundTerms" | "liabilityTerms" | "dataProtectionStatement" | "effectiveDate";

export const operatorFieldLabels: Record<OperatorField, string> = {
  operatorName: "the legal name of the party that provides the hosted service",
  registeredAddress: "that party's registered or postal address",
  supportEmail: "the support email address",
  governingLaw: "the governing law and courts",
  refundTerms: "the refund terms",
  liabilityTerms: "the limitation of liability and warranty wording",
  dataProtectionStatement: "the data-protection statement (who is responsible, legal bases, rights, transfers)",
  effectiveDate: "the date these pages take effect",
};

export type LegalPageId = "terms" | "privacy" | "refunds" | "contact";

/** What each page cannot be final without. */
export const requiredByPage: Record<LegalPageId, OperatorField[]> = {
  terms: ["operatorName", "registeredAddress", "governingLaw", "liabilityTerms", "effectiveDate"],
  privacy: ["operatorName", "registeredAddress", "supportEmail", "dataProtectionStatement", "effectiveDate"],
  refunds: ["refundTerms", "supportEmail", "effectiveDate"],
  contact: ["operatorName", "registeredAddress", "supportEmail"],
};

const blank = (value: string | null | undefined) => value === null || value === undefined || value.trim() === "";

/** The required details of one page that have not been supplied. */
export function missingFor(page: LegalPageId, details: LegalDetails = legalDetails): OperatorField[] {
  return requiredByPage[page].filter((field) => blank(details[field]));
}

/** Everything still missing across all pages (each field once). Empty means the pages can be published as final. */
export function missingLegalDetails(details: LegalDetails = legalDetails): OperatorField[] {
  const all = new Set<OperatorField>();
  for (const page of Object.keys(requiredByPage) as LegalPageId[]) for (const field of missingFor(page, details)) all.add(field);
  return [...all];
}

/** Splits supplied text into paragraphs (blank lines separate them). */
export function paragraphs(text: string): string[] {
  return text.split(/\r?\n\s*\r?\n/).map((p) => p.trim()).filter((p) => p.length > 0);
}
