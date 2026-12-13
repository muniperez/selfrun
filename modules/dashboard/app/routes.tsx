import { lazy, Suspense, type ReactNode } from "react";
import type { RouteObject } from "react-router-dom";
import { Navigate, Outlet } from "react-router-dom";
import { AppShell } from "./core/layout/AppShell";
import { AuthLayout } from "./core/layout/AuthLayout";
import { SignInModule } from "./modules/Auth/SignInModule";
import { AccountFlowForm } from "./modules/Auth/AccountFlowForm";
import { PageScaffold } from "./core/components/PageScaffold";

const ApiKeysModule = lazy(() => import("./modules/ApiKeys/ApiKeysModule").then(m => ({ default: m.ApiKeysModule })));
const AppDetailModule = lazy(() => import("./modules/Apps/AppDetailModule").then(m => ({ default: m.AppDetailModule })));
const AppLandingRedirect = lazy(() => import("./modules/Apps/AppLandingRedirect").then(m => ({ default: m.AppLandingRedirect })));
const AppSettingsModule = lazy(() => import("./modules/Apps/AppSettingsModule").then(m => ({ default: m.AppSettingsModule })));
const AppsModule = lazy(() => import("./modules/Apps/AppsModule").then(m => ({ default: m.AppsModule })));
const CreateAppModule = lazy(() => import("./modules/Apps/CreateAppModule").then(m => ({ default: m.CreateAppModule })));
const ProviderContinuationModule = lazy(() => import("./modules/Auth/ProviderContinuationModule").then(m => ({ default: m.ProviderContinuationModule })));
const SessionSettingsCard = lazy(() => import("./modules/Auth/SessionSettingsCard").then(m => ({ default: m.SessionSettingsCard })));
const CliLoginModule = lazy(() => import("./modules/CliLogin/CliLoginModule").then(m => ({ default: m.CliLoginModule })));
const DatabasesModule = lazy(() => import("./modules/Databases/DatabasesModule").then(m => ({ default: m.DatabasesModule })));
const DatabaseDetailModule = lazy(() => import("./modules/Databases/DatabaseDetailModule").then(m => ({ default: m.DatabaseDetailModule })));
const DeploymentDetailModule = lazy(() => import("./modules/Deployments/DeploymentDetailModule").then(m => ({ default: m.DeploymentDetailModule })));
const DeploymentsModule = lazy(() => import("./modules/Deployments/DeploymentsModule").then(m => ({ default: m.DeploymentsModule })));
const OnboardingModule = lazy(() => import("./modules/Onboarding/OnboardingModule").then(m => ({ default: m.OnboardingModule })));
const ProviderAccountsModule = lazy(() => import("./modules/Providers/ProvidersModule").then(m => ({ default: m.ProviderAccountsModule })));
const ProvidersModule = lazy(() => import("./modules/Providers/ProvidersModule").then(m => ({ default: m.ProvidersModule })));
const GitHubCallbackModule = lazy(() => import("./modules/Settings/GitHubSettingsModule").then(m => ({ default: m.GitHubCallbackModule })));
const GitHubSettingsModule = lazy(() => import("./modules/Settings/GitHubSettingsModule").then(m => ({ default: m.GitHubSettingsModule })));
const TeamSettingsModule = lazy(() => import("./modules/Settings/TeamSettingsModule").then(m => ({ default: m.TeamSettingsModule })));
const ProviderPlanGuide = lazy(() => import("./modules/Setup/ProviderPlanGuide").then(m => ({ default: m.ProviderPlanGuide })));
const SetupModule = lazy(() => import("./modules/Setup/SetupModule").then(m => ({ default: m.SetupModule })));

function withPageLoading(page: ReactNode) {
  return (
    <Suspense fallback={<p role="status" className="p-4 text-sm text-muted-foreground">Loading page…</p>}>
      {page}
    </Suspense>
  );
}

function PageLoadError() {
  return (
    <main className="mx-auto max-w-lg space-y-4 p-6">
      <h1 className="text-xl font-semibold">This page couldn’t load</h1>
      <p className="text-sm text-muted-foreground">Reload to try again with the latest version of the dashboard.</p>
      <button type="button" className="rounded-md border px-3 py-2 text-sm" onClick={() => window.location.reload()}>
        Reload page
      </button>
    </main>
  );
}

const pages: RouteObject[] = [
  { path: "/settings/github/callback", element: withPageLoading(<GitHubCallbackModule />) },
  { path: "/settings/github/installed", element: withPageLoading(<GitHubCallbackModule />) },
  { path: "/setup", element: withPageLoading(<SetupModule />) },
  {
    element: <AuthLayout />,
    children: [
      { path: "/sign-in", element: <SignInModule /> },
      { path: "/recovery", element: <AccountFlowForm kind="recovery" /> }
    ]
  },
  { path: "/onboarding", element: withPageLoading(<OnboardingModule />) },
  { path: "/cli/login", element: withPageLoading(<CliLoginModule />) },
  { path: "/sign-in/continue", element: withPageLoading(<ProviderContinuationModule />) },
  {
    element: <AppShell />,
    children: [
      { path: "/", element: <Navigate to="/apps" replace /> },
      { path: "/getting-started", element: withPageLoading(<ProviderPlanGuide />) },
      { path: "/apps", element: withPageLoading(<AppsModule />) },
      { path: "/apps/new", element: withPageLoading(<CreateAppModule />) },
      { path: "/databases", element: withPageLoading(<DatabasesModule />) },
      { path: "/databases/:databaseId", element: withPageLoading(<DatabaseDetailModule />) },
      { path: "/plans", element: withPageLoading(<ProvidersModule />) },
      { path: "/plans/accounts", element: withPageLoading(<ProviderAccountsModule />) },
      { path: "/providers", element: <Navigate to="/plans" replace /> },
      { path: "/apps/:applicationId/settings", element: withPageLoading(<AppSettingsModule />) },
      { path: "/apps/:applicationId", element: withPageLoading(<AppLandingRedirect />) },
      { path: "/apps/:applicationId/environments/:environmentId/:tab", element: withPageLoading(<AppDetailModule />) },
      { path: "/deployments", element: withPageLoading(<DeploymentsModule />) },
      { path: "/deployments/:deploymentNumber", element: withPageLoading(<DeploymentDetailModule />) },
      { path: "/settings/api-keys", element: withPageLoading(<ApiKeysModule />) },
      { path: "/settings/account", element: (
        <PageScaffold title="Account settings" breadcrumbs={[{ label: "Settings" }, { label: "Account" }]}>
          <AccountFlowForm kind="settings" returnTo="/settings/account" />
          {withPageLoading(<SessionSettingsCard />)}
        </PageScaffold>
      ) },
      { path: "/settings/team", element: withPageLoading(<TeamSettingsModule />) },
      { path: "/settings/github", element: withPageLoading(<GitHubSettingsModule />) }
    ]
  },
  { path: "*", element: <Navigate to="/apps" replace /> }
];

export const routes: RouteObject[] = [
  { element: <Outlet />, errorElement: <PageLoadError />, children: pages }
];
