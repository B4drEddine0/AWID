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
  /** How the website names the owner (footer, Terms, Contact): the name the operator chose to publish. The full name stays in the repository's own files (NOTICE, README). */
  ownerDisplayName: string;

  // ---- To be supplied by the operator (null: not published) ----
  /** The legal name of the party that provides the hosted service and sells the paid plans (a person's or a company's full legal name). */
  operatorName: string | null;
  /** That party's registered or postal address, exactly as it should be published. */
  registeredAddress: string | null;
  /** Where the operator is based (city and country), shown while the full address is not published. Not a substitute for registeredAddress. */
  operatorLocation: string | null;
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
  /** When these pages took effect: the ACTUAL publication date of the finalised pages (never backdated). Null while they are drafts. */
  effectiveDate: string | null;
  /**
   * Whether the operator has confirmed the legal wording (governing law, liability, refunds, data protection) and the pages can be published as
   * final. While false, every page says it is NOT FINAL and each drafted section is labelled as a draft awaiting legal confirmation, even when no detail is missing.
   */
  legalWordingConfirmed: boolean;
}

export const legalDetails: LegalDetails = {
  projectOwner: "Badr Eddine Massaalkhayr",
  repositoryUrl: "https://github.com/B4drEddine0/AWID",
  issuesUrl: "https://github.com/B4drEddine0/AWID/issues",
  securityReportUrl: "https://github.com/B4drEddine0/AWID/security/advisories/new",
  securityPolicyUrl: "https://github.com/B4drEddine0/AWID/blob/main/SECURITY.md",
  codeLicence: "Apache License 2.0",
  ownerDisplayName: "Badreddine",   // chosen by the operator on 2026-12-28

  // Supplied by the operator on 2026-12-11 and updated on 2026-12-28: an individual, publishing the name AWID is registered under and the postal address below.
  // The operator approved the four texts below for publication as final on 2026-12-28 (legalWordingConfirmed: true).
  operatorName: "Badreddine (an individual, trading as AWID)",
  registeredAddress: "Avenue Bouregrag, Sala Al Jadida, Morocco",
  operatorLocation: "Sala Al Jadida, Morocco",
  supportEmail: "support@awid.dev",
  governingLaw: [
    "These Terms are governed by the law of the Kingdom of Morocco. Any dispute about them, or about the service, is decided by the competent courts in Morocco.",
    "Nothing in this section takes away the protection that the mandatory rules of the law of the country where you live as a consumer give you, or your right to bring a claim before the courts that those rules allow.",
  ].join("\n\n"),
  liabilityTerms: [
    "AWID is provided on an \"as available\" basis. We make reasonable efforts to keep it reliable and secure, but we do not promise that it will always be available, uninterrupted or free of errors.",
    "The service can be interrupted for planned or urgent maintenance, for security reasons, or because of problems with the third-party infrastructure it runs on, such as the hosting provider, the network, DNS or the payment provider. We try to keep interruptions short and to give notice of planned maintenance where we reasonably can.",
    "You are responsible for the applications you expose or deploy with AWID, for what they do and for keeping your own copies of your code and data.",
    "To the extent the law allows, we are not liable for indirect or consequential losses, such as loss of profits, revenue, business or data, arising from your use of the service or from its unavailability.",
    "Nothing in these Terms limits or excludes any liability that cannot legally be limited or excluded, including liability for fraud, gross negligence or wilful misconduct, or for death or personal injury caused by negligence, and nothing in them affects the rights that consumer-protection law gives you and that cannot be waived by contract.",
  ].join("\n\n"),
  refundTerms: [
    "Cancelling stops future renewals. You keep the plan until the end of the period you have already paid for, and you are not charged again.",
    "We do not automatically refund the unused part of a subscription period when you cancel or downgrade. You can still ask us, and we look at each request fairly.",
    "Duplicate charges and billing errors (for example being charged twice, charged the wrong amount, or charged after a cancellation that had taken effect) are refunded in full once confirmed.",
    "If a paid feature is unavailable for a substantial part of a billing period because of a failure on our side, you can ask for a refund or a credit in proportion to the time affected.",
    "This policy does not limit any right to withdraw, to a refund or to another remedy that the law gives you as a consumer and that cannot be waived by contract, including the rights that Moroccan Law No. 31-08 on consumer protection measures gives consumers for contracts concluded at a distance, within the period and on the conditions it sets.",
    "To ask for a refund, write to the support address on this page from the email address of your account, with the date and amount of the charge and, if you have it, the receipt from Paddle. Payments are processed by Paddle as Merchant of Record, so an approved refund is paid by Paddle to the payment method you used.",
  ].join("\n\n"),
  dataProtectionStatement: [
    "The person responsible for the processing of your personal data (the data controller) is the operator named above. The primary rules that apply are Moroccan Law No. 09-08 on the protection of individuals with regard to the processing of personal data, and the supervisory authority is the Commission Nationale de contrôle de la protection des Données à caractère Personnel (CNDP).",
    "What we collect: your account details (email address, display name, a hash of your password), your sessions and access tokens, the projects, subdomains and deployments you create, usage counters, security events with the IP address they came from, and your billing records. The full list is in the section \"What AWID stores\" below.",
    "Why, and on what basis: to provide the service you signed up for and to bill for it (the performance of our contract with you); to keep the service secure and to prevent abuse (our legitimate interest in running a safe service); and to keep the records the law requires, for example for invoices (a legal obligation). Where we would rely on your consent, we ask for it, and you can withdraw it at any time.",
    "How long: as set out in the section \"How long it is kept\" below.",
    "Who else processes it: Microsoft Azure hosts the service, its database and its backups; Cloudflare provides DNS and, where it is switched on, the human check on sign-in; Paddle processes payments as Merchant of Record. Each is described in the section \"Other parties\" below.",
    "Transfers outside Morocco: the service is hosted in the European Union (Microsoft Azure, Denmark and Germany), and Paddle and Cloudflare may process data in other countries. Such transfers are made only on the conditions Law 09-08 sets for transfers abroad.",
    "Your rights: you can ask for access to your personal data, for its correction or deletion, and object to its processing on legitimate grounds, by writing to the support address. You can also complain to the CNDP (www.cndp.ma).",
    "Where the EU General Data Protection Regulation applies to the processing of your data, you also have the rights it gives you. This policy does not claim that a GDPR compliance assessment has been completed.",
  ].join("\n\n"),
  effectiveDate: "2026-12-28", // the real publication date of the final pages (never backdated)
  legalWordingConfirmed: true,  // approved for publication by the operator on 2026-12-28
};

