import { useAuth } from "@/core/auth/AuthProvider";
import { PageScaffold } from "@/core/components/PageScaffold";
import { dashboardRoutes } from "@/core/routing/dashboardRoutes";
import { ImageRelaySection } from "../Providers/ImageRelaySection";
import { ManagedDnsSection } from "../Providers/ManagedDnsSection";
import { useCloudflareSettingsAccess } from "./useCloudflareSettingsAccess";

export function CloudflareSettingsModule() {
  const { selectedOrganization } = useAuth();
  const organizationId = selectedOrganization?.id;
  const canManage = ["owner", "admin"].includes(selectedOrganization?.role.toLowerCase() ?? "");
  const allowed = useCloudflareSettingsAccess(organizationId);
  return (
    <PageScaffold
      breadcrumbs={[{ label: "Settings", to: dashboardRoutes.settings.path }, { label: "Cloudflare" }]}
      title="Cloudflare"
    >
      <p className="text-sm text-muted-foreground">
        One Cloudflare API token powers managed DNS and the image upload relay for this Selfrun instance.
      </p>
      {organizationId && <ManagedDnsSection key={organizationId} organizationId={organizationId} canManage={canManage} />}
      {organizationId && <ImageRelaySection key={`relay-${organizationId}`} organizationId={organizationId} canManage={canManage} />}
      {allowed === false && (
        <p className="text-sm text-muted-foreground">Cloudflare settings are available to the workspace that owns this Selfrun instance.</p>
      )}
    </PageScaffold>
  );
}
