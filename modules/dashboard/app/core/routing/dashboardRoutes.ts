import { AppWindow, Database, Rocket, Server, Users } from "lucide-react";
import type { ComponentType } from "react";

export type DashboardRouteLayout = "guest" | "main" | "standalone";

export type DashboardRouteDefinition = {
  key: string;
  name: string;
  path: string;
  layout: DashboardRouteLayout;
  nav?: {
    label: string;
    icon: ComponentType<{ className?: string }>;
    group: "main" | "settings";
  };
};

function defineRoute(route: DashboardRouteDefinition) {
  return route;
}

export const dashboardRoutes = {
  github: defineRoute({ key: "github", name: "GitHub", path: "/settings/github", layout: "main" }),
  cloudflareSettings: defineRoute({ key: "cloudflareSettings", name: "Cloudflare", path: "/settings/cloudflare", layout: "main" }),
  setup: defineRoute({ key: "setup", name: "First operator setup", path: "/setup", layout: "standalone" }),
  gettingStarted: defineRoute({ key: "gettingStarted", name: "Provider and plan guide", path: "/getting-started", layout: "main" }),
  signIn: defineRoute({ key: "signIn", name: "Sign in", path: "/sign-in", layout: "guest" }),
  recovery: defineRoute({ key: "recovery", name: "Recover account", path: "/recovery", layout: "guest" }),
  onboarding: defineRoute({ key: "onboarding", name: "Onboarding", path: "/onboarding", layout: "standalone" }),
  apps: defineRoute({ key: "apps", name: "Apps", path: "/apps", layout: "main", nav: { label: "Apps", icon: AppWindow, group: "main" } }),
  databases: defineRoute({ key: "databases", name: "Databases", path: "/databases", layout: "main", nav: { label: "Databases", icon: Database, group: "main" } }),
  databaseDetail: defineRoute({ key: "databaseDetail", name: "Database", path: "/databases/:databaseId", layout: "main" }),
  appCreate: defineRoute({ key: "appCreate", name: "Create app", path: "/apps/new", layout: "main" }),
  plans: defineRoute({ key: "plans", name: "Plans", path: "/plans", layout: "main", nav: { label: "Plans", icon: Server, group: "main" } }),
  providerAccounts: defineRoute({ key: "providerAccounts", name: "Provider accounts", path: "/plans/accounts", layout: "main" }),
  providers: defineRoute({ key: "providers", name: "Providers", path: "/providers", layout: "main" }),
  appDetail: defineRoute({ key: "appDetail", name: "Application", path: "/apps/:applicationId", layout: "main" }),
  environmentDetail: defineRoute({ key: "environmentDetail", name: "Environment", path: "/apps/:applicationId/environments/:environmentId/:tab", layout: "main" }),
  deployments: defineRoute({
    key: "deployments",
    name: "Deployments",
    path: "/deployments",
    layout: "main",
    nav: { label: "Deployments", icon: Rocket, group: "main" }
  }),
  deploymentDetail: defineRoute({ key: "deploymentDetail", name: "Deployment detail", path: "/deployments/:deploymentNumber", layout: "main" }),
  apiKeys: defineRoute({
    key: "apiKeys",
    name: "API Keys",
    path: "/settings/api-keys",
    layout: "main"
  }),
  teamSettings: defineRoute({
    key: "teamSettings",
    name: "Team",
    path: "/settings/team",
    layout: "main",
    nav: { label: "Team", icon: Users, group: "settings" }
  }),
  settings: defineRoute({
    key: "settings",
    name: "Settings",
    path: "/settings/account",
    layout: "main"
  })
} as const;

export const navigationRoutes = Object.values(dashboardRoutes).filter((route) => route.nav?.group === "main");
export const settingsRoutes = Object.values(dashboardRoutes).filter((route) => route.nav?.group === "settings");
/** Pages shown as tabs of the sidebar's Settings entry. */
export const settingsSectionRoutes: readonly DashboardRouteDefinition[] = [dashboardRoutes.settings, dashboardRoutes.github, dashboardRoutes.apiKeys, dashboardRoutes.cloudflareSettings];

/**
 * Top-level pages are reached directly from main navigation: sidebar entries,
 * Settings section tabs and other static first-level paths. They have no parent page.
 */
export const topLevelRoutes = Object.values(dashboardRoutes).filter((route: DashboardRouteDefinition) =>
  route.layout === "main" && (
    route.nav !== undefined
    || settingsSectionRoutes.includes(route)
    || /^\/[^/:]+$/.test(route.path)
  ));

export function isTopLevelDashboardPath(pathname: string) {
  const normalized = pathname.length > 1 ? pathname.replace(/\/+$/, "") : pathname;
  return topLevelRoutes.some((route) => route.path === normalized);
}

export function buildDashboardPath(route: DashboardRouteDefinition, params: Record<string, string> = {}) {
  return Object.entries(params).reduce((path, [key, value]) => path.replace(`:${key}`, encodeURIComponent(value)), route.path);
}