/**
 * The version of the Terms and Conditions and the Refund and cancellation policy that a purchase is accepted under. The billing page sends it with every purchase and the server
 * (BillingPolicy.Version in Awid.Gateway/Billing/BillingPolicy.cs) refuses a purchase unless it is exactly the server's current version, then records it with the time.
 * BUMP BOTH whenever the Terms or the Refund policy change in substance (wording, or the operator details and legal text published in them): customers then accept again.
 * legal-sources.node.test.ts keeps the two values identical.
 */
export const policyVersion = "2026-12-28.1";   // the date, plus .N for another revision on the same day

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

/**
 * What is still pending confirmation even though a draft is published (shown on every page while legalWordingConfirmed is false, and listed by npm run check:legal).
 * Items, not guesses: each names a decision only the operator (with legal advice) can make.
 */
export const pendingConfirmations = [
  "confirmation of the draft legal wording (governing law, liability, refunds, data protection) by a legal adviser",
  "the safeguard that applies to each transfer of personal data outside Morocco, and whether the processing has been declared to or authorised by the CNDP",
] as const;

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

/** Whether a page can be shown as final: every detail it needs supplied AND the legal wording confirmed. */
export function isFinal(page: LegalPageId, details: LegalDetails = legalDetails): boolean {
  return missingFor(page, details).length === 0 && details.legalWordingConfirmed;
}

/** Splits supplied text into paragraphs (blank lines separate them). */
export function paragraphs(text: string): string[] {
  return text.split(/\r?\n\s*\r?\n/).map((p) => p.trim()).filter((p) => p.length > 0);
}

/** Each legal page's heading and one-line summary: shown on the page, and its title and description for search engines (also in the HTML the build writes for it). */
export const legalPageText: Record<LegalPageId, { title: string; summary: string }> = {
  terms: { title: "Terms and Conditions", summary: "How the AWID hosted service is offered." },
  privacy: { title: "Privacy Policy", summary: "What AWID stores about you, why, for how long, and who else is involved." },
  refunds: { title: "Refund and cancellation policy", summary: "How to cancel, how plan changes are charged, and how refunds work." },
  contact: { title: "Contact", summary: "How to reach AWID, and how to report a security problem." },
};
