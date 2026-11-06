// Route constants shared by the router, navigation and redirects.

export const dashboardPath = "/dashboard";

/** Dashboard pages that used to live at the site root; their old paths redirect under /dashboard. */
export const legacyDashboardPaths = ["tunnels", "projects", "tokens", "usage", "account"] as const;

export const docsUrl = "/docs";
export const installCommand = "irm https://awid.dev/install.ps1 | iex";
export const installCommandUnix = "curl -sSfL https://awid.dev/install.sh | sh";
