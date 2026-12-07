// Route constants shared by the router, navigation and redirects.

export const dashboardPath = "/dashboard";

/** Dashboard pages that used to live at the site root; their old paths redirect under /dashboard. */
export const legacyDashboardPaths = ["tunnels", "projects", "tokens", "usage", "account"] as const;

export const docsUrl = "/docs";

/** The public legal and contact pages. `/security` is the address the gateway's security.txt advertises (Contact and Policy): it leads to the security section of the contact page. */
export const legalPaths = { terms: "/terms", privacy: "/privacy", refunds: "/refund-policy", contact: "/contact", security: "/security" } as const;
export const installCommand = "irm https://awid.dev/install.ps1 | iex";
export const installCommandUnix = "curl -sSfL https://awid.dev/install.sh | sh";
