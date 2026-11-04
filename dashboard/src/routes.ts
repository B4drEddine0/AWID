// Route constants shared by the router, navigation and redirects.

export const dashboardPath = "/dashboard";

/** Dashboard pages that used to live at the site root; their old paths redirect under /dashboard. */
export const legacyDashboardPaths = ["tunnels", "projects", "tokens", "usage", "account"] as const;

export const docsUrl = "https://github.com/B4drEddine0/AWID#readme";
export const sourceUrl = "https://github.com/B4drEddine0/AWID";
export const installCommand = "irm https://raw.githubusercontent.com/B4drEddine0/AWID/main/install.ps1 | iex";
