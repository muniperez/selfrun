import { Link } from "react-router-dom";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { PageScaffold } from "@/core/components/PageScaffold";
import { dashboardRoutes } from "@/core/routing/dashboardRoutes";
import { useAuth } from "@/core/auth/AuthProvider";
import { AccountFlowForm } from "../Auth/AccountFlowForm";
import { SessionSettingsCard } from "../Auth/SessionSettingsCard";
import { useCloudflareSettingsAccess } from "./useCloudflareSettingsAccess";

export function SettingsModule() {
  const { selectedOrganization } = useAuth();
  // Cloudflare settings are instance-wide, so only the workspace that owns the instance sees them.
  const cloudflare = useCloudflareSettingsAccess(selectedOrganization?.id);
  return (
    <PageScaffold title="Settings">
      <Card>
        <CardHeader>
          <CardTitle>Workspace settings</CardTitle>
          <CardDescription>Manage integrations and automation for the selected workspace.</CardDescription>
        </CardHeader>
        <CardContent>
          <nav aria-label="Workspace settings" className="flex flex-wrap gap-3">
            <Button asChild variant="outline"><Link to={dashboardRoutes.github.path}>GitHub</Link></Button>
            <Button asChild variant="outline"><Link to={dashboardRoutes.apiKeys.path}>API Keys</Link></Button>
            {cloudflare && <Button asChild variant="outline"><Link to={dashboardRoutes.cloudflareSettings.path}>Cloudflare</Link></Button>}
          </nav>
        </CardContent>
      </Card>
      <AccountFlowForm kind="settings" returnTo={dashboardRoutes.settings.path} />
      <SessionSettingsCard />
    </PageScaffold>
  );
}
